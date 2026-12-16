using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace UsbChecker;

/// <summary>用户选择显示哪些内容。主窗口和侧边栏共用，改了立刻生效。</summary>
public sealed class ViewOptions : INotifyPropertyChanged
{
    /// <summary>当前生效的选项，由 AppSettings.Load 设置，供 XAML 绑定。</summary>
    public static ViewOptions Current { get; internal set; } = new();

    bool _rate = true, _poll = true, _speed, _battery = true, _glow = true, _storage = true, _transfer = true;
    public bool ShowRate { get => _rate; set => Set(ref _rate, value); }
    public bool ShowPoll { get => _poll; set => Set(ref _poll, value); }
    public bool ShowSpeed { get => _speed; set => Set(ref _speed, value); }
    public bool ShowBattery { get => _battery; set => Set(ref _battery, value); }
    public bool ShowStorage { get => _storage; set => Set(ref _storage, value); }
    /// <summary>硬盘之间拷文件时自动显示传输面板。</summary>
    public bool ShowTransfer { get => _transfer; set => Set(ref _transfer, value); }
    public bool ShowGlow { get => _glow; set => Set(ref _glow, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    void Set(ref bool field, bool value, [CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
