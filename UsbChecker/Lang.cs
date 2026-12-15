using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Markup;

namespace UsbChecker;

/// <summary>
/// 界面语言。代码里直接写中文，其他语言的译文在 lang/strings.json，Windows 版和 Mac 版共用。
/// 换语言后 XAML 里的文字马上变，设备信息靠重新扫描刷新。
/// </summary>
public sealed class Lang : INotifyPropertyChanged
{
    public static Lang Current { get; } = new();
    /// <summary>可选的语言，空 = 跟随系统。</summary>
    public static readonly (string Code, string Name)[] Choices = { ("", "跟随系统"), ("zh", "简体中文"), ("en", "English"), ("ja", "日本語") };

    static readonly Dictionary<string, string[]> Texts, WindowsNames;
    /// <summary>自检用：用到了但没有译文的文字。</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Missing = new();

    static Lang()
    {
        using var s = typeof(Lang).Assembly.GetManifestResourceStream("strings.json")!;
        var all = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string[]>>>(s)!;
        Texts = all["text"];
        WindowsNames = all["windowsNames"];
    }

    volatile string _code = "zh";
    /// <summary>实际使用的语言：zh、en 或 ja。</summary>
    public string Code => _code;

    public void Set(string choice)
    {
        string code = choice.Length > 0 ? choice : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        _code = code is "zh" or "ja" ? code : "en";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Code)));
    }

    static int Column => Current._code switch { "en" => 0, "ja" => 1, _ => -1 };

    public static string T(string zh)
    {
        int c = Column;
        if (c < 0) return zh;
        if (Texts.TryGetValue(zh, out var t)) return t[c];
        Missing[zh] = true;
        return zh;
    }

    public static string T(string zh, params object[] args) => string.Format(CultureInfo.CurrentCulture, T(zh), args);

    /// <summary>中文 Windows 给标准设备起的是中文名，换成其他语言时把认识的部分换掉。</summary>
    public static string DeviceName(string name)
    {
        int c = Column;
        if (c < 0 || !Chinese.IsMatch(name)) return name;
        foreach (var (zh, t) in WindowsNames) name = name.Replace(zh, t[c]);
        return name;
    }

    /// <summary>厂商表里写的是「Logitech 罗技」，其他语言只留英文。</summary>
    public static string Vendor(string name) => Column < 0 ? name : Chinese.Replace(name, "").Trim();

    static readonly Regex Chinese = new(@"[一-鿿]+");

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>XAML 里用 {local:T 中文}，换语言时自动更新。</summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TExtension : MarkupExtension
{
    readonly string _zh;
    public TExtension(string zh) => _zh = zh;

    public override object ProvideValue(IServiceProvider services) =>
        new Binding(nameof(Lang.Code)) { Source = Lang.Current, Mode = BindingMode.OneWay, Converter = Translate.Instance, ConverterParameter = _zh }.ProvideValue(services);

    sealed class Translate : IValueConverter
    {
        public static readonly Translate Instance = new();
        public object Convert(object value, Type type, object zh, CultureInfo culture) => Lang.T((string)zh);
        public object ConvertBack(object value, Type type, object zh, CultureInfo culture) => throw new NotSupportedException();
    }
}
