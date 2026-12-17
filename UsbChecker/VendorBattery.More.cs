using System.IO;

namespace UsbChecker;

/// <summary>
/// 华硕 ROG / TUF 鼠标和耳机、罗技耳机、罗技新一代接收器、HyperX 更多耳机。命令和应答格式来自公开资料，代码自己写：
///   华硕：github.com/seerge/g-helper（Peripherals 目录）
///   罗技耳机、HyperX：github.com/Sapd/HeadsetControl
///   飞智手柄：SDL 的 src/joystick/hidapi/SDL_hidapi_flydigi.c
/// 报文都带开头的报文号，没有报文号的设备那一位是 0。
/// </summary>
internal static partial class VendorBattery
{
    static readonly Protocol[] More =
    {
        new((vid, pid, c) => vid == 0x0B05 && AsusMouse(pid) != null && c is { UsagePage: >= 0xFF00, OutputLength: >= 64 }, ReadAsusMouse),
        new((vid, pid, c) => vid == 0x0B05 && AsusKeyboard(pid) != null && c is { UsagePage: >= 0xFF00, OutputLength: >= 64 }, ReadAsusKeyboard),
        new((vid, pid, c) => vid == 0x0B05 && pid is 0x1AFA or 0x1D41 or 0x1B84 or 0x1AD3 && c is { UsagePage: 0xFF00, OutputLength: >= 64 }, ReadAsusHeadset),

        new((vid, pid, c) => vid == 0x046D && LogitechHeadset(pid) != null && c.OutputLength >= 20 && c.UsagePage is 0x0C or >= 0xFF00, ReadLogitechHeadset),
        // G PRO X 2 / X 3 耳机、G522，以及以后用同一种接收器的罗技设备（报文 64 字节，在 0xFFA0 上）
        new((vid, _, c) => vid == 0x046D && c is { UsagePage: 0xFFA0, OutputLength: >= 64, InputLength: >= 64 }, ReadCenturion),

        // 飞智新款手柄（Vader 4/5、Apex 4/5/6 的接收器和插线）
        new((vid, pid, c) => vid == 0x37D7 && pid is 0x2401 or 0x2501 or 0x2502 && c is { UsagePage: >= 0xFF00, OutputLength: >= 6 }, ReadFlydigi),
        new((vid, pid, c) => vid == 0x03F0 && pid == 0x08BE && c is { UsagePage: 0xFF13, OutputLength: >= 64 }, ReadCloudAlpha2),
        new((vid, pid, c) => vid == 0x0951 && pid is 0x16C4 or 0x1723 && c is { UsagePage: >= 0xFF00, OutputLength: >= 20 }, ReadCloudFlight),
    };

    // ---- 华硕 ----

    /// <summary>带电池的华硕鼠标：电量在第几位、要乘几（老型号报 0 到 4 格）。null = 不认识或不带电池。</summary>
    internal static (int At, int Scale)? AsusMouse(int pid) => pid switch
    {
        0x18E5 or 0x18E3 or 0x1906 or 0x1908 or 0x1960 or 0x195E or 0x1A59 or 0x1A57 or 0x1949 or 0x1947 or 0x18A0 => (5, 25),
        0x18B4 => (7, 25), // Strix Carry
        0x1A1A or 0x1A18 or 0x1A72 or 0x1A70 or 0x1B0C or 0x1B0A or 0x197F or 0x197D or 0x1A94 or 0x1A92 or 0x1B67 or 0x1B63
            or 0x1C69 or 0x1B16 or 0x1C0C or 0x1D4C or 0x1A68 or 0x1A66 or 0x1979 or 0x1977 or 0x19F4 or 0x1A8D or 0x1AF5 or 0x1AF3
            or 0x1C57 or 0x1C56 or 0x1A24 or 0x1CD3 or 0x1CD5
            or 0x1ACE or 0x1AD0 => (5, 1), // 最后两个是 Omni 接收器（Harpe Ace、Keris II Ace 等都用它）
        _ => null,
    };

