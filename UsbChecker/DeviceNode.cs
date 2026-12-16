using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UsbChecker;

public sealed class PropLine
{
    public PropLine(string key, string value) { Key = key; Value = value; }
    public string Key { get; }
    public string Value { get; }
}

/// <summary>一个分区的容量。</summary>
public sealed record VolumeLine(string Name, long Total, long Free)
{
    public double UsedShare => Total > 0 ? 1 - Free / (double)Total : 0;
    /// <summary>剩余不到一成时横条变红。</summary>
    public Brush BarBrush => Free < Total * 0.1 ? Icons.Red : Icons.Green;
    public string Text => Lang.T("剩 {0} / 共 {1}", Size(Free), Size(Total));

    internal static string Size(long b) => b switch
    {
        >= 1L << 40 => $"{b / (double)(1L << 40):0.##} TB",
        >= 1L << 30 => $"{b / (double)(1L << 30):0.#} GB",
        _ => $"{b / (double)(1L << 20):0} MB",
    };
}

internal static class Icons
{
    public const string Mouse = "";
    public const string Keyboard = "";
    public const string Game = "";
    public const string Usb = "";
    public const string Drive = "";
    public const string Audio = "";
    public const string Camera = "";
    public const string Bluetooth = "";
    public const string Network = "";
    public const string Printer = "";
    public const string Chip = "";
    public const string Devices = "";
    public const string Wireless = "";
    public const string Hub = "\uE968";

    static Brush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
    internal static readonly Brush Green = B(0x5B, 0xD6, 0x8A), Red = B(0xFF, 0x7A, 0x70), Accent = B(0x4D, 0xB8, 0xFF);
    static readonly Brush Blue = B(0x5A, 0xB0, 0xFF), Violet = B(0xB1, 0x8C, 0xFF), Orange = B(0xFF, 0xB0, 0x5C),
        Teal = B(0x4F, 0xD1, 0xC5), Pink = B(0xFF, 0x8F, 0xB8), Gray = B(0x9A, 0xA4, 0xB8);

    public static Brush ColorOf(string icon, bool hub) => hub ? Gray : icon switch
    {
        Mouse => Blue, Keyboard => Violet, Audio => Pink, Drive => Green, Camera => Orange, Game => Orange,
        Bluetooth => Blue, Network or Wireless => Teal, "\uE7F5" or "\uE720" => Pink, "\uE7F1" => Green, "\uE8EA" or "\uE70A" or "\uE7F4" => Blue,
        "\uE70F" => Violet, "\uEA80" or "\uE735" => Orange, "\uEB52" => Red, "\uE8D6" => Teal, _ => Gray,
    };

    /// <summary>用户可以换的图标。编号和 Mac 版一致，存在设置里，不能改。</summary>
    internal static readonly (string Id, string Glyph, string Name)[] Choices =
    {
        ("mouse", Mouse, "鼠标"), ("keyboard", Keyboard, "键盘"), ("gamepad", Game, "手柄"), ("headphones", Audio, "耳机"), ("speaker", "\uE7F5", "音箱"),
        ("microphone", "\uE720", "麦克风"), ("drive", Drive, "硬盘"), ("sdcard", "\uE7F1", "存储卡"), ("camera", Camera, "摄像头"), ("phone", "\uE8EA", "手机"),
        ("tablet", "\uE70A", "平板"), ("pen", "\uE70F", "数位板"), ("display", "\uE7F4", "显示器"), ("printer", Printer, "打印机"), ("music", "\uE8D6", "音乐设备"),
        ("light", "\uEA80", "灯"), ("receiver", Wireless, "接收器"), ("network", Network, "网卡"), ("bluetooth", Bluetooth, "蓝牙"), ("hub", Hub, "集线器"),
        ("chip", Chip, "芯片"), ("usb", Usb, "USB"), ("star", "\uE735", "星星"), ("heart", "\uEB52", "爱心"),
    };

    internal const string PicturePrefix = "png:";
    const int PictureSize = 96;

