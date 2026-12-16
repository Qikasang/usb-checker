using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace UsbChecker;

public partial class MainWindow : Window
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    const int WM_DEVICECHANGE = 0x0219;
    const int DBT_DEVNODES_CHANGED = 0x0007;
    const double GlowMs = 450;

    readonly ObservableCollection<DeviceNode> _roots = new();
    readonly HashSet<DeviceNode> _active = new();
    Dictionary<string, DeviceNode> _byId = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<IntPtr, DeviceNode> _byHandle = new();
    readonly HashSet<IntPtr> _unknownHandles = new();

    readonly DispatcherTimer _glowTimer;
    readonly DispatcherTimer _rateTimer;
    readonly DispatcherTimer _refreshDebounce;
    bool _refreshing, _refreshAgain;
    int _inputThisSecond;
    readonly InputMonitor _input = new();
    readonly Traffic _traffic = new();
    bool _sampling;
    long _lastSample = Stopwatch.GetTimestamp(), _lastRates = Stopwatch.GetTimestamp();

    readonly AppSettings _settings = AppSettings.Load();
    readonly SidebarWindow _sidebar;
    readonly System.Windows.Forms.NotifyIcon _tray;
    readonly DispatcherTimer _batteryTimer;
    readonly Dictionary<string, BatteryReading> _batteries = new(StringComparer.OrdinalIgnoreCase);
    List<DeviceNode> _devices = new();
    bool _readingBatteries;
    DateTime _lastBatteryRead;
    static readonly TimeSpan FirstWakeWait = TimeSpan.FromSeconds(3);
    TimeSpan _wakeWait = FirstWakeWait;

    public MainWindow()
    {
        InitializeComponent();
        ApplyUiSize();
        Width = Math.Min(Width * _settings.Scale, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height * _settings.Scale, SystemParameters.WorkArea.Height);
        Tree.ItemsSource = _roots;

        _glowTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        _glowTimer.Tick += (_, _) => { TakeInput(); UpdateGlow(); };
        _rateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _rateTimer.Tick += async (_, _) => { UpdateRates(); await SampleTrafficAsync(); };
        _refreshDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _refreshDebounce.Tick += async (_, _) => { _refreshDebounce.Stop(); await RefreshAsync(); };

        ChkHideInTree.IsChecked = _settings.HideInTree;
        _sidebar = new SidebarWindow(_settings);
        _sidebar.OpenMain += ShowMain;
        _sidebar.HideToTray += HideSidebar;
        _sidebar.Reordered += OnReordered;
        _sidebar.ChooseDevices += () =>
        {
            ShowMain();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => OnPick(this, new RoutedEventArgs())); // 等主窗口到最前面，否则弹出的面板会马上关掉
        };
        new DragReorder(Tree).Reordered += OnReordered;
        _tray = CreateTray();
        ApplyLanguage();
        _batteryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _batteryTimer.Tick += async (_, _) =>
        {
            _ = AutoCheckUpdateAsync();
            UpdateBluetooth();
            if (DateTime.UtcNow - _lastBatteryRead > TimeSpan.FromMinutes(2)) await ReadBatteriesAsync();
        };
    }

    // ---- 侧边栏 ----

    System.Windows.Forms.NotifyIcon CreateTray()
    {
        using var ico = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
        var menu = new System.Windows.Forms.ContextMenuStrip();
        var open = menu.Items.Add("", null, (_, _) => ShowMain());
        var side = menu.Items.Add("", null, (_, _) => ShowSidebar());
        var lockItem = menu.Items.Add("", null, (_, _) => _sidebar.SetLocked(!_sidebar.IsLocked));
        var quit = menu.Items.Add("", null, (_, _) => Quit());
        _updateMenu = () =>
        {
            open.Text = Lang.T("打开主窗口");
            side.Text = Lang.T("显示小窗");
            lockItem.Text = Lang.T(_sidebar.IsLocked ? "解锁侧边栏" : "锁定侧边栏");
            quit.Text = Lang.T("退出");
        };
        menu.Opening += (_, _) => _updateMenu();
        _ = menu.Handle; // 提前加载菜单要用的组件，这样 exe 被替换后菜单仍然能打开
        var tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(ico, System.Windows.Forms.SystemInformation.SmallIconSize), Text = "USB Checker", ContextMenuStrip = menu, Visible = true
        };
        // 小窗被隐藏时单击就恢复小窗，其他时候双击打开主窗口
        tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) RestoreFromTray(); };
        tray.DoubleClick += (_, _) => { if (!_justRestored) ShowMain(); };
        return tray;
    }

    Action _updateMenu = () => { };

    // ---- 语言 ----

    void OnLang(object sender, RoutedEventArgs e)
    {
        FillLanguages();
        LangPopup.IsOpen = true;
    }

    void FillLanguages()
    {
        LangList.Children.Clear();
        foreach (var (code, name) in Lang.Choices)
        {
            bool on = code == _settings.Language;
            var button = new System.Windows.Controls.Button
            {
                Content = code.Length == 0 ? Lang.T(name) : name, Margin = new Thickness(2),
                Background = (System.Windows.Media.Brush)FindResource(on ? "AccentSoft" : "Panel"),
                Foreground = (System.Windows.Media.Brush)FindResource(on ? "Accent" : "Text"),
            };
            button.Click += async (_, _) => { LangPopup.IsOpen = false; await SetLanguageAsync(code); };
            LangList.Children.Add(button);
        }
    }

    async Task SetLanguageAsync(string choice)
    {
        _settings.Language = choice;
        _settings.Save();
        Lang.Current.Set(choice);
        ApplyLanguage();
        await RefreshAsync(); // 设备信息里的文字在扫描时生成
    }

    void ApplyLanguage()
    {
        // 日文汉字要用日文字体，否则会显示成中文字形
        string han = Lang.Current.Code == "ja" ? "Yu Gothic UI, Microsoft YaHei UI" : "Microsoft YaHei UI";
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI, " + han);
        _updateMenu();
        _sidebar.ApplyLanguage(FontFamily);
        InputRateText.Text = "";
        if (!_updating) ShowUpdate(_update);
    }

    /// <summary>开机自动启动时用：不弹主窗口，只显示侧边栏。</summary>
    internal void StartInBackground()
    {
        new WindowInteropHelper(this).EnsureHandle();
        ShowSidebar();
    }

    void ShowSidebar()
    {
        PickPopup.IsOpen = false;
        _sidebar.Show();
        Hide();
    }

    bool InBackground => !IsVisible && !_sidebar.IsVisible;
    bool _justRestored, _hintShown;

    void HideSidebar()
    {
        _sidebar.Hide();
        if (_hintShown || AppSettings.ReadOnly) return;
        _hintShown = true;
        _tray.ShowBalloonTip(4000, Lang.T("USB Checker 还在后台运行"), Lang.T("点托盘图标恢复小窗，右键可以退出。"), System.Windows.Forms.ToolTipIcon.None);
    }

    async void RestoreFromTray()
    {
        if (!InBackground) return;
        ShowSidebar();
        // 习惯双击的人第二下不应该又把主窗口打开
        _justRestored = true;
        await Task.Delay(700);
        _justRestored = false;
    }

    internal void ShowMain()
    {
        _sidebar.Hide();
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    void OnToSidebar(object sender, RoutedEventArgs e) => ShowSidebar();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized) ShowSidebar();
    }

    /// <summary>
    /// 直接结束进程。运行中的 exe 如果被替换，逐个关窗口会中途出错，留下一个关不掉也打不开的进程。
    /// 设置在每次改动时就已保存，这里不需要再存。
    /// </summary>
    void Quit()
    {
        try { _tray.Visible = false; } // 否则托盘图标会残留
        finally { Environment.Exit(0); }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e) => Quit();

    // ---- 选择显示哪些设备 ----

    void OnPick(object sender, RoutedEventArgs e)
    {
        ApplyUiSize();
        ShowLowBattery();
        ChkAutoStart.IsChecked = AutoStart.Enabled; // 用户可能在任务管理器里改过
        ChkAutoUpdate.Visibility = BtnCheckUpdate.Visibility = Updater.Enabled ? Visibility.Visible : Visibility.Collapsed;
        ChkAutoUpdate.IsChecked = _settings.CheckUpdates;
        CheckUpdateText.Text = Lang.T("现在的版本：{0}", Updater.Current);
        PickPopup.IsOpen = true;
    }

    // ---- 界面大小 ----

    void OnSizeLess(object sender, RoutedEventArgs e) => SetUiSize(_settings.UiSize - 10);
    void OnSizeMore(object sender, RoutedEventArgs e) => SetUiSize(_settings.UiSize + 10);

    protected override void OnPreviewMouseWheel(System.Windows.Input.MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control || e.Delta == 0) return;
        e.Handled = true;
        SetUiSize(_settings.UiSize + (e.Delta > 0 ? 10 : -10));
    }

    void SetUiSize(int percent)
    {
        _settings.UiSize = Math.Clamp(percent, AppSettings.MinUiSize, AppSettings.MaxUiSize);
        _settings.Save();
        ApplyUiSize();
        _sidebar.ApplySize();
    }

    void ApplyUiSize()
    {
        double scale = _settings.Scale;
        var screen = SystemParameters.WorkArea;
        ((FrameworkElement)Content).LayoutTransform = new System.Windows.Media.ScaleTransform(scale, scale);
        MinWidth = Math.Min(820 * scale, screen.Width);
        MinHeight = Math.Min(460 * scale, screen.Height);
        PickPanel.MaxHeight = (screen.Height - 24) / scale; // 小屏幕上放不下时可以滚动
        UiSizeText.Text = Lang.T("界面大小 {0}%", _settings.UiSize);
        BtnSizeLess.IsEnabled = _settings.UiSize > AppSettings.MinUiSize;
        BtnSizeMore.IsEnabled = _settings.UiSize < AppSettings.MaxUiSize;
    }

    void OnAutoStart(object sender, RoutedEventArgs e)
    {
        try { AutoStart.Enabled = ChkAutoStart.IsChecked == true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { } // 被公司策略或安全软件拦住
        ChkAutoStart.IsChecked = AutoStart.Enabled;
    }

    // ---- 更新 ----

    Release? _update;
    Version? _announced;
    bool _updating;
    DateTime _lastUpdateCheck;

    async Task AutoCheckUpdateAsync()
    {
        if (!Updater.Enabled || !_settings.CheckUpdates || AppSettings.ReadOnly || _updating || DateTime.UtcNow - _lastUpdateCheck < TimeSpan.FromHours(24)) return;
        _lastUpdateCheck = DateTime.UtcNow;
        try { ShowUpdate(await Updater.CheckAsync()); }
        catch (Exception ex) when (IsUpdateError(ex)) { } // 自动检查失败不打扰用户，明天再试
    }

    static bool IsUpdateError(Exception ex) => ex is System.Net.Http.HttpRequestException or OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException;

    void ShowUpdate(Release? release)
    {
        _update = release;
        BtnUpdate.Visibility = release != null ? Visibility.Visible : Visibility.Collapsed;
        if (release == null) return;
        UpdateText.Text = Lang.T("更新到 {0}", release.Version);
        UpdateTitle.Text = Lang.T("有新版本 {0}", release.Version);
        UpdateInfo.Text = Lang.T("现在是 {0}。下载约 {1} MB，换好后软件会自动重新打开，设置都保留。", Updater.Current, Math.Max(1, release.Size / 1_000_000));
        if (_announced == release.Version || IsVisible || AppSettings.ReadOnly) return;
        _announced = release.Version; // 主窗口没开着时，每个版本只提醒一次
        _tray.ShowBalloonTip(5000, Lang.T("有新版本 {0}", release.Version), Lang.T("打开主窗口，点右上角的更新按钮。"), System.Windows.Forms.ToolTipIcon.None);
    }

    void OnUpdate(object sender, RoutedEventArgs e) => UpdatePopup.IsOpen = true;

    void OnUpdatePage(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo(Updater.ReleasesPage) { UseShellExecute = true });

    void OnAutoUpdate(object sender, RoutedEventArgs e)
    {
        _settings.CheckUpdates = ChkAutoUpdate.IsChecked == true;
        _settings.Save();
    }

    async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        BtnCheckUpdate.IsEnabled = false;
        CheckUpdateText.Text = Lang.T("正在检查…");
        try
        {
            var found = await Updater.CheckAsync();
            _lastUpdateCheck = DateTime.UtcNow;
            ShowUpdate(found);
            CheckUpdateText.Text = found == null ? Lang.T("已经是最新版本 {0}", Updater.Current) : Lang.T("有新版本 {0}", found.Version);
            if (found != null) { PickPopup.IsOpen = false; UpdatePopup.IsOpen = true; }
        }
        catch (Exception ex) when (IsUpdateError(ex)) { CheckUpdateText.Text = Lang.T("连不上 GitHub，请稍后再试。"); }
        finally { BtnCheckUpdate.IsEnabled = true; }
    }

    async void OnInstallUpdate(object sender, RoutedEventArgs e)
    {
        if (_updating || _update is not { } release || Environment.ProcessPath is not { } exe) return;
        _updating = true;
        BtnInstall.IsEnabled = false;
        UpdateProgress.Value = 0;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateInfo.Text = Lang.T("正在下载…");
        try
        {
            var progress = new Progress<double>(p => UpdateProgress.Value = p);
            string fresh = await Task.Run(() => Updater.DownloadAsync(release, exe, progress, CancellationToken.None));
            Updater.Install(fresh, exe, release.Version);
            Quit();
        }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            UpdateInfo.Text = ex switch
            {
                InvalidDataException => Lang.T("下载的文件核对不上，没有安装。请稍后再试。"),
                UnauthorizedAccessException => Lang.T("这个文件夹不允许修改，请点「打开下载页面」自己下载。"),
                System.Net.Http.HttpRequestException or OperationCanceledException => Lang.T("连不上 GitHub，请稍后再试。"),
                _ => Lang.T("没有更新成功，现在的版本不受影响。请点「打开下载页面」自己下载。"),
            };
        }
        finally
        {
            _updating = false;
            BtnInstall.IsEnabled = true;
            UpdateProgress.Visibility = Visibility.Collapsed;
        }
    }

    void OnHideInTree(object sender, RoutedEventArgs e)
    {
        _settings.HideInTree = ChkHideInTree.IsChecked == true;
        _settings.Save();
        UpdateShown();
    }

    void OnShownChanged(DeviceNode n)
    {
        _settings.Shown[n.PrefKey] = n.Shown;
        // 同一个设备可能有两个节点（例如蓝牙经典 + 低功耗），一起切换
        foreach (var other in _devices) if (other.PrefKey == n.PrefKey) other.Shown = n.Shown;
        _settings.Save();
        UpdateShown();
    }

    void OnCustomNameChanged(DeviceNode n)
    {
        if (string.IsNullOrWhiteSpace(n.CustomName)) _settings.Names.Remove(n.NameKey);
        else _settings.Names[n.NameKey] = n.CustomName.Trim();
        // 同型号的设备共用一个名字
        foreach (var other in _devices) if (other != n && other.NameKey == n.NameKey) other.CustomName = n.CustomName;
        _settings.Save();
    }

    // ---- 顺序 ----

    void OnReordered(IReadOnlyList<DeviceNode> nodes)
    {
        DeviceOrder.Remember(_settings.Order, nodes);
        _settings.Save();
        ApplyOrder();
    }

    async void OnResetOrder(object sender, RoutedEventArgs e)
    {
        PickPopup.IsOpen = false;
        _settings.Order.Clear();
        _settings.Save();
        await RefreshAsync(); // 重新扫描就是原来的顺序
    }

    void ApplyOrder()
    {
        foreach (var n in _byId.Values.Where(n => n.Children.Count > 1)) DeviceOrder.Arrange(n.Children, DeviceOrder.Sort(_settings.Order, n.Children));
        DeviceOrder.Arrange(_roots, DeviceOrder.Sort(_settings.Order, _roots));
        _devices = DeviceOrder.Sort(_settings.Order, _devices);
        PickList.ItemsSource = DeviceOrder.Sort(_settings.Order, _devices.OrderByDescending(d => d.Online).DistinctBy(d => d.PrefKey));
        BtnResetOrder.Visibility = _settings.Order.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateShown();
    }

    void UpdateShown()
    {
        foreach (var d in _devices) d.InTree = d.Shown || !_settings.HideInTree;
        // 没连上的蓝牙设备不占侧边栏；接收器插着就保留，显示「离线」
        _sidebar.SetDevices(_devices.Where(d => d.Shown && (d.BluetoothDevNode == 0 || d.Online)).DistinctBy(d => d.Key).ToList());
    }

    // ---- 电量 ----

    void SetBattery(DeviceNode n, bool online, int? percent, bool charging, bool approx)
    {
        n.Online = online;
        n.BatteryLevel = percent;
        n.BatteryLow = online && !charging && percent <= _settings.LowBattery;
        n.BatteryText = !online ? (percent is { } last ? Lang.T("上次 {0}%", last) : Lang.T("离线"))
            : percent is { } p ? (charging ? Lang.T("充电 {0}%", p) : approx ? Lang.T("约 {0}%", p) : $"{p}%") : charging ? Lang.T("充电中") : "";
        RemindLowBattery(n, charging);
    }

    readonly Dictionary<string, string> _lowBatteryNotice = new();
    /// <summary>自检用：上一次弹出的通知内容。</summary>
    string _lastLowNotice = "";

    /// <summary>每个设备只提醒一次，充过电以后再变低才会重新提醒。</summary>
    void RemindLowBattery(DeviceNode n, bool charging)
    {
        if (!n.Online || n.BatteryLevel is not { } percent) return;
        if (!n.BatteryLow)
        {
            // 高出 5% 才算充过电，免得电量在界线上来回跳时反复弹
            if ((charging || percent >= _settings.LowBattery + 5) && _settings.LowBatteryAlerted.Remove(n.NameKey)) _settings.Save();
            return;
        }
        if (!_settings.LowBatteryAlert || !_settings.LowBatteryAlerted.Add(n.NameKey)) return;
        _settings.Save();
        _lowBatteryNotice[n.NameKey] = Lang.T("{0}：{1}%", n.ShortName, percent);
        if (_lowBatteryNotice.Count > 1) return; // 几个设备同时变低时合成一条
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _lastLowNotice = string.Join("\n", _lowBatteryNotice.Values);
            _lowBatteryNotice.Clear();
            if (!AppSettings.ReadOnly) _tray.ShowBalloonTip(8000, Lang.T("设备电量低"), _lastLowNotice, System.Windows.Forms.ToolTipIcon.Warning);
        });
    }

    void ShowLowBattery()
    {
        LowBatteryText.Text = Lang.T("电量降到 {0}% 时高亮设备", _settings.LowBattery);
        BtnLowLess.IsEnabled = _settings.LowBattery > AppSettings.MinLowBattery;
        BtnLowMore.IsEnabled = _settings.LowBattery < AppSettings.MaxLowBattery;
        ChkLowAlert.IsChecked = _settings.LowBatteryAlert;
    }

    void OnLowLess(object sender, RoutedEventArgs e) => SetLowBattery(_settings.LowBattery - 5);
    void OnLowMore(object sender, RoutedEventArgs e) => SetLowBattery(_settings.LowBattery + 5);

    void SetLowBattery(int percent)
    {
        _settings.LowBattery = Math.Clamp(percent, AppSettings.MinLowBattery, AppSettings.MaxLowBattery);
        _settings.Save();
        ShowLowBattery();
        UpdateBluetooth();
        ApplyBatteries();
    }

    void OnLowAlert(object sender, RoutedEventArgs e)
    {
        _settings.LowBatteryAlert = ChkLowAlert.IsChecked == true;
        _settings.Save();
        UpdateBluetooth();
        ApplyBatteries();
    }

    /// <summary>手柄、鼠标的电量记在蓝牙设备本身上，耳机的记在「免提」服务上。</summary>
    static int? BluetoothBattery(DeviceNode d)
    {
        if (Cm.GetByte(d.BluetoothDevNode, Keys.BluetoothBattery) is { } own) return own;
        foreach (uint service in d.BluetoothServices)
            if (Cm.GetByte(service, Keys.BluetoothBattery) is { } level) return level;
        return null;
    }

    void UpdateBluetooth()
    {
        foreach (var d in _devices.Where(d => d.BluetoothDevNode != 0))
        {
            bool online = Cm.GetByte(d.BluetoothDevNode, Keys.BluetoothConnected) is not 0;
            SetBattery(d, online, BluetoothBattery(d), false, false);
        }
        UpdateShown();
    }

    void ApplyBatteries()
    {
        foreach (var d in _devices)
        {
            var mine = _batteries.Values.Where(r => r.OwnerKey.Equals(d.Key, StringComparison.OrdinalIgnoreCase)).OrderBy(r => r.Index).ToList();
            if (mine.Count == 0) continue;
            d.CanReadBattery = true;
            if (mine.Any(r => r.Name != null)) d.LinkedName = string.Join(" + ", mine.Select(r => r.Name));
            // 一个接收器配了多个设备时，显示在线设备里电量最低的
            var r = mine.Where(r => r.Online).OrderBy(r => r.Percent ?? 101).FirstOrDefault() ?? mine[0];
            if (r.Name != null || r.Percent != null) SetBattery(d, r.Online, r.Percent, r.Charging, r.Approximate);
            else d.Online = false; // 还没读到过电量：先不显示，等它有输入时再读
        }
    }

    async Task ReadBatteriesAsync()
    {
        if (_readingBatteries) return;
        _readingBatteries = true;
        _lastBatteryRead = DateTime.UtcNow;
        try
        {
            var readings = await Task.Run(async () =>
            {
                var logi = HidPp.ReadAllAsync();
                var others = VendorBattery.ReadAllAsync();
                return (await logi).Concat(await others).ToList();
            });
            var old = new Dictionary<string, BatteryReading>(_batteries, StringComparer.OrdinalIgnoreCase);
            if (readings.Any(r => r.Online && !(old.TryGetValue($"{r.OwnerKey}|{r.Index}", out var last) && last.Online))) _wakeWait = FirstWakeWait;
            _batteries.Clear();
            foreach (var r in readings)
            {
                var key = $"{r.OwnerKey}|{r.Index}";
                // 鼠标放着不动很快就休眠，此时读不到电量：保留上次的名字和读数
                _batteries[key] = !r.Online && old.TryGetValue(key, out var last) ? last with { Online = false, Charging = false } : r;
            }
            ApplyBatteries();
        }
        finally { _readingBatteries = false; }
    }

    protected override async void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var src = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!; // 后台启动时窗口还没显示过，不能用 FromVisual
        src.AddHook(WndProc);
        int dark = 1, caption = 0x0017110F; // 标题栏用和窗口一样的深色（BGR）
        DwmSetWindowAttribute(src.Handle, 20, ref dark, 4);
        DwmSetWindowAttribute(src.Handle, 35, ref caption, 4);
        _input.DevicesChanged += () => Dispatcher.BeginInvoke(ScheduleRefresh);
        if (!await _input.StartAsync())
            StatusText.Text = Lang.T("Raw Input 注册失败，活动闪烁不可用");
        _glowTimer.Start();
        _rateTimer.Start();
        _batteryTimer.Start();
        await RefreshAsync();
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE && wParam.ToInt32() == DBT_DEVNODES_CHANGED) ScheduleRefresh();
        return IntPtr.Zero;
    }

    /// <summary>把接收线程数到的次数记到设备和它上级的每一层。</summary>
    void TakeInput()
    {
        foreach (var input in _input.Take())
        {
            if (!_byHandle.TryGetValue(input.Device, out var node))
            {
                if (input.Device == IntPtr.Zero || _unknownHandles.Contains(input.Device)) continue; // 0 = 软件模拟的输入
                var inst = RawInput.GetInstanceId(input.Device);
                if (inst != null && _byId.TryGetValue(inst, out node)) _byHandle[input.Device] = node;
                else { _unknownHandles.Add(input.Device); ScheduleRefresh(); continue; }
            }

            _inputThisSecond += input.Count;
            int bytes = RawInput.ReportLength(input.Device) * input.Count;
            var kind = RawInput.GetKind(input.Device);
            for (var n = node; n != null; n = n.Parent)
            {
                n.Hit(input, kind);
                n.WindowBytes += bytes;
                _active.Add(n);
                // 没读到电量的设备突然有输入，说明刚开机或刚醒，马上重读；还读不到就越等越久
                if (n.CanReadBattery && !n.Online && DateTime.UtcNow - _lastBatteryRead > _wakeWait)
                {
                    _wakeWait = _wakeWait * 2 < TimeSpan.FromMinutes(2) ? _wakeWait * 2 : TimeSpan.FromMinutes(2);
                    _ = ReadBatteriesAsync();
                }
            }
        }
    }

    async void OnPollTest(object sender, RoutedEventArgs e)
    {
        if (DetailPanel.DataContext is not DeviceNode node) return;
        bool Below(DeviceNode? n) { while (n != null && n != node) n = n.Parent; return n != null; }
        var handles = _byHandle.Where(p => Below(p.Value)).Select(p => p.Key).ToHashSet();
        BtnPoll.IsEnabled = false;
        node.SetPollResult(null);
        node.PollHint = Lang.T("开始了，快速不停地动起来…");
        try
        {
            var result = await PollTest.RunAsync(_input, handles, hz => node.PollHint = Lang.T("继续… {0} Hz", hz.ToString("0")));
            node = _byId.GetValueOrDefault(node.Key) ?? node; // 测试期间可能重新扫描过
            if (result == null) node.PollHint = Lang.T("没有收到这个设备的输入，请再试一次。");
            else node.SetPollResult(result);
        }
        catch (OperationCanceledException) { node.PollHint = Lang.T("测试中断了。测的时候要让这个窗口留在最前面，否则 Windows 会限制次数。"); }
        finally { BtnPoll.IsEnabled = true; }
    }

    void UpdateGlow()
    {
        if (_active.Count == 0) return;
        long now = Stopwatch.GetTimestamp();
        List<DeviceNode>? done = null;
        foreach (var n in _active)
        {
            double ms = (now - n.LastHitTicks) * 1000.0 / Stopwatch.Frequency;
            double g = Math.Max(0, 1 - ms / GlowMs);
            n.Glow = g * g;
            if (g <= 0) (done ??= new()).Add(n);
        }
        if (done != null) foreach (var n in done) _active.Remove(n);
    }

    /// <summary>磁盘和声卡的流量在后台读，读到后和输入设备一样累加到上级集线器。</summary>
    async Task SampleTrafficAsync()
    {
        if (_sampling) return;
        _sampling = true;
        try
        {
            long now = Stopwatch.GetTimestamp();
            double seconds = (now - _lastSample) / (double)Stopwatch.Frequency;
            _lastSample = now;
            var sample = await Task.Run(() => _traffic.Sample(seconds));
            foreach (var key in _traffic.Sources) if (_byId.TryGetValue(key, out var n)) MarkMeasurable(n);
            foreach (var d in _devices) { d.ReadRate = d.WriteRate = 0; }
            foreach (var (key, io) in _traffic.DiskActivity)
                if (OwnerDevice(key) is { } d) { d.ReadRate += io.Read / seconds; d.WriteRate += io.Written / seconds; }
            ApplyVolumes();
            foreach (var (key, bytes) in sample)
                for (var n = _byId.GetValueOrDefault(key); n != null; n = n.Parent)
                {
                    n.WindowBytes += bytes;
                    n.LastHitTicks = Stopwatch.GetTimestamp();
                    _active.Add(n);
                }
        }
        finally { _sampling = false; }
    }

    /// <summary>一个读卡器可能有几个盘，合在一起显示。</summary>
    void ApplyVolumes()
    {
        foreach (var group in _traffic.Volumes.GroupBy(v => OwnerDevice(v.Key)))
            group.Key?.SetVolumes(group.SelectMany(v => v.Value).OrderBy(v => v.Name, StringComparer.Ordinal).ToList());
    }

    DeviceNode? OwnerDevice(string key)
    {
        var n = _byId.GetValueOrDefault(key);
        while (n is { IsDevice: false }) n = n.Parent;
        return n;
    }

    static void MarkMeasurable(DeviceNode? n)
    {
        for (; n is { Measurable: false }; n = n.Parent) n.Measurable = true;
    }

    void UpdateRates()
    {
        long now = Stopwatch.GetTimestamp();
        double seconds = Math.Max(0.1, (now - _lastRates) / (double)Stopwatch.Frequency);
        _lastRates = now;
        bool foreground = InputMonitor.InForeground();
        foreach (var n in _byId.Values)
        {
            int c = n.WindowCount;
            n.UpdateRate(_settings.View.ShowPoll, foreground);
            if (c > 0) n.NotifyTotal();
            n.SetTraffic(n.WindowBytes / seconds);
            n.WindowBytes = 0;
        }
        foreach (var n in _byId.Values) if (n.IsHub) n.UpdateSplit();
        InputRateText.Text = _inputThisSecond > 0 ? Lang.T("输入 {0} 次/秒", _inputThisSecond) : "";
        _inputThisSecond = 0;
    }

    void ScheduleRefresh()
    {
        _refreshDebounce.Stop();
        _refreshDebounce.Start();
    }

    async Task RefreshAsync()
    {
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                bool showEmpty = ChkEmpty.IsChecked == true;
                StatusText.Text = Lang.T("正在扫描…");
                var res = await Task.Run(() => UsbEnumerator.Enumerate(showEmpty));
                Apply(res);
            } while (_refreshAgain);
        }
        finally { _refreshing = false; }
    }

    void Apply(EnumResult res)
    {
        string? selectedKey = (Tree.SelectedItem as DeviceNode)?.Key;

        foreach (var n in res.ById.Values)
            if (_byId.TryGetValue(n.Key, out var old))
            {
                n.IsExpanded = old.IsExpanded;
                n.KeepPollResult(old);
            }

        _active.Clear();
        _unknownHandles.Clear();
        _byId = res.ById;
        _byHandle = res.ByRawHandle;
        RawInput.ForgetDevices();
        foreach (var n in _byHandle.Values) MarkMeasurable(n);
        foreach (var key in _traffic.Sources) MarkMeasurable(_byId.GetValueOrDefault(key));
        _traffic.Reset(_byId.Keys.Where(k => !k.StartsWith("BTH", StringComparison.OrdinalIgnoreCase))); // 蓝牙音频会压缩，按声卡格式算会偏大很多
        foreach (var n in _byId.Values) n.SetTraffic(0);
        foreach (var n in _byId.Values) if (n.IsHub) n.UpdateSplit();

        _devices = res.Devices;
        foreach (var n in _byId.Values.Concat(_devices).Distinct().Where(n => n.CanRename))
        {
            n.CustomName = _settings.Names.GetValueOrDefault(n.NameKey) ?? "";
            n.CustomNameChanged = OnCustomNameChanged;
        }
        foreach (var d in _devices)
        {
            d.Shown = _settings.Shown.TryGetValue(d.PrefKey, out bool shown) ? shown : d.DefaultShown;
            d.ShownChanged = OnShownChanged;
        }
        ApplyVolumes(); // 先用上次读到的容量，免得重新扫描时闪一下
        ApplyBatteries();
        UpdateBluetooth();
        _ = ReadBatteriesAsync();

        _roots.Clear();
        foreach (var r in DeviceOrder.Sort(_settings.Order, res.Roots)) _roots.Add(r);
        ApplyOrder();

        if (selectedKey != null && _byId.TryGetValue(selectedKey, out var sel)) sel.IsSelected = true;
        else ShowDetail(null);

        int ctrl = res.Roots.Count(r => r.Key != "__other__");
        StatusText.Text = Lang.T("{0} 个 USB 设备 · {1} 个控制器 · 更新于 {2}", res.UsbDeviceCount, ctrl, DateTime.Now.ToString("HH:mm:ss"));

        StartSelfTest(res);
    }

    void OnSelected(object sender, RoutedPropertyChangedEventArgs<object> e) => ShowDetail(e.NewValue as DeviceNode);

    void ShowDetail(DeviceNode? n)
    {
        DetailPanel.DataContext = n;
        DetailPanel.Visibility = n == null ? Visibility.Collapsed : Visibility.Visible;
        EmptyHint.Visibility = n == null ? Visibility.Visible : Visibility.Collapsed;
    }

    async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();

    async void OnShowEmptyChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) await RefreshAsync();
    }

    /// <summary>有没展开的就全部展开；已经全部展开就收起，只留控制器和集线器展开，和刚打开时一样。</summary>
    void OnToggleExpand(object sender, RoutedEventArgs e)
    {
        bool expand = _byId.Values.Any(n => n.Children.Count > 0 && !n.IsExpanded);
        foreach (var n in _byId.Values) n.IsExpanded = expand || n.IsHub || n.Parent == null;
    }
}
