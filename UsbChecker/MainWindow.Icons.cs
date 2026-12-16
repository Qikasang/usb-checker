using System.Windows;

namespace UsbChecker;

/// <summary>给设备换图标。</summary>
public partial class MainWindow
{
    void OnIcon(object sender, RoutedEventArgs e)
    {
        if (DetailPanel.DataContext is not DeviceNode device) return;
        IconList.Children.Clear();
        foreach (var (id, glyph, name) in Icons.Choices)
        {
            var button = new System.Windows.Controls.Button
            {
                Content = new System.Windows.Controls.TextBlock { Text = glyph, FontFamily = (System.Windows.Media.FontFamily)FindResource("IconFont"), FontSize = 17, Foreground = Icons.ColorOf(glyph, false) },
                Width = 38, Height = 36, Padding = new Thickness(0), Margin = new Thickness(3), ToolTip = Lang.T(name),
                Background = (System.Windows.Media.Brush)FindResource(device.CustomIcon == id ? "AccentSoft" : "Card"),
            };
            button.Click += (_, _) => SetIcon(device, id);
            IconList.Children.Add(button);
        }
        BtnIconReset.IsEnabled = device.HasCustomIcon;
        IconError.Visibility = Visibility.Collapsed;
        IconPopup.IsOpen = true;
    }

    void OnIconReset(object sender, RoutedEventArgs e) { if (DetailPanel.DataContext is DeviceNode device) SetIcon(device, ""); }

    void OnIconPicture(object sender, RoutedEventArgs e)
    {
        if (DetailPanel.DataContext is not DeviceNode device) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = Lang.T("图片") + "|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.ico" };
        IconPopup.IsOpen = false;
        if (dialog.ShowDialog(this) != true) return;
        if (Icons.EncodePicture(dialog.FileName) is { } picture) { SetIcon(device, picture); return; }
        OnIcon(sender, e);
        IconError.Visibility = Visibility.Visible;
    }

    void SetIcon(DeviceNode device, string icon)
    {
        IconPopup.IsOpen = false;
        if (icon.Length == 0) _settings.Icons.Remove(device.NameKey);
        else _settings.Icons[device.NameKey] = icon;
        // 同型号的设备共用一个图标
        foreach (var n in _byId.Values.Concat(_devices)) if (n.CanRename && n.NameKey == device.NameKey) n.CustomIcon = icon;
        device.CustomIcon = icon;
        _settings.Save();
    }
}