    /// <summary>带电池的华硕键盘：电量在第几位、报文号。null = 不认识或不带电池。Falchion 第 6 位是 0 到 10 格，第 11 位才是百分比。</summary>
    internal static (int At, byte Report)? AsusKeyboard(int pid) => pid switch
    {
        0x193C or 0x193E or 0x1B04 => (11, 0),                                        // Falchion、Falchion RX
        0x1A83 or 0x1A85 or 0x1B3F or 0x1CEF or 0x1C24 or 0x1C25 or 0x196B or 0x1AAE or 0x1B78 or 0x1A07 => (6, 0), // Azoth、Claymore II、Strix Scope II 96 / RX TKL 无线
        _ => null,
    };

    static Task<Level?> ReadAsusKeyboard(string path, HidCaps caps)
    {
        var (at, report) = AsusKeyboard(Id(path, "pid_") ?? 0)!.Value;
        return Talk(path, caps, (new byte[] { report, 0x12, 0x01 }, r => ParseAsusKeyboard(r, at)));
    }

    internal static Level? ParseAsusKeyboard(byte[] r, int at) => r[1] == 0x12 && r[2] == 0x01 && r[at] <= 100 ? Valid(r[at], r[9] == 1) : null;

    static Task<Level?> ReadAsusMouse(string path, HidCaps caps)
    {
        int pid = Id(path, "pid_") ?? 0;
        var (at, scale) = AsusMouse(pid)!.Value;
        byte report = pid is 0x1ACE or 0x1AD0 ? (byte)3 : (byte)0;
        return Talk(path, caps, (new byte[] { report, 0x12, 0x07 }, r => ParseAsusMouse(r, at, scale)));
    }

    /// <summary>应答原样带回 12 07。FF AA = 固件不认这条命令。休眠时电量是 0。</summary>
    internal static Level? ParseAsusMouse(byte[] r, int at, int scale) =>
        r[1] == 0x12 && r[2] == 0x07 ? Valid(r[at] * scale, r[10] > 0) : null;

    static async Task<Level?> ReadAsusHeadset(string path, HidCaps caps)
    {
        bool buds = Id(path, "pid_") == 0x1AD3; // Cetra Speed Nova 真无线：左耳、右耳、充电盒分开报
        static bool Echo(byte[] r, byte command) => r[0] == 0xCC && r[1] == 0x12 && r[2] == command && !(r[5] == 0xFF && r[6] == 0xAA);
        var a = await Talk(path, caps,
            (new byte[] { 0xCC, 0x12, 0x07 }, r => Echo(r, 0x07) ? (buds ? r[6] | r[7] << 8 | r[8] << 16 : r[6]) : null),
            (new byte[] { 0xCC, 0x12, 0x08 }, r => Echo(r, 0x08) ? r[5] : null)).ConfigureAwait(false);
        if (a == null) return null;
        return buds ? AsusBuds(a[0], a[1]) : a[0] <= 100 ? Valid(a[0], a[1] == 1) : null;
    }

    /// <summary>两只耳机里电量低的那只当总电量；耳机放回盒子里时那只报 0，不算。</summary>
    internal static Level? AsusBuds(int packed, int charging)
    {
        int left = packed & 0xFF, right = packed >> 8 & 0xFF, box = packed >> 16 & 0xFF;
        if (left > 100 || right > 100 || box > 100) return null;
        var main = new[] { left, right }.Where(p => p > 0).DefaultIfEmpty(0).Min();
        return Valid(main, (charging & 3) != 0) is { } level ? level with { Parts = new[] { left, right, box } } : null;
    }

    // ---- 罗技耳机（HID++，固定的功能编号，只报电压） ----

    /// <summary>命令两字节 + 电压对电量的表（从高到低）。null = 不认识。</summary>
    internal static (byte A, byte B, int[] Mv, int[] Pct)? LogitechHeadset(int pid) => pid switch
    {
        0x0A66 => (0x07, 0x01, new[] { 4200, 3850, 3790, 3750, 3680, 3330 }, Steps6),                    // G533
        0x0AC4 => (0x05, 0x0D, new[] { 4175, 3817, 3766, 3730, 3664, 3310 }, Steps6),                    // G535
        0x0A5C or 0x0A89 or 0x0A5B or 0x0A87 or 0x0AB5 or 0x0AFE or 0x0B1F =>                            // G633 G635 G933 G935 G733
            (0x08, 0x0A, new[] { 4100, 3950, 3850, 3750, 3650, 3500, 3300, 3150 }, new[] { 100, 80, 60, 40, 20, 10, 5, 0 }),
        0x0AA7 or 0x0AAA or 0x0ABA or 0x0AFB or 0x0AFC => (0x06, 0x0D, new[] { 4150, 3830, 3780, 3740, 3670, 3320 }, Steps6), // G PRO、G PRO X
        _ => null,
    };

