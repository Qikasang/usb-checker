using Microsoft.Win32.SafeHandles;

namespace UsbChecker;

internal sealed class EndpointInfo
{
    public byte Address;
    public byte Attributes;
    public ushort MaxPacketRaw;
    public byte Interval;

    public int TransferType => Attributes & 3; // 0 控制 1 同步 2 批量 3 中断
    public bool IsIn => (Address & 0x80) != 0;
    public int PacketBytes => (MaxPacketRaw & 0x7FF) * (1 + ((MaxPacketRaw >> 11) & 3));

    /// <summary>端点的服务周期（微秒）。低/全速中断端点 bInterval 以 ms 计；高速及以上按 2^(b-1)×125µs。</summary>
    public double PeriodUs(byte speed)
    {
        int b = Math.Clamp((int)Interval, 1, 16);
        if (speed <= 1)
            return TransferType == 1 ? Math.Pow(2, b - 1) * 1000 : Math.Max(1, (int)Interval) * 1000.0;
        return Math.Pow(2, b - 1) * 125.0;
    }
}

internal sealed class PortInfo
{
    public int Port;
    public bool Connected;
    public byte Speed;            // 0 低速 1 全速 2 高速 3 超高速
    public bool SuperSpeedPlus;
    public bool IsHub;
    public ushort BcdUsb;
    public List<EndpointInfo> Endpoints = new();
    public bool UserConnectable = true;
    public bool TypeC;
    public int CompanionPort;
}

/// <summary>通过 Hub 的 IOCTL 读取每个端口的连接状态、速度和端点（不需要管理员权限）。</summary>
internal static class UsbHub
{
    const uint IOCTL_USB_GET_NODE_INFORMATION = 0x220408;
    const uint IOCTL_USB_GET_HUB_INFORMATION_EX = 0x220454;
    const uint IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX = 0x220448;
    const uint IOCTL_USB_GET_PORT_CONNECTOR_PROPERTIES = 0x220458;
    const uint IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX_V2 = 0x22045C;

    public static readonly Guid HubInterface = new("f18a0e88-c30c-11d0-8815-00a0c906bed8");

    public static SafeFileHandle? Open(string path)
    {
        var h = Kernel.CreateFileW(path, Kernel.GENERIC_WRITE, Kernel.FILE_SHARE_WRITE, IntPtr.Zero, Kernel.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    static bool Ioctl(SafeFileHandle h, uint code, byte[] buf) =>
        Kernel.DeviceIoControl(h, code, buf, buf.Length, buf, buf.Length, out _, IntPtr.Zero);

    public static int GetPortCount(SafeFileHandle h)
    {
        var ex = new byte[77]; // USB_HUB_INFORMATION_EX
        if (Ioctl(h, IOCTL_USB_GET_HUB_INFORMATION_EX, ex))
        {
            int n = BitConverter.ToUInt16(ex, 4);
            if (n > 0) return n;
        }
        var ni = new byte[76]; // USB_NODE_INFORMATION
        if (Ioctl(h, IOCTL_USB_GET_NODE_INFORMATION, ni)) return ni[6];
        return 0;
    }

    public static PortInfo GetPort(SafeFileHandle h, int port)
    {
        var p = new PortInfo { Port = port };

        const int maxPipes = 32;
        var buf = new byte[35 + maxPipes * 11];
        BitConverter.GetBytes((uint)port).CopyTo(buf, 0);
        if (Ioctl(h, IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX, buf))
        {
            p.BcdUsb = BitConverter.ToUInt16(buf, 6);
            p.Speed = buf[23];
            p.IsHub = buf[24] != 0;
            int pipes = (int)Math.Min(BitConverter.ToUInt32(buf, 27), maxPipes);
            p.Connected = BitConverter.ToInt32(buf, 31) == 1;
            for (int i = 0; i < pipes; i++)
            {
                int o = 35 + i * 11;
                p.Endpoints.Add(new EndpointInfo
                {
                    Address = buf[o + 2],
                    Attributes = buf[o + 3],
                    MaxPacketRaw = BitConverter.ToUInt16(buf, o + 4),
                    Interval = buf[o + 6],
                });
            }
        }

        var v2 = new byte[16];
        BitConverter.GetBytes((uint)port).CopyTo(v2, 0);
        BitConverter.GetBytes(16u).CopyTo(v2, 4);
        BitConverter.GetBytes(7u).CopyTo(v2, 8); // USB 1.1 | 2.0 | 3.x
        if (Ioctl(h, IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX_V2, v2))
        {
            uint flags = BitConverter.ToUInt32(v2, 12);
            // EX 结构里的 Speed 最高只报到高速 2；实际以超高速或更快运行时，要靠 V2 的标志改判成超高速
            if ((flags & 0x1) != 0 || (flags & 0x4) != 0) p.Speed = 3;
            p.SuperSpeedPlus = (flags & 0x4) != 0; // DeviceIsOperatingAtSuperSpeedPlusOrHigher
        }

        var cp = new byte[512];
        BitConverter.GetBytes((uint)port).CopyTo(cp, 0);
        if (Ioctl(h, IOCTL_USB_GET_PORT_CONNECTOR_PROPERTIES, cp))
        {
            uint props = BitConverter.ToUInt32(cp, 8);
            p.UserConnectable = (props & 0x1) != 0;
            p.TypeC = (props & 0x8) != 0;
            p.CompanionPort = BitConverter.ToUInt16(cp, 14);
        }
        return p;
    }

    public static string SpeedText(byte speed, bool ssPlus) => speed switch
    {
        0 => Lang.T("低速 1.5 Mbps"),
        1 => Lang.T("全速 12 Mbps"),
        2 => Lang.T("高速 480 Mbps"),
        3 => ssPlus ? Lang.T("超高速+ 10 Gbps") : Lang.T("超高速 5 Gbps"),
        _ => Lang.T("未知速度"),
    };

    public static string FormatPeriod(double us) =>
        us >= 1000 ? $"{us / 1000:0.##} ms" : $"{us:0} µs";

    public static string FormatRate(double bytesPerSec)
    {
        if (bytesPerSec >= 1_000_000) return $"{bytesPerSec / 1_000_000:0.#} MB/s";
        if (bytesPerSec >= 1000) return $"{bytesPerSec / 1000:0.#} KB/s";
        return $"{bytesPerSec:0} B/s";
    }

    public static string DescribeEndpoint(EndpointInfo e, byte speed)
    {
        string type = Lang.T(e.TransferType switch { 1 => "同步", 2 => "批量", 3 => "中断", _ => "控制" });
        string dir = e.IsIn ? "IN" : "OUT";
        string head = Lang.T("EP 0x{0} {1} {2} · 包 {3} B", e.Address.ToString("X2"), type, dir, e.PacketBytes);
        if (e.TransferType == 2) return head + " · " + Lang.T("不定时，有多少带宽用多少");
        double period = e.PeriodUs(speed);
        double rate = e.PacketBytes * 1_000_000.0 / period;
        return head + " · " + Lang.T("每 {0} 一次 · 上限 {1}", FormatPeriod(period), FormatRate(rate));
    }
}
