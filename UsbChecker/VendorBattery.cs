using System.IO;

namespace UsbChecker;

/// <summary>
/// 罗技以外的 2.4G 键鼠电量。各家用私有协议，只对协议已公开的型号发「查询电量」命令，不改任何设置。
/// 应答核对不上就当没读到，不猜。
/// 协议参考（均为公开资料，代码自己写）：
///   迈从 A7 / AX5：github.com/HifumiDaisuki01/MchoseBatteryTray、github.com/aliezzzz/mchose-battery
///   Compx 键盘接收器：github.com/STANFORDVIBE/kb-battery-tray
///   Compx 鼠标（ATK、VXE、VGN 等）：github.com/Techxey/atk-mouse-battery
///   其他品牌在 VendorBattery.Brands.cs 和 VendorBattery.More.cs
/// </summary>
internal static partial class VendorBattery
{
    const int ReplyMs = 600;

    /// <summary>Find：这个 HID 通道归不归它管。Read：读电量，设备休眠或关机时返回 null。</summary>
    sealed record Protocol(Func<int, int, HidCaps, bool> Find, Func<string, HidCaps, Task<Level?>> Read);

    /// <summary>Percent 为空 = 正在充电，但设备这时报不出电量。</summary>
    internal sealed record Level(int? Percent, bool Charging, bool Approximate = false, int[]? Parts = null);
    // Parts：真无线耳机的左耳、右耳、充电盒电量，0 = 没读到

    static readonly int[] MchoseA7 =
    {
        0x1000, 0x1001, 0x1009, 0x100A, 0x100B, 0x100C, 0x1020, 0x1021, // 接收器
        0x4010, 0x4011, 0x4015, 0x4016, 0x4018, 0x4019, 0x4021, 0x4023, 0x4110, 0x4150, // 插线
        0x0010, 0x0011, 0x0020, 0x0030, 0x0031, 0x0070, 0x00A1, 0x00B0, 0x00B1, 0x00C0, 0x1101, // A7、M7、L7、AX5 V2、A5 V2 的老固件
    };

    /// <summary>迈从新一代（V3 系列、K5、K7 V2、R7、V7、G3 V3）：插线时的型号号，加上接收器。</summary>
    internal static readonly int[] MchoseV3 =
    {
        0x4026, 0x4027, 0x4028, 0x4029, 0x402A, 0x4030, 0x4031, 0x4032, 0x4033, 0x4034, 0x4035, 0x4036, 0x4037, 0x4038,
        0x403A, 0x403B, 0x403C, 0x403D, 0x403E, 0x403F, 0x4040,
        0x1014, 0x1016, 0x1018, 0x101C, 0x101D, // 接收器
    };
    static readonly int[] MchoseA5 = { 0xF013, 0xF015, 0xF017, 0xF019, 0xF022, 0xF024, 0xF026 };

    static readonly Protocol[] Protocols =
    {
        new((vid, pid, c) => vid is 0x3837 or 0x5253 && MchoseA7.Contains(pid) && c.UsagePage is 0xFF01 or 0xFF0B && c.FeatureLength >= 21, ReadMchoseA7),
        new((vid, pid, c) => vid == 0x3837 && MchoseV3.Contains(pid) && c is { InputLength: >= 23 and <= 512, OutputLength: >= 64 and <= 512 }, ReadMchoseV3),
        new((vid, pid, c) => vid == 0x2023 && MchoseA5.Contains(pid) && c.UsagePage == 0xFFFF && c.FeatureLength == 65, ReadMchoseA5),
        new((vid, pid, c) => vid == 0x3554 && pid == 0xFA09 && c is { UsagePage: 0xFF02, InputLength: 20, OutputLength: 20 }, ReadCompxKeyboard),
        new((vid, _, c) => vid is 0x373B or 0x3554 && c is { UsagePage: 0xFF02, InputLength: 17, OutputLength: 17 }, ReadCompxMouse),
    };

    // 各文件的静态字段初始化先后不定，所以用到时再拼
    static Protocol[]? _allProtocols;
    static Protocol[] AllProtocols => _allProtocols ??= Protocols.Concat(Brands).Concat(More).ToArray();

    /// <summary>有协议的厂商号。加新厂商时要同步加到这里。</summary>
    internal static readonly HashSet<int> KnownVendors = new()
    {
        0x3837, 0x5253, 0x2023, 0x3554, 0x373B, 0x1532, 0x258A, 0x1038, 0x1B1C, 0x03F0, 0x0951, 0x054C, 0x0B05, 0x046D, 0x37D7,
    };