    static readonly int[] Steps6 = { 100, 50, 30, 20, 5, 0 };

    static Task<Level?> ReadLogitechHeadset(string path, HidCaps caps)
    {
        var (a, b, mv, pct) = LogitechHeadset(Id(path, "pid_") ?? 0)!.Value;
        return Talk(path, caps, (new byte[] { 0x11, 0xFF, a, b }, r => ParseLogitechHeadset(r, a, b, mv, pct)));
    }

    /// <summary>应答：10/11 FF 命令 命令 电压高 电压低 状态（3 = 充电）。耳机关着时电压是 0。</summary>
    internal static Level? ParseLogitechHeadset(byte[] r, byte a, byte b, int[] mv, int[] pct)
    {
        if (r[0] is not (0x10 or 0x11) || r[1] != 0xFF || r[2] != a || r[3] != b) return null;
        int voltage = r[4] << 8 | r[5];
        if (voltage < mv[^1]) return null;
        return Valid(Math.Max(1, FromVoltage(voltage, mv, pct)), r[6] == 3) is { } l ? l with { Approximate = true } : null;
    }

    static int FromVoltage(int v, int[] mv, int[] pct)
    {
        if (v >= mv[0]) return pct[0];
        for (int i = 1; i < mv.Length; i++)
            if (v >= mv[i]) return pct[i] + (v - mv[i]) * (pct[i - 1] - pct[i]) / (mv[i - 1] - mv[i]);
        return 0;
    }

    // ---- 罗技新一代接收器（HeadsetControl 里叫 Centurion） ----
    // 报文：报文号（0x51，或 0x50 0x23），长度，0，然后是「功能序号、功能号|软件号、参数」。
    // 耳机或鼠标在接收器的「桥」后面：先问接收器桥的序号，再通过桥问设备的电量功能（0x0104）。

    const byte CenturionSw = 0x01;

    static async Task<Level?> ReadCenturion(string path, HidCaps caps)
    {
        int pid = Id(path, "pid_") ?? 0;
        // G PRO X 2 用 0x51；G PRO X 3、G522 用 0x50 0x23。不认识的型号两种都试，报文号不对系统会直接拒绝
        byte[][] prefixes = pid == 0x0AF7 ? new[] { new byte[] { 0x51 } } : new[] { new byte[] { 0x50, 0x23 }, new byte[] { 0x51 } };
        foreach (var prefix in prefixes)
        {
            try
            {
                using var ch = new HidChannel(path, caps);
                var found = await ReadCenturion(ch, prefix, exact: prefix.Length == 2).ConfigureAwait(false);
                if (found != null) return found.Value.Online ? found.Value.Level : null;
                if (prefix.Length == 1 && await ReadProX2Legacy(ch).ConfigureAwait(false) is { } legacy) return legacy;
            }
            catch (IOException) { } // 报文号不对
        }
        return null;
    }

    internal static byte[] CenturionFrame(byte[] prefix, byte[] payload, bool exact)
    {
        var frame = new byte[64];
        prefix.CopyTo(frame, 0);
        frame[prefix.Length] = (byte)((exact ? payload.Length : 64) + 1);
        payload.AsSpan(0, Math.Min(payload.Length, 62 - prefix.Length)).CopyTo(frame.AsSpan(prefix.Length + 2));
        return frame;
    }

    /// <summary>取出长度和标志后面的内容；不是这种报文时返回 null。</summary>
    internal static byte[]? CenturionPayload(byte[] r, byte[] prefix)
    {
        int h = prefix.Length;
        if (!r.AsSpan(0, h).SequenceEqual(prefix)) return null;
        int len = r[h];
        if (len <= 1 || len + h + 1 > r.Length) return null;
        return r[(h + 2)..(h + 1 + len)];
    }