    /// <summary>把用户选的图片缩小，变成可以存进设置的文字。打不开时返回 null。</summary>
    internal static string? EncodePicture(string file)
    {
        try
        {
            var source = BitmapFrame.Create(new Uri(file), BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            double scale = Math.Min(1, PictureSize / (double)Math.Max(source.PixelWidth, source.PixelHeight));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(new TransformedBitmap(source, new ScaleTransform(scale, scale))));
            using var s = new MemoryStream();
            encoder.Save(s);
            return PicturePrefix + Convert.ToBase64String(s.ToArray());
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException or ArgumentException or OverflowException or System.Runtime.InteropServices.COMException) { return null; }
    }

    internal static ImageSource? DecodePicture(string icon)
    {
        if (!icon.StartsWith(PicturePrefix, StringComparison.Ordinal)) return null;
        try
        {
            var image = BitmapFrame.Create(new MemoryStream(Convert.FromBase64String(icon[PicturePrefix.Length..])), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or FileFormatException or IOException) { return null; } // 设置文件被改坏了，用原图标
    }
}

public sealed class DeviceNode : INotifyPropertyChanged
{
    public string Key { get; init; } = "";
    public string Name { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Icon { get; set; } = Icons.Usb;
    public bool IsPlaceholder { get; init; }
    public bool IsHub { get; set; }
    public double TextOpacity => IsPlaceholder ? 0.45 : 1.0;
    public DeviceNode? Parent { get; set; }
    public ObservableCollection<DeviceNode> Children { get; } = new();
    public List<PropLine> Props { get; } = new();
    public List<string> Endpoints { get; } = new();
    public bool HasEndpoints => Endpoints.Count > 0;

    internal int Port;                         // 在父 Hub 上的端口号，0 = 未知
    internal List<string> DetailParts { get; } = new();

    bool _expanded;
    public bool IsExpanded { get => _expanded; set { if (_expanded != value) { _expanded = value; On(); } } }

    bool _selected;
    public bool IsSelected { get => _selected; set { if (_selected != value) { _selected = value; On(); } } }

    double _glow;
    public double Glow { get => _glow; set { if (Math.Abs(_glow - value) > 0.001) { _glow = value; On(); } } }

    string _rate = "";
    public string RateText
    {
        get => _rate;
        set { if (_rate != value) { _rate = value; On(); On(nameof(HasRate)); } }
    }
    public bool HasRate => _rate.Length > 0;

    long _total;
    public long TotalHits => _total;
    public string TotalText => _total == 0 ? Lang.T("还没有收到输入") : Lang.T("累计 {0} 次输入事件", _total.ToString("N0"));

    // ---- 可选择显示的实体设备 ----
    string _speed = "";
    /// <summary>连接速度，例如「全速 12 Mbps」。蓝牙设备没有。</summary>
    public string SpeedText { get => _speed; internal set => _speed = value; }
    public bool HasSpeed => _speed.Length > 0;
    /// <summary>去掉「全速/高速」，只留最后的数字和单位，例如「12 Mbps」。</summary>
    public string SpeedShort => _speed.EndsWith("bps", StringComparison.Ordinal) ? string.Join(' ', _speed.Split(' ')[^2..]) : _speed;
    public string SpeedOrDash => HasSpeed ? SpeedShort : "—";
    /// <summary>设备自己声明的最高回报率，0 = 不知道。</summary>
    internal double PollHz;
    public string PollOrDash => PollHz > 0 ? $"{PollHz:0} Hz" : "—";
    public bool HasDetail => Detail.Length > 0;
    public Brush TileBrush => Icons.ColorOf(IconGlyph, IsHub && !HasCustomIcon);

    string _customIcon = "";
    /// <summary>用户选的图标，空 = 用原来的。Icon 仍然是设备真正的类型。</summary>
    internal string CustomIcon
    {
        get => _customIcon;
        set
        {
            if (_customIcon == value) return;
            _customIcon = value;
            IconPicture = Icons.DecodePicture(value);
            foreach (var name in new[] { nameof(IconGlyph), nameof(IconPicture), nameof(HasCustomIcon), nameof(TileBrush) }) On(name);
        }
    }
    public ImageSource? IconPicture { get; private set; }
    string? ChosenGlyph => Array.Find(Icons.Choices, c => c.Id == _customIcon).Glyph;
    public bool HasCustomIcon => IconPicture != null || ChosenGlyph != null;
    public string IconGlyph => IconPicture != null ? "" : ChosenGlyph ?? Icon;

    public bool IsDevice { get; internal set; }
    /// <summary>系统给的原始名字，不随界面语言变，用来记住用户的设置。</summary>
    internal string RawName = "";
    internal string PrefKey = "";
    internal bool DefaultShown = true;
    internal uint BluetoothDevNode;           // 非 0 = 蓝牙设备，可查连接状态和电量

    internal IReadOnlyList<uint> BluetoothServices = Array.Empty<uint>();

    bool _shown = true;
    public bool Shown { get => _shown; set { if (_shown != value) { _shown = value; On(); ShownChanged?.Invoke(this); } } }
    internal Action<DeviceNode>? ShownChanged;

    bool _inTree = true;
    public bool InTree { get => _inTree; set { if (_inTree != value) { _inTree = value; On(); } } }

    /// <summary>设备是否在线。接收器插着但鼠标关机、蓝牙已配对但没连上，都算离线。</summary>
    public bool Online { get; internal set; } = true;

    string? _linked;
    /// <summary>接收器上配对设备的真实名字。</summary>
    public string? LinkedName { get => _linked; internal set { if (_linked != value) { _linked = value; On(); On(nameof(ShortName)); On(nameof(Title)); On(nameof(DefaultTitle)); On(nameof(OriginalNameHint)); On(nameof(HasBattery)); } } }

    string _custom = "";
    /// <summary>用户起的名字，空 = 用原名。</summary>
    public string CustomName
    {
        get => _custom;
        set { if (_custom != value) { _custom = value; On(); On(nameof(ShortName)); On(nameof(Title)); CustomNameChanged?.Invoke(this); } }
    }
    internal Action<DeviceNode>? CustomNameChanged;
    public bool CanRename => IsDevice || IsHub;
    /// <summary>设备换了 USB 口名字仍然跟着走；Hub 按所在位置区分。</summary>
    internal string NameKey => PrefKey.Length > 0 ? PrefKey : Key;

    public string ShortName => HasCustomName ? _custom.Trim() : _linked ?? Name;
    bool HasCustomName => !string.IsNullOrWhiteSpace(_custom);
    /// <summary>主窗口里的标题：有配对设备时先写真实名字，再写接收器名。</summary>
    public string Title => HasCustomName ? _custom.Trim() : DefaultTitle;
    public string DefaultTitle => _linked != null && _linked != Name ? Lang.T("{0}（{1}）", _linked, Name) : Name;
    public string OriginalNameHint => Lang.T("原名：{0}。清空就恢复原名。", DefaultTitle);

    string _battery = "";
    public string BatteryText { get => _battery; internal set { if (_battery != value) { _battery = value; On(); On(nameof(Title)); On(nameof(HasBattery)); } } }

    bool _low;
    public bool BatteryLow { get => _low; internal set { if (_low != value) { _low = value; On(); } } }

    public bool HasBattery => _battery.Length > 0;

    int? _level;
    /// <summary>电量要主动去问的设备（罗技、迈从、Compx）。蓝牙的电量由 Windows 提供，不算。</summary>
    internal bool CanReadBattery;
    internal int? BatteryLevel { get => _level; set { if (_level != value) { _level = value; On(nameof(BatteryFill)); On(nameof(HasBatteryLevel)); } } }
    public bool HasBatteryLevel => _level != null;
    /// <summary>电池图形里填充条的宽度（满格 17）。</summary>
    public double BatteryFill => Math.Max(2, 17 * Math.Clamp(_level ?? 0, 0, 100) / 100.0);

    // ---- 流量 ----
    internal long WindowBytes;
    double _average;                          // 平滑后的字节/秒，比例不会跳来跳去

    /// <summary>有没有办法测到它的流量。</summary>
    public bool Measurable { get; internal set; }
    public string DataText { get; private set; } = "";
    public string DataOrDash => Measurable ? DataText : "—";
    /// <summary>侧边栏里的一行：流量，有输入时再加次数。</summary>
    public string LiveText => DiskText.Length > 0 ? DiskText : Measurable ? HasRate ? $"{DataText} · {RateText}" : DataText : RateText;
    public bool HasLive => LiveText.Length > 0;
    public bool IsLive { get; private set; }

    /// <summary>硬盘正在读写时分开显示，例如「写 35 MB/s」。</summary>
    string DiskText
    {
        get
        {
            var parts = new List<string>();
            if (ReadRate > 0) parts.Add(Lang.T("读 {0}", FormatRate(ReadRate)));
            if (WriteRate > 0) parts.Add(Lang.T("写 {0}", FormatRate(WriteRate)));
            return string.Join(" · ", parts);
        }
    }
    internal double ReadRate, WriteRate;

    // ---- 回报率测试 ----
    public bool CanTestPoll => Icon is Icons.Mouse or Icons.Game && Measurable;
    string? _pollHint;
    public string PollHint { get => _pollHint ?? Lang.T(Icon == Icons.Game ? "点开始后，快速不停地转动摇杆 5 秒。" : "点开始后，快速不停地画圈 5 秒。"); internal set { _pollHint = value; On(); } }
    PollResult? _poll;
    public bool HasPollResult => _poll != null;
    public string PollAverage => $"{_poll?.Average:0} Hz";
    public string PollPeak => $"{_poll?.Peak:0} Hz";
    public string PollSteady => $"{_poll?.Steady * 100:0}%";

    /// <summary>重新扫描后节点是新建的，把测试结果接过来。</summary>
    internal void KeepPollResult(DeviceNode old) { if (old._poll != null) SetPollResult(old._poll); }

    internal void SetPollResult(PollResult? r)
    {
        _poll = r;
        _pollHint = null;
        foreach (var name in new[] { nameof(HasPollResult), nameof(PollAverage), nameof(PollPeak), nameof(PollSteady), nameof(PollHint) }) On(name);
        if (r == null) return;
        // 接收器下面的子设备自己没有声明，用所在 USB 设备的
        double limit = 0;
        for (var n = this; n != null && limit == 0; n = n.Parent) limit = n.PollHz;
        PollHint = limit == 0 ? Lang.T("设备没有声明上限，可以和包装上写的对比。")
            : r.Peak >= limit * 0.9 ? Lang.T("达到了设备声明的上限 {0} Hz。", limit)
            : Lang.T("没到设备声明的上限 {0} Hz。可能是动得不够快，或者设备的驱动里设了较低的回报率。", limit);
    }

    // ---- 容量 ----
    public IReadOnlyList<VolumeLine> Volumes { get; private set; } = Array.Empty<VolumeLine>();
    /// <summary>是硬盘、U 盘或读卡器。</summary>
    public bool IsStorage { get; private set; }
    public bool HasVolumes => Volumes.Count > 0;
    public bool NoVolumes => IsStorage && !HasVolumes;
    /// <summary>所有分区加起来，给侧边栏和设备列表用。</summary>
    public VolumeLine StorageTotal => new("", Volumes.Sum(v => v.Total), Volumes.Sum(v => v.Free));
    public string StorageText => HasVolumes ? StorageTotal.Text : Lang.T("没有插卡或没有分区");
    public string FreeShort => Lang.T("剩 {0}", VolumeLine.Size(StorageTotal.Free));

    internal void SetVolumes(List<VolumeLine> volumes)
    {
        if (IsStorage && volumes.SequenceEqual(Volumes)) return;
        IsStorage = true;
        Volumes = volumes;
        foreach (var name in new[] { nameof(IsStorage), nameof(Volumes), nameof(HasVolumes), nameof(NoVolumes), nameof(StorageTotal), nameof(StorageText), nameof(FreeShort) }) On(name);
    }

    internal void SetTraffic(double bytesPerSecond)
    {
        _average = bytesPerSecond < 1 && _average < 1 ? 0 : (_average + bytesPerSecond) / 2;
        DataText = FormatRate(bytesPerSecond);
        IsLive = bytesPerSecond > 0 || HasRate;
        On(nameof(DataOrDash)); On(nameof(LiveText)); On(nameof(HasLive)); On(nameof(IsLive));
    }

    internal static string FormatRate(double b) => b switch
    {
        < 1024 => $"{b:0} B/s",
        < 1024 * 1024 => $"{b / 1024:0.#} KB/s",
        _ => $"{b / 1024 / 1024:0.#} MB/s",
    };

    /// <summary>集线器上的设备，用来显示分流比例。</summary>
    public IEnumerable<DeviceNode> SplitItems => IsHub ? Children.Where(c => !c.IsPlaceholder && c.Port > 0) : Enumerable.Empty<DeviceNode>();
    public bool HasSplit => SplitItems.Any();
    /// <summary>占上级集线器流量的比例，0 到 1。</summary>
    public double Share { get; private set; }
    public string ShareText { get; private set; } = "";
    public string SplitSummary { get; private set; } = "";

    bool HasAnyDevice => IsDevice || Children.Any(c => c.HasAnyDevice);

    internal void UpdateSplit()
    {
        var items = SplitItems.ToList();
        if (items.Count == 0) return;
        double sum = items.Sum(c => c._average);
        foreach (var c in items)
        {
            c.Share = sum > 0 ? c._average / sum : 0;
            c.ShareText = !c.Measurable ? Lang.T(c.HasAnyDevice ? "测不到" : "没有设备") : sum > 0 ? $"{c.Share:P0} · {FormatRate(c._average)}" : "0 B/s";
            c.On(nameof(Share)); c.On(nameof(ShareText));
        }
        SplitSummary = sum > 0 ? Lang.T("合计 {0}", FormatRate(sum)) : Lang.T("现在没有流量");
        if (sum > 0 && LinkBitsPerSecond is > 0 and var link)
        {
            double used = sum * 8 / link;
            SplitSummary = Lang.T("合计 {0}，占上行 {1} 的 {2}", FormatRate(sum), SpeedShort, used < 0.001 ? Lang.T("不到 0.1%") : used.ToString("P1"));
        }
        On(nameof(SplitSummary));
    }

    double LinkBitsPerSecond
    {
        get
        {
            var parts = SpeedShort.Split(' ');
            return parts.Length > 1 && double.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out double v) ? v * (parts[1].StartsWith('G') ? 1e9 : 1e6) : 0;
        }
    }

