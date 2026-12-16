using System.IO;

namespace UsbChecker;

/// <summary>
/// 雷蛇、赛睿、HyperX、海盗船、Glorious 和 PlayStation 手柄。命令和应答格式来自公开资料，代码自己写：
///   雷蛇：github.com/openrazer/openrazer　赛睿鼠标：github.com/flozz/rivalcfg
///   耳机：github.com/Sapd/HeadsetControl　Glorious：github.com/korkje/mow、github.com/Ryu-CZ/hid-glorious-battery
///   手柄：Linux 的 hid-playstation.c
/// 报文都带开头的报文号，没有报文号的设备那一位是 0。
/// </summary>
internal static partial class VendorBattery
{
    static readonly Protocol[] Brands =
    {
        new((vid, pid, c) => vid == 0x1532 && c.FeatureLength == 91 && RazerTransaction(pid) != 0, ReadRazer),
        new((vid, pid, c) => vid == 0x258A && pid is >= 0x2011 and <= 0x2014 or >= 0x2022 and <= 0x2025 && c.FeatureLength == 65, (path, caps) => ReadFeature83(path, caps, ParseGlorious)),

        // 赛睿
        Simple(0x1038, 0xFFC0, new[] { 0x183A, 0x187A, 0x1854, 0x185E, 0x1862, 0x185A, 0x1876, 0x1842, 0x184A }, new byte[] { 0, 0x92 }, r => ParseSteelMouse(r, 0x92)), // 插线
        Simple(0x1038, 0xFFC0, new[] { 0x1838, 0x1878, 0x1852, 0x185C, 0x1860, 0x1858, 0x1874, 0x1840, 0x1848 }, new byte[] { 0, 0xD2 }, r => ParseSteelMouse(r, 0xD2)), // 接收器
        Simple(0x1038, 0xFF43, new[] { 0x12B3, 0x12B6, 0x12D7, 0x12D5 }, new byte[] { 6, 0x12 }, ParseArctis1),
        Simple(0x1038, 0xFF43, new[] { 0x1260, 0x12AD, 0x1252, 0x1280 }, new byte[] { 6, 0x18 }, ParseArctis7),
        Simple(0x1038, 0, new[] { 0x12C2, 0x12C4 }, new byte[] { 0, 0x20 }, ParseArctis9),
        Simple(0x1038, 0xFFC0, new[] { 0x220E, 0x2212, 0x2216, 0x2236 }, new byte[] { 0, 0xB0 }, ParseArctis7Plus),
        Simple(0x1038, 0xFFC0, new[] { 0x2232, 0x2253 }, new byte[] { 0, 0xB0 }, ParseNova5),
        Simple(0x1038, 0xFFC0, new[] { 0x2202, 0x2206, 0x223A, 0x227A, 0x22A4 }, new byte[] { 0, 0xB0 }, r => ParseNova7(r, 25)), // 只有 0 到 4 格
        Simple(0x1038, 0xFFC0, new[] { 0x22A1, 0x227E, 0x2258, 0x229E, 0x22AD, 0x22A9, 0x22A5 }, new byte[] { 0, 0xB0 }, r => ParseNova7(r, 1)),
        Simple(0x1038, 0, new[] { 0x12E0, 0x12E5 }, new byte[] { 6, 0xB0 }, ParseNovaPro),

        // 海盗船 Void 系列
        Simple(0x1B1C, 0xFFC5, new[] { 0x1B1C, 0x1B27, 0x0A14, 0x0A16, 0x0A17, 0x0A1D, 0x0A1A, 0x1B2A, 0x1B23, 0x1B29, 0x0A55, 0x0A51, 0x0A52, 0x0A38, 0x0A4F, 0x0A2B, 0x0A75, 0x0A56 },
            new byte[] { 0xC9, 0x64 }, ParseCorsairVoid),

        // HyperX：Cloud II 无线（新旧两版）、Cloud Alpha 无线、Cloud III S 无线
        new((vid, pid, c) => vid == 0x03F0 && pid is 0x0696 or 0x018B && c is { UsagePage: 0xFF90, OutputLength: >= 5 }, ReadCloud2),
        new((vid, pid, c) => vid == 0x0951 && pid == 0x1718 && c is { UsagePage: >= 0xFF00, OutputLength: >= 17 }, ReadCloud2Kingston),
        new((vid, pid, c) => vid == 0x03F0 && pid == 0x098D && c.OutputLength >= 3, ReadCloudAlpha),
        new((vid, pid, c) => vid == 0x03F0 && pid == 0x02CC && c.OutputLength >= 7, ReadCloud3S),

        // 手柄平时上报的内容里就有电量，听一条就行，不用问
        new((vid, pid, c) => vid == 0x054C && pid is 0x0CE6 or 0x0DF2 && c.InputLength == 64, (path, caps) => Talk(path, caps, (null, ParseDualSense))),
        new((vid, pid, c) => vid == 0x054C && pid is 0x05C4 or 0x09CC && c.InputLength == 64, (path, caps) => Talk(path, caps, (null, ParseDualShock4))),
    };