    /// <summary>null = 根本不是这种接收器；Online=false = 是，但设备关着。</summary>
    static async Task<(bool Online, Level? Level)?> ReadCenturion(HidChannel ch, byte[] prefix, bool exact)
    {
        async Task<byte[]?> Direct(byte feature, byte function, params byte[] args)
        {
            byte fs = (byte)(function & 0xF0 | CenturionSw);
            var reply = await ch.Ask(CenturionFrame(prefix, new[] { feature, fs }.Concat(args).ToArray(), exact),
                m => CenturionPayload(m, prefix) is { Length: >= 2 } q && q[0] == feature && q[1] == fs).ConfigureAwait(false);
            return reply == null ? null : CenturionPayload(reply, prefix)![2..];
        }

        // 1. 接收器上的桥
        var bridgeLookup = await Direct(0x00, 0x00, 0x00, 0x03).ConfigureAwait(false);
        if (bridgeLookup == null) return null;
        if (bridgeLookup[0] == 0)
        {
            // 没有桥：电量功能直接在这台设备上（插线的设备）
            if (await Direct(0x00, 0x00, 0x01, 0x04).ConfigureAwait(false) is not { } own || own[0] == 0) return null;
            return await Direct(own[0], 0x00).ConfigureAwait(false) is { } b ? (true, ParseCenturionBattery(b)) : (false, null);
        }
        byte bridge = bridgeLookup[0];

        async Task<(bool Offline, byte[]? Data)> ViaBridge(byte feature, byte function, params byte[] args)
        {
            var sub = new byte[] { 0x00, feature, (byte)(function & 0xF0 | CenturionSw) }.Concat(args).ToArray();
            var payload = new byte[] { bridge, 0x10 | CenturionSw, (byte)(sub.Length >> 8 & 0x0F), (byte)sub.Length }.Concat(sub).ToArray();
            bool offline = false;
            var reply = await ch.Ask(CenturionFrame(prefix, payload, exact), m =>
            {
                if (CenturionPayload(m, prefix) is not { Length: >= 2 } q || q[0] != bridge) return false;
                if (q[1] == 0x00 && q.Length >= 4 && q[3] == 0) { offline = true; return true; } // 设备断开了
                // 0x11 = 接收器收到了；0x10 = 设备的应答
                return q[1] == 0x10 && q.Length >= 7 && q[4] == 0 && (q[5] == feature || q[5] == 0xFF && q[6] == feature);
            }, 1500).ConfigureAwait(false);
            if (offline || reply == null) return (true, null);
            var p = CenturionPayload(reply, prefix)!;
            return p[5] == 0xFF ? (false, null) : (false, p[7..]);
        }

        // 2. 通过桥找设备上的电量功能，再读电量
        var lookup = await ViaBridge(0x00, 0x00, 0x01, 0x04).ConfigureAwait(false);
        if (lookup.Offline || lookup.Data is not { Length: > 0 } idx) return (false, null);
        if (idx[0] == 0) return null; // 这个设备没有电量功能
        var battery = await ViaBridge(idx[0], 0x00).ConfigureAwait(false);
        return battery.Data is { } data ? (true, ParseCenturionBattery(data)) : (false, null);
    }

    /// <summary>电量、?、充电状态（1、2 = 充电）。</summary>
    internal static Level? ParseCenturionBattery(byte[] d) => d.Length > 0 && d[0] <= 100 ? Valid(d[0], d.Length > 2 && d[2] is 1 or 2) : null;

    /// <summary>G PRO X 2 的老固件：一条固定的查询。</summary>
    static async Task<Level?> ReadProX2Legacy(HidChannel ch)
    {
        var request = new byte[64];
        new byte[] { 0x51, 0x08, 0, 0x03, 0x1A, 0, 0x03, 0, 0x04, 0x0A }.CopyTo(request, 0);
        var reply = await ch.Ask(request, m => m[0] == 0x51 && (m[1] == 0x0B && m[8] == 0x04 || m[1] == 0x05 && m[6] == 0)).ConfigureAwait(false);
        return reply is { } x && x[1] == 0x0B && x[10] <= 100 ? Valid(x[10], x[12] == 2) : null;
    }

    // ---- HyperX ----