    internal long LastHitTicks;
    internal int WindowCount;

    int _gaps;
    long _gapTicks;
    bool _mouseInput;

    internal void Hit(InputReading input, InputKind kind)
    {
        LastHitTicks = input.LastTicks;
        WindowCount += input.Count;
        _total += input.Count;
        if (kind == InputKind.Other) return; // 键盘只在按键变化时上报，看不出回报率
        _mouseInput = kind == InputKind.Mouse;
        _gaps += input.Gaps;
        _gapTicks += input.GapTicks;
    }

    /// <summary>每秒更新一次。鼠标和手柄显示移动时的回报率，其他设备显示这一秒的次数。</summary>
    internal void UpdateRate(bool showPoll, bool foreground)
    {
        double hz = _gapTicks > 0 ? _gaps * (double)System.Diagnostics.Stopwatch.Frequency / _gapTicks : 0;
        if (showPoll && !IsHub && _gaps >= 5) // 太少算不准
            RateText = _mouseInput && !foreground && hz is > 110 and < 140 ? "≥125 Hz" : $"{hz:0} Hz"; // 后台的鼠标被 Windows 限到 125，实际只会更高
        else RateText = WindowCount > 0 ? Lang.T("{0} 次/秒", WindowCount) : "";
        WindowCount = _gaps = 0;
        _gapTicks = 0;
    }

    internal void NotifyTotal() => On(nameof(TotalText));

    public event PropertyChangedEventHandler? PropertyChanged;
    void On([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
