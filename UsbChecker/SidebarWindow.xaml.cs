using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace UsbChecker;

/// <summary>贴在屏幕左/右边缘的置顶小条。锁定后鼠标点击会穿过它，只有锁按钮能按。</summary>
public partial class SidebarWindow : Window
{
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;

    [StructLayout(LayoutKind.Sequential)] internal struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLongW(IntPtr h, int i, int v);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);

    const double DefaultWidth = 262, MinSideWidth = 190, MaxSideWidth = 600, MinSideHeight = 100;

    readonly AppSettings _settings;
    readonly System.Collections.ObjectModel.ObservableCollection<DeviceNode> _devices = new();
    readonly DragReorder _drag;
    readonly DispatcherTimer _hover = new() { Interval = TimeSpan.FromMilliseconds(50) };
    readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(600) };
    IntPtr _hwnd;
    bool _onLeft;              // 贴在屏幕左边
    bool _resizing;
    POINT _grabPoint;
    Size _grabSize;

    public event Action? OpenMain;
    public event Action? HideToTray;
    /// <summary>用户想选择显示哪些设备。</summary>
    public event Action? ChooseDevices;
    /// <summary>用户把设备拖成了新的顺序。</summary>
    internal event Action<IReadOnlyList<DeviceNode>>? Reordered;

    public SidebarWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        Items.ItemsSource = _devices;
        _drag = new DragReorder(Items);
        _drag.Reordered += devices => Reordered?.Invoke(devices);
        ApplySize();
        _hover.Tick += (_, _) => { if (GetCursorPos(out var p)) UpdateClickThrough(p.X, p.Y); };
        _hold.Tick += (_, _) => { _hold.Stop(); SetLocked(false); };
        IsVisibleChanged += (_, _) => ApplyLock();
        SizeChanged += (_, _) => Dock();
        ContentRendered += (_, _) => Dock();
        Closing += (_, e) => { e.Cancel = true; OpenMain?.Invoke(); };
    }

    internal bool IsLocked => _settings.Locked;
    internal int ShownCount => _devices.Count;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        SetWindowLongW(_hwnd, GWL_EXSTYLE, GetWindowLongW(_hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        if (_settings.HasPosition) { Left = _settings.Left; Top = _settings.Top; }
        else
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width;
            Top = wa.Top + wa.Height * 0.2;
        }
        ApplyLock();
    }

    public void SetDevices(List<DeviceNode> devices)
    {
        if (_drag.Dragging) return; // 松手后会再来一次
        DeviceOrder.Arrange(_devices, devices);
        EmptyText.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>硬盘之间拷文件时，在设备下面显示从哪里写到哪里。</summary>
    internal void ShowTransfer(DiskTransfer transfer, bool show)
    {
        TransferPanel.DataContext = transfer;
        TransferPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- 锁定 ----

    public void SetLocked(bool locked)
    {
        _settings.Locked = locked;
        _settings.Save();
        ApplyLock();
    }

    /// <summary>换语言后重写代码里设置的文字，并用适合该语言的字体。</summary>
    internal void ApplyLanguage(FontFamily font)
    {
        FontFamily = font;
        ApplyLock();
    }

    void ApplyLock()
    {
        bool locked = _settings.Locked;
        LockIcon.Text = locked ? "" : "";
        LockIcon.Foreground = (Brush)FindResource(locked ? "Accent" : "Text");
        LockButton.ToolTip = Lang.T(locked ? "按住 0.6 秒解锁" : "锁定，防止误触");
        OpenButton.Visibility = HideButton.Visibility = ChooseButton.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        HeaderText.Text = Lang.T(locked ? "已锁定" : "拖这里移动");
        Grips.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        if (_hwnd == IntPtr.Zero) return;
        if (locked && IsVisible) _hover.Start(); else _hover.Stop();
        SetClickThrough(locked);
    }

    internal void UpdateClickThrough(int x, int y)
    {
        if (!_settings.Locked || PresentationSource.FromVisual(LockButton) == null) return;
        var a = LockButton.PointToScreen(new Point(0, 0));
        var b = LockButton.PointToScreen(new Point(LockButton.ActualWidth, LockButton.ActualHeight));
        SetClickThrough(!(x >= a.X && x < b.X && y >= a.Y && y < b.Y));
    }

    // ---- 自检用：某一点上的点击实际会落到谁身上（不移动用户的鼠标） ----
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    bool HitAt(FrameworkElement el)
    {
        var p = el.PointToScreen(new Point(el.ActualWidth / 2, el.ActualHeight / 2));
        UpdateClickThrough((int)p.X, (int)p.Y);
        return WindowFromPoint(new POINT { X = (int)p.X, Y = (int)p.Y }) == _hwnd;
    }
    internal bool HitAtItems() => HitAt(Items);
    internal bool HitAtGrip() => HitAt(_onLeft ? GripCornerRight : GripCornerLeft);
    internal bool HitAtLock() => HitAt(LockButton);

    void SetClickThrough(bool on)
    {
        int style = GetWindowLongW(_hwnd, GWL_EXSTYLE);
        int want = on ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
        if (want != style) SetWindowLongW(_hwnd, GWL_EXSTYLE, want);
    }

    void OnLockDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_settings.Locked) { HeaderText.Text = Lang.T("继续按住…"); _hold.Start(); }
        else SetLocked(true);
    }

    void OnLockUp(object sender, MouseButtonEventArgs e) { e.Handled = true; CancelHold(); }
    void OnLockLeave(object sender, MouseEventArgs e) => CancelHold();

    void CancelHold()
    {
        if (!_hold.IsEnabled) return;
        _hold.Stop();
        HeaderText.Text = Lang.T("已锁定");
    }

    // ---- 大小 ----

    internal void ApplySize()
    {
        // 设置里记的是界面大小 100% 时的尺寸
        double scale = _settings.Scale;
        ((FrameworkElement)Content).LayoutTransform = new ScaleTransform(scale, scale);
        Width = (_settings.SidebarWidth > 0 ? Math.Clamp(_settings.SidebarWidth, MinSideWidth, MaxSideWidth) : DefaultWidth) * scale;
        if (_settings.SidebarHeight > 0)
        {
            SizeToContent = SizeToContent.Manual;
            Height = Math.Max(MinSideHeight, _settings.SidebarHeight) * scale;
        }
        else SizeToContent = SizeToContent.Height;
    }

    void OnResizeStart(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        GetCursorPos(out _grabPoint);
        _grabSize = new Size(ActualWidth, ActualHeight);
        _resizing = true;
    }

    void OnResize(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        // 窗口会跟着移动，所以按屏幕坐标算，不用 Thumb 给的相对位移
        if (!_resizing || !GetCursorPos(out var p) || PresentationSource.FromVisual(this) is not { CompositionTarget: { } ct }) return;
        double dx = (p.X - _grabPoint.X) / ct.TransformToDevice.M11, dy = (p.Y - _grabPoint.Y) / ct.TransformToDevice.M22;
        ResizeFrom(_grabSize, sender == GripBottom ? 0 : dx, sender == GripLeft || sender == GripRight ? 0 : dy);
    }

    /// <summary>从 start 大小开始，鼠标移动了 (dx, dy) 之后的大小。贴着屏幕的那条边不动。</summary>
    internal void ResizeFrom(Size start, double dx, double dy)
    {
        double scale = _settings.Scale;
        if (dx != 0) _settings.SidebarWidth = Math.Clamp((start.Width + (_onLeft ? dx : -dx)) / scale, MinSideWidth, MaxSideWidth);
        if (dy != 0) _settings.SidebarHeight = Math.Clamp((start.Height + dy) / scale, MinSideHeight, Math.Max(MinSideHeight, MaxHeight / scale));
        ApplySize();
    }

    void OnResizeEnd(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _resizing = false;
        _settings.Save();
    }

    void OnResizeReset(object sender, MouseButtonEventArgs e) => ResetSize();

    internal void ResetSize()
    {
        _resizing = false;
        _settings.SidebarWidth = _settings.SidebarHeight = 0;
        ApplySize();
        _settings.Save();
    }

    // ---- 位置 ----

    void OnHide(object sender, MouseButtonEventArgs e) { e.Handled = true; HideToTray?.Invoke(); }
    /// <summary>自检用：相当于点了一下隐藏按钮。</summary>
    internal void PressHide() => HideToTray?.Invoke();
    internal bool HitAtHide() => HitAt(HideButton);

    /// <summary>自检用：相当于点了一下齿轮。</summary>
    internal void PressChoose() => ChooseDevices?.Invoke();
    internal bool HitAtChoose() => HitAt(ChooseButton);
    void OnChoose(object sender, MouseButtonEventArgs e) { e.Handled = true; ChooseDevices?.Invoke(); }

    // 右键点设备：和托盘图标用同一种菜单
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    readonly System.Windows.Forms.ContextMenuStrip _menu = new();

    void OnItemMenu(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not DeviceNode device) return;
        e.Handled = true;
        BuildMenu(device);
        SetForegroundWindow(_hwnd); // 否则点别处时菜单不会关
        _menu.Show(System.Windows.Forms.Cursor.Position);
    }

    internal System.Windows.Forms.ContextMenuStrip BuildMenu(DeviceNode device)
    {
        _menu.Items.Clear();
        _menu.Items.Add(Lang.T("不在小窗里显示 {0}", device.ShortName).Replace("&", "&&"), null, (_, _) => device.Shown = false);
        _menu.Items.Add(Lang.T("选择显示哪些设备"), null, (_, _) => ChooseDevices?.Invoke());
        return _menu;
    }

    void OnOpen(object sender, MouseButtonEventArgs e) { e.Handled = true; OpenMain?.Invoke(); }

    void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (_settings.Locked) return;
        DragMove();
        Dock();
        _settings.HasPosition = true;
        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Save();
    }

    /// <summary>吸附到所在屏幕较近的左/右边缘，并保证不超出屏幕。</summary>
    void Dock()
    {
        if (_hwnd == IntPtr.Zero || PresentationSource.FromVisual(this) is not { CompositionTarget: { } ct }) return;
        double sx = ct.TransformToDevice.M11, sy = ct.TransformToDevice.M22;
        var px = new System.Drawing.Point((int)((Left + ActualWidth / 2) * sx), (int)((Top + 20) * sy));
        var wa = System.Windows.Forms.Screen.FromPoint(px).WorkingArea;
        double l = wa.Left / sx, r = wa.Right / sx, t = wa.Top / sy, b = wa.Bottom / sy;
        MaxHeight = b - t;
        if (!_resizing) _onLeft = Left + ActualWidth / 2 < (l + r) / 2;
        Left = _onLeft ? l : r - ActualWidth;
        // 只留靠屏幕内侧的拖拽边
        GripRight.Visibility = GripCornerRight.Visibility = _onLeft ? Visibility.Visible : Visibility.Collapsed;
        GripLeft.Visibility = GripCornerLeft.Visibility = _onLeft ? Visibility.Collapsed : Visibility.Visible;
        GripMark.HorizontalAlignment = _onLeft ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        GripMark.RenderTransform = new ScaleTransform(_onLeft ? 1 : -1, 1);
        Top = Math.Max(t, Math.Min(Top, b - ActualHeight));
    }
}