    /// <summary>问一次、答一次就够的设备。usagePage 为 0 = 资料里没写，只要是厂商私有的通道都试。</summary>
    static Protocol Simple(int vendor, int usagePage, int[] products, byte[] request, Func<byte[], Level?> parse) =>
        new((vid, pid, c) => vid == vendor && products.Contains(pid) && (usagePage == 0 ? c.UsagePage >= 0xFF00 : c.UsagePage == usagePage) && c.OutputLength >= request.Length,
            (path, caps) => Talk(path, caps, (request, parse)));

    // ---- 雷蛇 ----

    /// <summary>各型号的会话编号，0 = 不支持的型号。编号不对设备不会回答。</summary>
    internal static byte RazerTransaction(int pid) => pid switch
    {
        0x0059 or 0x005A or 0x0072 or 0x0073 or 0x007C or 0x007D or 0x025A => 0x3F,
        0x001F or 0x0024 or 0x0025 or 0x0032 or 0x003E or 0x003F or 0x0044 or 0x0045 or 0x007A or 0x007B or 0x0083 => 0xFF,
        0x025C or 0x0271 or 0x02BA or 0x0290 or 0x0296 or 0x02D5 or 0x02D2 => 0x9F, // 无线键盘
        0x0258 or 0x02B9 or 0x02CD or 0x0292 or 0x0298 or 0x02D7 or 0x02D4 => 0x1F, // 键盘插线
        0x008F or 0x0090 or 0x0088 or 0x0086 or 0x006F or 0x0070 or 0x0062 or 0x0094 or 0x0095 or 0x00E0 or 0x0077 or 0x0080 or 0x009C or 0x00A6 or 0x00A5 or 0x009E
            or 0x009F or 0x00DB or 0x00DA or 0x00B0 or 0x00AF or 0x00B7 or 0x00B6 or 0x00C3 or 0x00C2 or 0x00C4 or 0x00C5 or 0x00B3 or 0x00AA or 0x00AB or 0x00CB or 0x00CC
            or 0x00CD or 0x00D6 or 0x00D7 or 0x009A or 0x00A7 or 0x00A8 or 0x00B4 or 0x00B8 or 0x00B9 or 0x00D4 or 0x00D3 or 0x00BE or 0x00BF or 0x00E5 or 0x00E6 or 0x00C0
            or 0x00C1 or 0x00DE or 0x00DF or 0x00C8 or 0x00C7 or 0x00D0 or 0x00D1 => 0x1F,
        _ => 0,
    };

    const byte RazerBattery = 0x80, RazerCharging = 0x84;

    /// <summary>这种报文在鼠标通道上，系统不让别的程序读写它，但允许只查询，所以用查询的方式打开。</summary>
    static async Task<Level?> ReadRazer(string path, HidCaps caps)
    {
        byte transaction = RazerTransaction(Id(path, "pid_") ?? 0);
        using var h = Kernel.OpenForQuery(path);
        if (h.IsInvalid || await AskRazer(h, transaction, RazerBattery).ConfigureAwait(false) is not { } raw) return null;
        int percent = (int)Math.Round(raw * 100 / 255.0);
        // 用干电池的型号不支持查充电状态，当成没在充
        bool charging = await AskRazer(h, transaction, RazerCharging).ConfigureAwait(false) == 1;
        return Valid(percent, charging);
    }