    public static async Task<List<BatteryReading>> ReadAllAsync()
    {
        // 先找出要问的通道，按所属 USB 设备分组。不同设备同时问，休眠的设备要等到超时，不拖慢别的
        var candidates = new List<(string Owner, string Path, HidCaps Caps, Protocol Protocol)>();
        var others = new List<(string Path, int Vid, int Pid)>(); // 自己没有协议的，再问 Battery Hub 的驱动
        foreach (var path in Hid.GetPaths())
        {
            if (Id(path, "vid_") is not { } vid || Id(path, "pid_") is not { } pid) continue;
            if (!KnownVendors.Contains(vid)) { others.Add((path, vid, pid)); continue; } // 不用为每个通道都去查能力
            if (Hid.GetCaps(path) is not { } caps) continue;
            if (AllProtocols.FirstOrDefault(p => p.Find(vid, pid, caps)) is not { } protocol) { others.Add((path, vid, pid)); continue; }
            if (Hid.FindUsbOwner(path) is not { } owner) continue;
            candidates.Add((owner, path, caps, protocol));
        }
        var mine = candidates.Select(c => c.Owner).ToHashSet(StringComparer.OrdinalIgnoreCase);
        RefreshHub(others, mine); // 不等它：Battery Hub 的驱动在后台读，结果下次带上

        var readings = candidates.GroupBy(c => c.Owner, StringComparer.OrdinalIgnoreCase).Select(async group =>
        {
            Level? r = null;
            foreach (var c in group) // 同一个设备的几个通道一个个问，问到就停
            {
                try { r = await c.Protocol.Read(c.Path, c.Caps).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { } // 读不到就不显示电量
                if (r != null) break;
            }
            return new BatteryReading(group.Key, 0, null, r != null, r?.Percent, r?.Charging ?? false, r?.Approximate ?? false, r?.Parts);
        });
        var list = (await Task.WhenAll(readings).ConfigureAwait(false)).ToList();
        lock (HubLock) list.AddRange(HubReadings.Values.Where(r => !mine.Contains(r.OwnerKey)));
        return list;
    }

    static readonly object HubLock = new();
    static readonly Dictionary<string, BatteryReading> HubReadings = new(StringComparer.OrdinalIgnoreCase);
    static int _hubRunning;

    /// <summary>
    /// 在后台用 Battery Hub 的驱动读一遍，读完存起来。上一遍没读完就不再开始。
    /// 它出任何错、读得再慢，都不影响自己的协议和罗技的电量。每一遍的情况写进 battery-hub.log，排查问题用。
    /// </summary>
    static void RefreshHub(List<(string Path, int Vid, int Pid)> others, HashSet<string> mine)
    {
        if (Interlocked.Exchange(ref _hubRunning, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            var log = new System.Text.StringBuilder($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} Battery Hub\n");
            try
            {
                var hub = FindHubDevices(others, mine);
                var reads = hub.Select(h => Task.Run(() =>
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    Level? r = null;
                    string error = "";
                    try
                    {
                        using var host = new WinHubHost();
                        r = BatteryHubJs.Read(h.Device, h.Driver, host);
                    }
                    catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; } // 驱动出错只当没读到
                    lock (log) log.AppendLine($"  {h.Device.VendorId:X4}:{h.Device.ProductId:X4} {h.Device.Product} [{h.Driver}] {(r == null ? "-" : $"{r.Percent}% {(r.Charging ? "charging" : "")}")} {watch.ElapsedMilliseconds} ms {error}");
                    return new BatteryReading(h.Owner, 0, null, r != null, r?.Percent, r?.Charging ?? false, r?.Approximate ?? false, r?.Parts);
                }));
                var done = Task.WhenAll(reads);
                if (await Task.WhenAny(done, Task.Delay(30000)).ConfigureAwait(false) == done)
                {
                    lock (HubLock)
                    {
                        HubReadings.Clear();
                        foreach (var r in done.Result) HubReadings[r.OwnerKey] = r;
                    }
                }
                else log.AppendLine("  timeout");
            }
            catch (Exception ex) { log.AppendLine("  " + ex); }
            finally
            {
                WriteHubLog(log.ToString());
                Volatile.Write(ref _hubRunning, 0);
            }
        });
    }

    static void WriteHubLog(string text)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UsbChecker");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "battery-hub.log"), text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>上次查过的设备：通道路径连起来 -> Battery Hub 的驱动名（空 = 没有驱动）。查一次要打开每个通道问能力。</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Owner, HubDevice Device, string? Driver)> HubCache = new();

    static List<(string Owner, HubDevice Device, string Driver)> FindHubDevices(List<(string Path, int Vid, int Pid)> paths, HashSet<string> skip)
    {
        var found = new List<(string Owner, HubDevice Device, string Driver)>();
        var byOwner = new Dictionary<string, List<(string Path, int Vid, int Pid)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            if (Hid.FindUsbOwner(p.Path) is not { } owner || skip.Contains(owner)) continue;
            if (!byOwner.TryGetValue(owner, out var list)) byOwner[owner] = list = new();
            list.Add(p);
        }
        foreach (var (owner, list) in byOwner)
        {
            string key = owner + "|" + string.Join("|", list.Select(p => p.Path).Order(StringComparer.OrdinalIgnoreCase));
            if (!HubCache.TryGetValue(key, out var entry))
            {
                var channels = list.Select(p => (p.Path, Caps: Hid.GetCaps(p.Path))).Where(p => p.Caps != null)
                    .Select(p => new HubChannel(p.Path, p.Caps!.Value.UsagePage, p.Caps.Value.Usage, Interface(p.Path))).ToList();
                var device = new HubDevice(list[0].Vid, list[0].Pid, list.Select(p => Hid.GetProduct(p.Path)).FirstOrDefault(n => n != "") ?? "", channels);
                entry = (owner, device, channels.Count > 0 ? BatteryHubJs.Detect(device) : null);
                HubCache[key] = entry;
            }
            if (entry.Driver == null) continue;
            if (entry.Device.VendorId == 0x046D && entry.Driver is not ("tabled" or "logitech-f2")) continue; // 罗技键鼠交给 HidPp
            found.Add((owner, entry.Device, entry.Driver));
        }
        return found;
    }

    /// <summary>USB 复合设备的接口号（路径里的 mi_03），不是复合设备时为空。</summary>
    static int? Interface(string path)
    {
        int i = path.IndexOf("&mi_", StringComparison.OrdinalIgnoreCase);
        return i >= 0 && int.TryParse(path.AsSpan(i + 4, 2), System.Globalization.NumberStyles.HexNumber, null, out int n) ? n : null;
    }

    /// <summary>请求和应答除了开头的报文号，每个字节都取反。休眠时应答里没有厂商号。</summary>
    static async Task<Level?> ReadMchoseA7(string path, HidCaps caps)
    {
        const byte report = 0x11, command = 0x06;
        var request = new byte[caps.FeatureLength];
        request.AsSpan(1, 20).Fill(0xFF);
        request[0] = report;
        request[1] = command ^ 0xFF;
        using var h = Hid.Open(path, false);
        for (int i = 0; i < 3; i++)
        {
            if (!Hid.SetFeature(h, request)) return null; // 这个通道不收这种报文
            await Task.Delay(150).ConfigureAwait(false);
            var r = new byte[caps.FeatureLength];
            r[0] = report;
            if (Hid.GetFeature(h, r) && ParseMchoseA7(r) is { } found) return found;
        }
        return null;
    }

    internal static Level? ParseMchoseA7(byte[] r)
    {
        int At(int i) => r[i] ^ 0xFF;
        if (r[0] != 0x11 || At(1) != 0x06 || (At(2) | At(3) << 8) is not (0x3837 or 0x5253)) return null;
        bool linked = (At(10) & 8) != 0;
        return linked ? Valid(At(11), At(12) == 1) : null;
    }

    /// <summary>新一代：4D 01 01 00 00 09 00 00 08 查状态。应答里第 8 位起是厂商号、型号号，第 19 位充电状态，第 20 位电量。</summary>
    static async Task<Level?> ReadMchoseV3(string path, HidCaps caps)
    {
        using var ch = new HidChannel(path, caps);
        var r = await ch.Ask(new byte[] { 0x4D, 1, 1, 0, 0, 9, 0, 0, 8 }, m => ParseMchoseV3(m) != null || IsMchoseV3Reply(m), 1500).ConfigureAwait(false);
        return r == null ? null : ParseMchoseV3(r);
    }

    static bool IsMchoseV3Reply(byte[] r) => r[0] == 0x4D && r[1] == 1 && r[4] == 0 && r[5] == 9 && r[6] == 0 && r[7] == 0;

    internal static Level? ParseMchoseV3(byte[] r)
    {
        if (r.Length < 22 || !IsMchoseV3Reply(r)) return null;
        int length = r[3];
        if (length < 14 || length > r.Length - 8) return null;
        if ((r[2] & 1) != 0) // 带校验
        {
            if (r.Length <= 8 + length) return null;
            byte sum = 0;
            for (int i = 2; i < 8 + length; i++) sum ^= r[i];
            if (sum != r[8 + length]) return null;
        }
        int vid = r[8] | r[9] << 8, model = r[10] | r[11] << 8;
        if (vid is not (0x3837 or 0x5253) || !MchoseV3.Contains(model) || r[20] > 100) return null;
        return r[19] == 2 ? new(r[20] > 0 ? r[20] : 100, true) : Valid(r[20], r[19] == 1); // 鼠标没连上时电量和状态都是 0
    }

    static Task<Level?> ReadMchoseA5(string path, HidCaps caps) => ReadFeature83(path, caps, ParseMchoseA5);

    static async Task<Level?> ReadFeature83(string path, HidCaps caps, Func<byte[], Level?> parse)
    {
        var request = new byte[caps.FeatureLength];
        request[3] = 2; request[4] = 2; request[6] = 0x83;
        using var h = Hid.Open(path, false);
        for (int i = 0; i < 3; i++)
        {
            if (!Hid.SetFeature(h, request)) return null;
            await Task.Delay(60).ConfigureAwait(false);
            var r = new byte[caps.FeatureLength];
            if (Hid.GetFeature(h, r) && parse(r) is { } found) return found;
        }
        return null;
    }

    internal static Level? ParseMchoseA5(byte[] r) => r[6] == 0x83 ? Valid(r[8], r[7] == 1) : null;

    static Task<Level?> ReadCompxKeyboard(string path, HidCaps caps)
    {
        var request = new byte[20];
        request[0] = 0x13; request[1] = 0x4A; request[19] = 0x5D; // 最后一位是前面的和
        return Talk(path, caps, (request, ParseCompxKeyboard));
    }

    internal static Level? ParseCompxKeyboard(byte[] r) =>
        r[0] == 0x13 && r[1] == 0x4A && (byte)r.Take(19).Sum(b => b) == r[19] ? Valid(r[5], (r[6] & 0x10) != 0) : null;

    static Task<Level?> ReadCompxMouse(string path, HidCaps caps)
    {
        var request = new byte[17];
        request[0] = 0x08; request[1] = 0x04; request[16] = 0x49; // 所有字节加起来是 0x55
        return Talk(path, caps, (request, ParseCompxMouse));
    }

    internal static Level? ParseCompxMouse(byte[] r) =>
        r[0] == 0x08 && r[1] == 0x04 && (byte)r.Sum(b => b) == 0x55 ? Valid(r[6], r[7] == 1) : null;

    /// <summary>休眠时有的设备回 0%，不能当成没电了。</summary>
    static Level? Valid(int percent, bool charging) => percent is > 0 and <= 100 ? new(percent, charging) : null;

    static async Task<Level?> Talk(string path, HidCaps caps, (byte[]? Request, Func<byte[], Level?> Parse) step)
    {
        Level? found = null;
        await Talk(path, caps, (step.Request, r => (found = step.Parse(r)) != null ? 0 : null)).ConfigureAwait(false);
        return found;
    }

    /// <summary>逐条发查询，在收到的报文里找应答。不是应答的报文 Parse 返回 null，跳过。Request 为空 = 只听。</summary>
    static async Task<int[]?> Talk(string path, HidCaps caps, params (byte[]? Request, Func<byte[], int?> Parse)[] steps)
    {
        using var stream = new FileStream(Hid.Open(path, true), FileAccess.ReadWrite, 0, true);
        var answers = new int[steps.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            using var timeout = new CancellationTokenSource(ReplyMs);
            if (steps[i].Request is { } request)
            {
                var padded = new byte[caps.OutputLength]; // Windows 要求正好这么长
                request.CopyTo(padded, 0);
                await stream.WriteAsync(padded, timeout.Token).ConfigureAwait(false);
            }
            int? answer = null;
            while (answer == null)
            {
                var r = new byte[Math.Max(caps.InputLength, 64)];
                if (await stream.ReadAsync(r.AsMemory(0, caps.InputLength), timeout.Token).ConfigureAwait(false) > 0) answer = steps[i].Parse(r);
            }
            answers[i] = answer.Value;
        }
        return answers;
    }

    static int? Id(string path, string key)
    {
        int i = path.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        return i >= 0 && int.TryParse(path.AsSpan(i + 4, 4), System.Globalization.NumberStyles.HexNumber, null, out int id) ? id : null;
    }
}