    static async Task<Level?> ReadCloudAlpha2(string path, HidCaps caps)
    {
        static (byte[]?, Func<byte[], int?>) Step(byte command, byte sub, int at) => (new byte[] { command, sub }, r => r[0] == command + 1 && r[1] == sub ? r[at] : null);
        var a = await Talk(path, caps, Step(0x52, 0x01, 2)).ConfigureAwait(false);
        if (a == null || a[0] == 0) return null; // 耳机没连上底座
        var b = await Talk(path, caps, Step(0x50, 0x02, 2), Step(0x50, 0x02, 3)).ConfigureAwait(false);
        return b != null && b[0] <= 100 ? Valid(b[0], b[1] == 1) : null;
    }

    static Task<Level?> ReadCloudFlight(string path, HidCaps caps) =>
        Talk(path, caps, (new byte[] { 0x21, 0xFF, 0x05 }, ParseCloudFlight));

    /// <summary>只报电压；高于 4107 mV 说明在充电，这时算不出电量。</summary>
    internal static Level? ParseCloudFlight(byte[] r)
    {
        if (r[0] != 0x21) return null;
        int mv = r[3] << 8 | r[4];
        if (mv is < 3000 or > 4500) return null;
        if (mv > 0x100B) return new(null, true);
        double v = mv;
        double p = 0.00000002547505 * Math.Pow(v, 4) - 0.0003900299 * Math.Pow(v, 3) + 2.238321 * v * v - 5706.256 * v + 5452299.0;
        return Valid((int)Math.Clamp(Math.Round(p), 1, 100), false) is { } l ? l with { Approximate = true } : null;
    }

    // ---- 飞智 ----

    static Task<Level?> ReadFlydigi(string path, HidCaps caps)
    {
        int pid = Id(path, "pid_") ?? 0;
        // Vader 5、Apex 6 的命令不带报文号，其他型号用 3 号报文
        byte report = pid is 0x2401 or 0x2502 ? (byte)0 : (byte)3;
        return Talk(path, caps, (new byte[] { report, 0x5A, 0xA5, 0x01, 0x02, 0x00 }, r => ParseFlydigi(r, pid == 0x2502 ? 10 : 20)));
    }

    /// <summary>应答 5A A5 01 …，第 11 位高 4 位是状态（0 用电池、1 充电、2 充满），低 4 位是格数。前面可能多一位报文号。</summary>
    internal static Level? ParseFlydigi(byte[] r, int step)
    {
        int o = r[0] == 0x5A ? 0 : 1;
        if (r.Length < o + 12 || r[o] != 0x5A || r[o + 1] != 0xA5 || r[o + 2] != 0x01) return null;
        int status = r[o + 11] >> 4, level = r[o + 11] & 0x0F;
        return status switch { 0 or 1 => Valid(Math.Min(100, level * step), status == 1), 2 => new(100, true), _ => null };
    }

    /// <summary>一直开着的 HID 通道，可以连着问好几条。</summary>
    sealed class HidChannel : IDisposable
    {
        readonly FileStream _stream;
        readonly HidCaps _caps;

        public HidChannel(string path, HidCaps caps)
        {
            _caps = caps;
            _stream = new FileStream(Hid.Open(path, true), FileAccess.ReadWrite, 0, true);
        }

        /// <summary>发一条，等到 match 认的报文为止；超时返回 null。</summary>
        public async Task<byte[]?> Ask(byte[] request, Func<byte[], bool> match, int ms = ReplyMs)
        {
            using var timeout = new CancellationTokenSource(ms);
            var padded = new byte[_caps.OutputLength];
            request.AsSpan(0, Math.Min(request.Length, padded.Length)).CopyTo(padded);
            try
            {
                await _stream.WriteAsync(padded, timeout.Token).ConfigureAwait(false);
                while (true)
                {
                    var r = new byte[Math.Max(_caps.InputLength, 65)];
                    if (await _stream.ReadAsync(r.AsMemory(0, _caps.InputLength), timeout.Token).ConfigureAwait(false) > 0 && match(r)) return r;
                }
            }
            catch (OperationCanceledException) { return null; }
        }

        public void Dispose() => _stream.Dispose();
    }
}