    static async Task<int?> AskRazer(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte transaction, byte command)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!Hid.SetFeature(h, RazerRequest(transaction, command))) return null;
            for (int i = 0; i < 8; i++) // 有的接收器要等 400 毫秒
            {
                await Task.Delay(60).ConfigureAwait(false);
                var r = new byte[91];
                if (!Hid.GetFeature(h, r)) break;
                if (ParseRazer(r, command, i == 7) is { } value) return value;
                if (r[1] is 3 or 5) return null; // 明确回答不支持
                if (r[1] == 4) break;            // 鼠标没应答接收器，多半在休眠
            }
        }
        return null;
    }

    internal static byte[] RazerRequest(byte transaction, byte command)
    {
        var r = new byte[91];
        r[2] = transaction; r[6] = 2; r[7] = 7; r[8] = command;
        r[89] = RazerCheck(r);
        return r;
    }

    static byte RazerCheck(byte[] r) => r.Skip(3).Take(86).Aggregate((byte)0, (a, b) => (byte)(a ^ b));

    /// <summary>状态 2 = 成功。有的设备一直回「忙」但数据是对的，最后一次才认。</summary>
    internal static int? ParseRazer(byte[] r, byte command, bool acceptBusy) =>
        (r[1] == 2 || acceptBusy && r[1] == 1) && r[7] == 7 && r[8] == command && r[89] == RazerCheck(r) ? r[10] : null;

    // ---- Glorious ----

    /// <summary>和迈从 A5 同一种格式，多了一位连接状态：A1 = 醒着。</summary>
    internal static Level? ParseGlorious(byte[] r) => r[1] == 0xA1 && r[6] == 0x83 ? Valid(r[8], r[7] != 0) : null;

    // ---- 赛睿 ----

    /// <summary>电量是 1 到 21 格，一格 5%。</summary>
    internal static Level? ParseSteelMouse(byte[] r, byte command) => r[1] == command ? Valid(((r[2] & 0x7F) - 1) * 5, (r[2] & 0x80) != 0) : null;
    internal static Level? ParseArctis1(byte[] r) => r[0] == 6 && r[1] == 0x12 && r[2] != 1 ? Valid(r[3], r[2] == 0xFF) : null;
    static Level? ParseArctis7(byte[] r) => r[0] == 6 && r[1] == 0x18 ? Valid(r[2], false) : null;
    internal static Level? ParseArctis9(byte[] r) => r[1] == 0xAA && r[2] == 1 && r[5] != 0xFF ? Valid(Math.Min(100, (r[4] - 0x64) * 100 / (0x9A - 0x64)), r[5] == 1) : null;
    internal static Level? ParseArctis7Plus(byte[] r) => r[1] == 0xB0 && r[2] != 1 && r[3] <= 4 ? Valid(r[3] * 25, r[4] == 1) : null;
    internal static Level? ParseNova5(byte[] r) => r[1] == 0xB0 && r[2] != 2 ? Valid(r[4], r[5] == 1) : null;
    internal static Level? ParseNova7(byte[] r, int step) => r[1] == 0xB0 && r[4] != 0 ? Valid(r[3] * step, r[4] is 1 or 2) : null;
    internal static Level? ParseNovaPro(byte[] r) => r[0] == 6 && r[1] == 0xB0 && r[15] is 2 or 8 ? Valid((int)(r[6] * 12.5), r[15] == 2) : null;

    // ---- 海盗船 ----

    /// <summary>最高位表示麦克风抬起，不是电量。</summary>
    internal static Level? ParseCorsairVoid(byte[] r) => r[0] == 0x64 && r[4] is 1 or 2 or 4 or 5 ? Valid(r[2] & 0x7F, r[4] >= 4) : null;

    // ---- HyperX ----

    static async Task<Level?> ReadCloud2(string path, HidCaps caps)
    {
        static byte[] Request(byte command) => new byte[] { 6, 0xFF, 0xBB, command, 0 };
        static int? Parse(byte[] r, byte command, int at) => r[0] == 6 && r[1] == 0xFF && r[2] == 0xBB && r[3] == command ? r[at] : null;
        return await Talk(path, caps, (Request(2), r => Parse(r, 2, 7)), (Request(3), r => Parse(r, 3, 4))).ConfigureAwait(false) is { } a ? Valid(a[0], a[1] == 1) : null;
    }

    static async Task<Level?> ReadCloud2Kingston(string path, HidCaps caps)
    {
        static byte[] Request(byte command) => new byte[] { 6, 0, 2, 0, 0x9A, 0, 0, 0x68, 0x4A, 0x8E, 0x0A, 0, 0, 0, 0xBB, command, 0 };
        static int? Parse(byte[] r, byte command, int at) => r[0] == 0x0B && r[2] == 0xBB && r[3] == command ? r[at] : null;
        return await Talk(path, caps, (Request(2), r => Parse(r, 2, 7)), (Request(3), r => Parse(r, 3, 4))).ConfigureAwait(false) is { } a ? Valid(a[0], a[1] == 1) : null;
    }

    static async Task<Level?> ReadCloudAlpha(string path, HidCaps caps)
    {
        static (byte[]?, Func<byte[], int?>) Step(byte command) => (new byte[] { 0x21, 0xBB, command }, r => r[0] == 0x21 && r[1] == 0xBB && r[2] == command ? r[3] : null);
        if (await Talk(path, caps, Step(3), Step(0x0C), Step(0x0B)).ConfigureAwait(false) is not { } a || a[0] == 1) return null; // 1 = 耳机没连上
        return a[1] == 1 ? new Level(null, true) : Valid(a[2], false); // 充电时报的电量不准
    }

    static async Task<Level?> ReadCloud3S(string path, HidCaps caps)
    {
        static (byte[]?, Func<byte[], int?>) Step(byte command) => (new byte[] { 0x0C, 2, 3, 1, 0, command, 0 }, r => r[0] == 0x0C && r[3] == 1 && r[5] == command ? r[6] : null);
        return await Talk(path, caps, Step(2), Step(6), Step(0x48)).ConfigureAwait(false) is { } a && a[0] == 2 ? Valid(a[1], a[2] == 1) : null;
    }

    // ---- PlayStation 手柄（插线） ----

    internal static Level? ParseDualSense(byte[] r)
    {
        int level = Math.Min((r[53] & 0xF) * 10 + 5, 100);
        return r[0] != 1 ? null : (r[53] >> 4) switch { 0 => new(level, false), 1 => new(level, true), 2 => new(100, true), _ => null }; // 其他值是温度或电压异常
    }

    internal static Level? ParseDualShock4(byte[] r)
    {
        int level = r[30] & 0xF;
        bool cable = (r[30] & 0x10) != 0;
        return r[0] != 1 || level > 11 ? null : new(Math.Min(level * 10 + 5, 100), cable);
    }
}
