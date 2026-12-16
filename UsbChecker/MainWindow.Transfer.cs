using System.Windows;

namespace UsbChecker;

/// <summary>硬盘传输面板什么时候显示。</summary>
public partial class MainWindow
{
    readonly DiskTransfer _transfer = new();

    void OnTransfer(object sender, RoutedEventArgs e) => PinTransfer(TransferPanel.Visibility != Visibility.Visible);
    void OnTransferClose(object sender, RoutedEventArgs e) => PinTransfer(false);

    /// <summary>用户收起以后，这次拷完之前不再自动弹出来。</summary>
    bool _transferDismissed;

    void PinTransfer(bool show)
    {
        _settings.TransferPinned = show;
        _transferDismissed = !show;
        _settings.Save();
        ShowTransfer();
    }

    void ShowTransfer()
    {
        if (!_transfer.IsCopying) _transferDismissed = false;
        bool auto = _transfer.IsCopying && _settings.View.ShowTransfer;
        TransferPanel.DataContext = _transfer;
        TransferPanel.Visibility = _settings.TransferPinned || auto && !_transferDismissed ? Visibility.Visible : Visibility.Collapsed;
        BtnTransfer.Background = (System.Windows.Media.Brush)FindResource(TransferPanel.Visibility == Visibility.Visible ? "AccentSoft" : "Card");
        _sidebar.ShowTransfer(_transfer, auto || _settings.TransferPinned && _transfer.IsActive);
    }
}
