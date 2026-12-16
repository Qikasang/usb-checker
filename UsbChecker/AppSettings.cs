using System.IO;
using System.Text.Json;

namespace UsbChecker;

/// <summary>用户设置，存在 %APPDATA%\UsbChecker\settings.json。</summary>
public sealed class AppSettings
{
    /// <summary>设备标识 → 是否显示。没记录的设备用默认值。</summary>
    public Dictionary<string, bool> Shown { get; set; } = new();
    /// <summary>设备标识 → 用户起的名字。</summary>
    public Dictionary<string, string> Names { get; set; } = new();
    /// <summary>设备标识 → 用户选的图标，写法见 Icons.Choices。自己的图片是 png: 加 Base64。</summary>
    public Dictionary<string, string> Icons { get; set; } = new();
    /// <summary>没在拷文件时也显示硬盘传输面板。</summary>
    public bool TransferPinned { get; set; }
    /// <summary>用户拖出来的设备顺序。</summary>
    public List<OrderItem> Order { get; set; } = new();
    /// <summary>电量降到多少就高亮设备。</summary>
    public int LowBattery { get; set; } = 20;
    /// <summary>高亮时弹一次通知。</summary>
    public bool LowBatteryAlert { get; set; } = true;
    /// <summary>已经提醒过、还没充电的设备，重新打开软件也不会再弹。</summary>
    public HashSet<string> LowBatteryAlerted { get; set; } = new();
    /// <summary>打开软件后自动看看有没有新版本。</summary>
    public bool CheckUpdates { get; set; } = true;
    /// <summary>界面语言：zh、en、ja，空 = 跟随系统。</summary>
    public string Language { get; set; } = "";
    public ViewOptions View { get; set; } = new();
    public bool HideInTree { get; set; }
    public bool Locked { get; set; }
    public bool HasPosition { get; set; }
    public double Left { get; set; }
    public double Top { get; set; }
    /// <summary>用户拖出来的侧边栏大小，0 = 默认宽度 / 高度随内容变化。</summary>
    public double SidebarWidth { get; set; }
    public double SidebarHeight { get; set; }

    /// <summary>界面大小，百分比，主窗口和小窗共用。</summary>
    public int UiSize { get; set; } = 100;
    internal const int MinUiSize = 80, MaxUiSize = 200;
    internal double Scale => UiSize / 100.0;

    internal const int MinLowBattery = 5, MaxLowBattery = 50;
    internal static bool ReadOnly;

    static string FilePath => PathFor("UsbChecker");
    static string PathFor(string folder) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), folder, "settings.json");

    public static AppSettings Load()
    {
        var s = Read();
        s.View ??= new();
        s.Shown ??= new();
        s.Names ??= new();
        s.Icons ??= new();
        s.Order ??= new();
        s.LowBatteryAlerted ??= new();
        s.LowBattery = Math.Clamp(s.LowBattery, MinLowBattery, MaxLowBattery);
        s.UiSize = Math.Clamp(s.UiSize, MinUiSize, MaxUiSize);
        s.Language ??= "";
        Lang.Current.Set(ReadOnly ? "zh" : s.Language); // 自检按中文界面的文字检查
        ViewOptions.Current = s.View;
        s.View.PropertyChanged += (_, _) => s.Save();
        return s;
    }

    static AppSettings Read()
    {
        if (ReadOnly) return new();
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(File.Exists(FilePath) ? FilePath : PathFor("UsbMonitor") /* 改名前的设置 */)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save()
    {
        if (ReadOnly) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
