using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace UsbChecker;

/// <summary>一台罗技设备的读数。OwnerKey 是它所在的 USB 设备（接收器或有线设备）的实例 ID。</summary>
internal sealed record LogiReading(string OwnerKey, int Index, string Name, bool Online, int? Percent, bool Charging, bool Approximate);

/// <summary>罗技 HID++ 协议。只发查询命令，不改设备的任何设置。</summary>
internal static class HidPp
{
    const uint GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_READ = 1;
    const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    static readonly Guid HidInterface = new("4d1e55b2-f16f-11cf-88cb-001111000030");

    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputLen, OutputLen, FeatureLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 27)] public ushort[] Rest;
    }

    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, out HIDP_CAPS caps);

    public static async Task<List<LogiReading>> ReadAllAsync(Action<string>? log = null)
    {
        // 同一个 USB 设备的短报文(7 字节)和长报文(20 字节)通道是两个 HID 集合，按所属 USB 设备归组
        var groups = new Dictionary<string, (string? Short, string? Long)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Cm.GetInterfaces(HidInterface, null))
        {
            if (!path.Contains("vid_046d", StringComparison.OrdinalIgnoreCase)) continue;
            using var h = Open(path, 0);
            if (h == null || !TryCaps(h, out var caps)) continue;
            if (caps.UsagePage < 0xFF00) continue;
            var owner = FindUsbOwner(path);
            if (owner == null) continue;
            groups.TryGetValue(owner, out var g);
            if (caps.InputLen == 7 && caps.OutputLen == 7) g.Short = path;
            else if (caps.InputLen == 20 && caps.OutputLen == 20) g.Long = path;
            else continue;
            groups[owner] = g;
        }

        var result = new List<LogiReading>();
        foreach (var (owner, g) in groups)
        {
            log?.Invoke($"{owner} short={g.Short != null} long={g.Long != null}");
            if (g.Long == null) continue;
            try
            {
                using var link = new Link(g.Short, g.Long, log);
                await ReadOwner(link, owner, result);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                log?.Invoke(ex.Message);
            }
        }
        return result;
    }

    static async Task ReadOwner(Link link, string owner, List<LogiReading> result)
    {
        // 0xFF = 直接用线连着的设备；1..6 = 接收器上的配对槽位
        if (await link.Call(0xFF, 0, 1, 0, 0, 0x5A) != null)
        {
            if (await ReadDevice(link, owner, 0xFF) is { } direct) result.Add(direct);
            return;
        }
        for (byte i = 1; i <= 6; i++)
        {
            var reading = await link.Call(i, 0, 1, 0, 0, 0x5A) != null ? await ReadDevice(link, owner, i) : null;
            if (reading == null)
            {
                // 设备关机或休眠时，接收器自己还记得配对设备的名字
                var name = await link.PairedName(i);
                if (name != null) reading = new LogiReading(owner, i, name, false, null, false, false);
            }
            if (reading != null) result.Add(reading);
        }
    }

    static async Task<LogiReading?> ReadDevice(Link link, string owner, byte dev)
    {
        async Task<byte> Feature(ushort id)
        {
            var r = await link.Call(dev, 0, 0, (byte)(id >> 8), (byte)id);
            return r == null ? (byte)0 : r[0];
        }

        string name = Lang.T("罗技设备");
        byte f = await Feature(0x0005);
        if (f != 0 && await link.Call(dev, f, 0) is { } lenReply)
        {
            int len = lenReply[0];
            var sb = new StringBuilder();
            while (sb.Length < len)
            {
                var part = await link.Call(dev, f, 1, (byte)sb.Length);
                if (part == null) break;
                var text = Encoding.ASCII.GetString(part, 0, Math.Min(part.Length, len - sb.Length)).TrimEnd('\0');
                if (text.Length == 0) break;
                sb.Append(text);
            }
            if (sb.Length > 0) name = sb.ToString();
        }

        int? percent = null;
        bool charging = false, approx = false;

        if ((f = await Feature(0x1004)) != 0 && await link.Call(dev, f, 1) is { } u)          // 统一电量
        {
            percent = u[0];
            if (u[0] == 0)
            {
                // 有的设备只报档位
                approx = true;
                percent = (u[1] & 8) != 0 ? 90 : (u[1] & 4) != 0 ? 50 : (u[1] & 2) != 0 ? 20 : (u[1] & 1) != 0 ? 5 : null;
            }
            charging = u[2] is 1 or 2;
        }
        else if ((f = await Feature(0x1000)) != 0 && await link.Call(dev, f, 0) is { } b)     // 旧式电量
        {
            charging = b[2] is 1 or 2 or 4;
            if (b[0] > 0) percent = b[0];
        }
        else if ((f = await Feature(0x1001)) != 0 && await link.Call(dev, f, 0) is { } v)     // 只报电压
        {
            percent = VoltageToPercent(v[0] << 8 | v[1]);
            approx = true;
            charging = (v[2] & 0x80) != 0;
        }
        return new LogiReading(owner, dev, name, true, percent, charging, approx);
    }

    /// <summary>单节锂电池放电曲线的粗略估算。</summary>
    static int VoltageToPercent(int mv)
    {
        (int mv, int pct)[] curve = { (4180, 100), (4060, 90), (3970, 80), (3900, 70), (3840, 60), (3800, 50), (3770, 40), (3740, 30), (3700, 20), (3650, 10), (3500, 2), (3300, 0) };
        if (mv >= curve[0].mv) return 100;
        for (int i = 1; i < curve.Length; i++)
            if (mv >= curve[i].mv)
                return curve[i].pct + (mv - curve[i].mv) * (curve[i - 1].pct - curve[i].pct) / (curve[i - 1].mv - curve[i].mv);
        return 0;
    }

    static string? FindUsbOwner(string path)
    {
        var inst = Cm.GetInterfaceInstanceId(path);
        if (inst == null || Cm.CM_Locate_DevNodeW(out uint dn, inst, 0) != Cm.CR_SUCCESS) return null;
        for (int depth = 0; depth < 8; depth++)
        {
            var id = Cm.GetDeviceId(dn);
            if (id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) && !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase)) return id;
            if (Cm.CM_Get_Parent(out dn, dn, 0) != Cm.CR_SUCCESS) return null;
        }
        return null;
    }

    static bool TryCaps(SafeFileHandle h, out HIDP_CAPS caps)
    {
        caps = default;
        if (!HidD_GetPreparsedData(h, out var data)) return false;
        try { return HidP_GetCaps(data, out caps) == 0x00110000; } // HIDP_STATUS_SUCCESS
        finally { HidD_FreePreparsedData(data); }
    }

    static SafeFileHandle? Open(string path, uint access)
    {
        var h = Kernel.CreateFileW(path, access, FILE_SHARE_READ | Kernel.FILE_SHARE_WRITE, IntPtr.Zero, Kernel.OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    sealed class Link : IDisposable
    {
        const byte SoftwareId = 0x0B; // 用来把自己的应答和 G HUB 的区分开
        const int TimeoutMs = 600;

        readonly FileStream? _short;
        readonly FileStream _long;
        readonly Channel<byte[]> _inbox = Channel.CreateUnbounded<byte[]>();
        readonly CancellationTokenSource _cts = new();
        readonly Action<string>? _log;

        public Link(string? shortPath, string longPath, Action<string>? log)
        {
            _log = log;
            _long = OpenStream(longPath);
            try { _short = shortPath != null ? OpenStream(shortPath) : null; }
            catch { _long.Dispose(); throw; }
            _ = Pump(_long, 20);
            if (_short != null) _ = Pump(_short, 7);
        }

        static FileStream OpenStream(string path)
        {
            var h = Open(path, GENERIC_READ | Kernel.GENERIC_WRITE) ?? throw new IOException("Cannot open the Logitech HID++ channel");
            return new FileStream(h, FileAccess.ReadWrite, 0, true);
        }

        async Task Pump(FileStream s, int size)
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var buf = new byte[size];
                    int n = await s.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
                    if (n >= 7) _inbox.Writer.TryWrite(buf);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }

        async Task Send(byte[] body)
        {
            // body: 设备号、feature、功能、参数……（不含报文 ID）
            bool useShort = _short != null && body.Length <= 6;
            var msg = new byte[useShort ? 7 : 20];
            msg[0] = (byte)(useShort ? 0x10 : 0x11);
            body.CopyTo(msg, 1);
            while (_inbox.Reader.TryRead(out _)) { }
            using var t = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            t.CancelAfter(TimeoutMs);
            await (useShort ? _short! : _long).WriteAsync(msg, t.Token).ConfigureAwait(false);
        }

        async Task<byte[]?> Wait(Func<byte[], bool> ok, Func<byte[], bool> error)
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            t.CancelAfter(TimeoutMs);
            try
            {
                while (true)
                {
                    var r = await _inbox.Reader.ReadAsync(t.Token).ConfigureAwait(false);
                    if (error(r)) { _log?.Invoke("  错误应答 " + Convert.ToHexString(r)); return null; }
                    if (ok(r)) return r;
                }
            }
            catch (OperationCanceledException) { return null; }
        }

        /// <summary>HID++ 2.0 调用，返回参数部分；设备不在线或不支持时返回 null。</summary>
        public async Task<byte[]?> Call(byte dev, byte feature, byte func, params byte[] args)
        {
            byte fs = (byte)(func << 4 | SoftwareId);
            var body = new byte[3 + args.Length];
            body[0] = dev; body[1] = feature; body[2] = fs;
            args.CopyTo(body, 3);
            try { await Send(body).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { return null; }
            var r = await Wait(
                m => m[1] == dev && m[2] == feature && m[3] == fs,
                m => m[1] == dev && m[2] is 0x8F or 0xFF && m[3] == feature && m[4] == fs).ConfigureAwait(false);
            if (r == null) return null;
            var p = new byte[16];
            Array.Copy(r, 4, p, 0, r.Length - 4);
            return p;
        }

        /// <summary>读接收器里保存的配对设备名（HID++ 1.0 寄存器 0xB5，只读）。</summary>
        public async Task<string?> PairedName(byte index)
        {
            byte sub = (byte)(0x40 + index - 1);
            try { await Send(new byte[] { 0xFF, 0x83, 0xB5, sub, 0, 0 }).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { return null; }
            var r = await Wait(
                m => m[0] == 0x11 && m[1] == 0xFF && m[2] == 0x83 && m[3] == 0xB5 && m[4] == sub,
                m => m[1] == 0xFF && m[2] == 0x8F && m[3] == 0x83 && m[4] == 0xB5).ConfigureAwait(false);
            if (r == null) return null;
            int len = Math.Min((int)r[5], 14);
            var name = Encoding.ASCII.GetString(r, 6, len).Trim('\0', ' ');
            return name.Length > 0 ? name : null;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _long.Dispose();
            _short?.Dispose();
        }
    }
}
