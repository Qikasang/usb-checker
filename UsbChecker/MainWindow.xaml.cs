using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace UsbChecker;

public static class IconText
{
    public static string Usb => Icons.Usb;
}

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
    readonly Traffic _traffic = new();
    bool _sampling;
    long _lastSample = Stopwatch.GetTimestamp(), _lastRates = Stopwatch.GetTimestamp();

    readonly AppSettings _settings = AppSettings.Load();
    readonly SidebarWindow _sidebar;
    readonly System.Windows.Forms.NotifyIcon _tray;
    readonly DispatcherTimer _batteryTimer;
    readonly Dictionary<string, LogiReading> _logi = new(StringComparer.OrdinalIgnoreCase);
    List<DeviceNode> _devices = new();
    bool _readingLogi;
    DateTime _lastLogiRead;

    public MainWindow()
    {
        InitializeComponent();
        Tree.ItemsSource = _roots;

        _glowTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        _glowTimer.Tick += (_, _) => UpdateGlow();
        _rateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _rateTimer.Tick += async (_, _) => { UpdateRates(); await SampleTrafficAsync(); };
        _refreshDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _refreshDebounce.Tick += async (_, _) => { _refreshDebounce.Stop(); await RefreshAsync(); };

        ChkHideInTree.IsChecked = _settings.HideInTree;
        _sidebar = new SidebarWindow(_settings);
        _sidebar.OpenMain += ShowMain;
        _sidebar.HideToTray += HideSidebar;
        _tray = CreateTray();
        ApplyLanguage();
        _batteryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _batteryTimer.Tick += async (_, _) =>
        {
            UpdateBluetooth();
            if (DateTime.UtcNow - _lastLogiRead > TimeSpan.FromMinutes(2)) await ReadLogiAsync();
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

    void OnPick(object sender, RoutedEventArgs e) => PickPopup.IsOpen = true;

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
        n.BatteryLow = online && !charging && percent <= 20;
        n.BatteryText = !online ? (percent is { } last ? Lang.T("上次 {0}%", last) : Lang.T("离线"))
            : percent is { } p ? (charging ? Lang.T("充电 {0}%", p) : approx ? Lang.T("约 {0}%", p) : $"{p}%") : charging ? Lang.T("充电中") : "";
    }

    void UpdateBluetooth()
    {
        foreach (var d in _devices.Where(d => d.BluetoothDevNode != 0))
        {
            bool online = Cm.GetByte(d.BluetoothDevNode, Keys.BluetoothConnected) is not 0;
            SetBattery(d, online, Cm.GetByte(d.BluetoothDevNode, Keys.BluetoothBattery), false, false);
        }
        UpdateShown();
    }

    void ApplyLogi()
    {
        foreach (var d in _devices)
        {
            var mine = _logi.Values.Where(r => r.OwnerKey.Equals(d.Key, StringComparison.OrdinalIgnoreCase)).OrderBy(r => r.Index).ToList();
            if (mine.Count == 0) continue;
            d.LinkedName = string.Join(" + ", mine.Select(r => r.Name));
            // 一个接收器配了多个设备时，显示在线设备里电量最低的
            var r = mine.Where(r => r.Online).OrderBy(r => r.Percent ?? 101).FirstOrDefault() ?? mine[0];
            SetBattery(d, r.Online, r.Percent, r.Charging, r.Approximate);
        }
    }

    async Task ReadLogiAsync()
    {
        if (_readingLogi) return;
        _readingLogi = true;
        _lastLogiRead = DateTime.UtcNow;
        try
        {
            var readings = await Task.Run(() => HidPp.ReadAllAsync());
            var old = new Dictionary<string, LogiReading>(_logi, StringComparer.OrdinalIgnoreCase);
            _logi.Clear();
            foreach (var r in readings)
            {
                var key = $"{r.OwnerKey}|{r.Index}";
                // 鼠标放着不动很快就休眠，此时读不到电量：保留上次的名字和读数
                _logi[key] = !r.Online && old.TryGetValue(key, out var last) ? last with { Online = false, Charging = false } : r;
            }
            ApplyLogi();
        }
        finally { _readingLogi = false; }
    }

    protected override async void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var src = (HwndSource)PresentationSource.FromVisual(this)!;
        src.AddHook(WndProc);
        int dark = 1, caption = 0x0017110F; // 标题栏用和窗口一样的深色（BGR）
        DwmSetWindowAttribute(src.Handle, 20, ref dark, 4);
        DwmSetWindowAttribute(src.Handle, 35, ref caption, 4);
        if (!RawInput.Register(src.Handle))
            StatusText.Text = Lang.T("Raw Input 注册失败，活动闪烁不可用");
        _glowTimer.Start();
        _rateTimer.Start();
        _batteryTimer.Start();
        await RefreshAsync();
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case RawInput.WM_INPUT:
                OnRawInput(lParam);
                break; // 不标记 handled，让系统做默认清理
            case RawInput.WM_INPUT_DEVICE_CHANGE:
                ScheduleRefresh();
                break;
            case WM_DEVICECHANGE when wParam.ToInt32() == DBT_DEVNODES_CHANGED:
                ScheduleRefresh();
                break;
        }
        return IntPtr.Zero;
    }

    void OnRawInput(IntPtr lParam)
    {
        var h = RawInput.GetSourceDevice(lParam);
        if (h == IntPtr.Zero) return;
        _inputThisSecond++;

        if (!_byHandle.TryGetValue(h, out var node))
        {
            if (_unknownHandles.Contains(h)) return;
            var inst = RawInput.GetInstanceId(h);
            if (inst != null && _byId.TryGetValue(inst, out node)) _byHandle[h] = node;
            else { _unknownHandles.Add(h); ScheduleRefresh(); return; }
        }

        long now = Stopwatch.GetTimestamp();
        int bytes = RawInput.ReportLength(h);
        for (var n = node; n != null; n = n.Parent)
        {
            n.Hit(now);
            n.WindowBytes += bytes;
            _active.Add(n);
            // 离线的罗技设备突然有输入，说明刚开机，马上重读电量
            if (n.LinkedName != null && !n.Online && DateTime.UtcNow - _lastLogiRead > TimeSpan.FromSeconds(3)) _ = ReadLogiAsync();
        }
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
        foreach (var n in _byId.Values)
        {
            int c = n.WindowCount;
            n.WindowCount = 0;
            n.RateText = c > 0 ? Lang.T("{0} 次/秒", c) : "";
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
        var oldExpanded = _byId.ToDictionary(k => k.Key, v => v.Value.IsExpanded, StringComparer.OrdinalIgnoreCase);
        string? selectedKey = (Tree.SelectedItem as DeviceNode)?.Key;

        foreach (var n in res.ById.Values)
            if (oldExpanded.TryGetValue(n.Key, out bool exp)) n.IsExpanded = exp;

        _active.Clear();
        _unknownHandles.Clear();
        _byId = res.ById;
        _byHandle = res.ByRawHandle;
        RawInput.ForgetLengths();
        foreach (var n in _byHandle.Values) MarkMeasurable(n);
        foreach (var key in _traffic.Sources) MarkMeasurable(_byId.GetValueOrDefault(key));
        _traffic.Reset(_byId.Keys);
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
        ApplyLogi();
        UpdateBluetooth();
        PickList.ItemsSource = _devices.OrderByDescending(d => d.Online).DistinctBy(d => d.PrefKey).ToList();
        _ = ReadLogiAsync();

        _roots.Clear();
        foreach (var r in res.Roots) _roots.Add(r);

        if (selectedKey != null && _byId.TryGetValue(selectedKey, out var sel)) sel.IsSelected = true;
        else ShowDetail(null);

        int ctrl = res.Roots.Count(r => r.Key != "__other__");
        StatusText.Text = Lang.T("{0} 个 USB 设备 · {1} 个控制器 · 更新于 {2}", res.UsbDeviceCount, ctrl, DateTime.Now.ToString("HH:mm:ss"));

        // 诊断用：UsbChecker.exe --dump <目录> 会写出设备树文本和窗口截图后退出
        var args = Environment.GetCommandLineArgs();
        int di = Array.IndexOf(args, "--dump");
        if (di >= 0 && di + 1 < args.Length && !_dumped)
        {
            _dumped = true;
            string dir = args[di + 1];
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Dump(dir, res));
        }
    }

    bool _dumped;

    static IEnumerable<System.Windows.Controls.TextBlock> Texts(DependencyObject root)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (c is System.Windows.Controls.TextBlock t) yield return t;
            foreach (var x in Texts(c)) yield return x;
        }
    }

    async void Dump(string dir, EnumResult res)
    {
        Directory.CreateDirectory(dir);
        var sb = new System.Text.StringBuilder();
        void W(DeviceNode n, int d)
        {
            sb.Append(new string(' ', d * 2)).Append(n.Name);
            if (n.Detail.Length > 0) sb.Append("  [").Append(n.Detail).Append(']');
            sb.AppendLine();
            foreach (var e in n.Endpoints) sb.Append(new string(' ', d * 2 + 4)).AppendLine(e);
            foreach (var c in n.Children) W(c, d + 1);
        }
        foreach (var r in res.Roots) W(r, 0);
        sb.AppendLine($"raw input handles mapped: {res.ByRawHandle.Count}");
        File.WriteAllText(Path.Combine(dir, "tree.txt"), sb.ToString());

        await Task.Delay(4000); // 期间动鼠标可以在截图里看到闪烁
        sb.Clear();
        foreach (var n in _byId.Values.Where(n => n.TotalHits > 0 || n.IsLive)) sb.AppendLine($"{n.TotalHits,8}  {n.Name}  {n.LiveText}");
        foreach (var (h, n) in _byHandle) sb.AppendLine($"每次上报 {RawInput.ReportLength(h),3} B  {n.Name}  {n.Key}");
        File.WriteAllText(Path.Combine(dir, "hits.txt"), sb.ToString());

        void Shot(FrameworkElement el, string file)
        {
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)el.ActualWidth * 2, (int)el.ActualHeight * 2, 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(el);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(dir, file));
            enc.Save(fs);
        }
        Shot((FrameworkElement)Content, "window.png");

        var t = new System.Text.StringBuilder();
        void Check(string what, bool ok) => t.AppendLine($"{(ok ? "PASS" : "FAIL")}  {what}");
        foreach (var d in _devices.Where(d => d.IsStorage)) t.AppendLine($"存储：{d.ShortName}：{string.Join("；", d.Volumes.Select(v => $"{v.Name} {v.Text}"))}　{d.LiveText}");
        if (_devices.FirstOrDefault(d => d.HasVolumes) is { } disk)
        {
            disk.IsSelected = true;
            await Task.Delay(300);
            Shot((FrameworkElement)Content, "window-disk.png");
        }
        // 分流比例：用假流量检查比例和排版，然后恢复
        var hub = _byId.Values.Where(n => n.HasSplit).OrderByDescending(n => n.SplitItems.Count(c => c.Measurable)).First();
        _rateTimer.Stop();
        var fed = hub.SplitItems.Where(c => c.Measurable).Take(2).ToList();
        foreach (var c in hub.SplitItems) { for (int i = 0; i < 12; i++) c.SetTraffic(0); }
        for (int i = 0; i < 12; i++) { fed[0].SetTraffic(192000); if (fed.Count > 1) fed[1].SetTraffic(64000); }
        hub.UpdateSplit();
        Check($"分流比例合计 100%：{string.Join("，", hub.SplitItems.Select(c => $"{c.ShortName} {c.ShareText}"))}；{hub.SplitSummary}",
            Math.Abs(hub.SplitItems.Sum(c => c.Share) - 1) < 0.001 && (fed.Count < 2 || Math.Abs(fed[0].Share - 0.75) < 0.01));
        hub.IsSelected = true;
        await Task.Delay(300);
        Shot((FrameworkElement)Content, "window-split.png");
        _rateTimer.Start();
        t.AppendLine("能测流量的设备：" + string.Join("，", _devices.Where(d => d.Measurable).Select(d => d.ShortName)) + "；磁盘/声卡来源：" + string.Join("，", _traffic.Sources));
        _devices.First(d => d.Shown && d.HasSpeed && !d.IsStorage).IsSelected = true; // 硬盘的实例 ID 里有序列号，不放进截图
        await Task.Delay(300);
        Shot((FrameworkElement)Content, "window-detail.png");
        PickPopup.IsOpen = true;
        await Task.Delay(400);
        Shot(PickPanel, "picker.png");
        PickPopup.IsOpen = false;

        WindowState = WindowState.Minimized;
        await Task.Delay(800);
        Check("最小化后主窗口隐藏、侧边栏出现", !IsVisible && _sidebar.IsVisible);
        var side = (FrameworkElement)_sidebar.Content;
        Shot(side, "sidebar.png");
        Check("未锁定时侧边栏能接到点击", _sidebar.HitAtItems());

        // 逐个开关，看侧边栏里对应的内容是否出现/消失
        int Visible(string text) => Texts(side).Count(x => x.IsVisible && x.Text.Contains(text));
        _rateTimer.Stop();
        var sample = _devices.First(d => d.Shown && d.HasSpeed);
        var keepRate = sample.RateText; sample.RateText = "8000 次/秒"; sample.SetTraffic(512000); // 只为检查最长数字放不放得下
        SetBattery(sample, true, 59, false, false);                    // 检查电池图形的排版
        var opt = _settings.View;
        opt.ShowSpeed = true; await Task.Delay(200);
        Check("打开后显示连接速度和实时速率", Visible("Mbps") > 0 && Visible("500 KB/s · 8000 次/秒") > 0);
        Shot(side, "sidebar-all.png");
        opt.ShowRate = false; opt.ShowSpeed = false; opt.ShowBattery = false; opt.ShowGlow = false; opt.ShowStorage = false; await Task.Delay(200);
        Check("关闭后速率、连接速度、电量都不显示", Visible("Mbps") + Visible("次/秒") + Visible("B/s") + Visible("离线") + Visible("%") + Visible("剩 ") == 0);
        Shot(side, "sidebar-none.png");
        opt.ShowRate = opt.ShowBattery = opt.ShowGlow = opt.ShowStorage = true;
        sample.RateText = keepRate;
        ApplyLogi();
        _rateTimer.Start();

        sample.CustomName = "改名测试";
        await Task.Delay(200);
        Check("改名后侧边栏马上显示新名字", Visible("改名测试") > 0);
        await RefreshAsync();
        await Task.Delay(200);
        Check("重新扫描后仍然是新名字", Visible("改名测试") > 0);
        ShowMain();
        _devices.First(d => d.CustomName.Length > 0).IsSelected = true;
        await Task.Delay(400);
        Shot((FrameworkElement)Content, "window-renamed.png");
        NameBox.Text = "";
        await Task.Delay(200);
        Check("清空输入框后恢复原名", _settings.Names.Count == 0 && _devices.All(d => d.ShortName != "改名测试"));
        WindowState = WindowState.Minimized;
        await Task.Delay(500);

        Check("隐藏按钮能按到", _sidebar.HitAtHide());
        _sidebar.PressHide();
        await Task.Delay(200);
        Check("点隐藏后主窗口和小窗都不在屏幕上", InBackground);
        RestoreFromTray();
        await Task.Delay(300);
        Check("点托盘图标恢复小窗", _sidebar.IsVisible && !IsVisible);

        Check("角上的拖拽点能按到", _sidebar.HitAtGrip());
        double w0 = _sidebar.ActualWidth, h0 = _sidebar.ActualHeight, right0 = _sidebar.Left + w0, left0 = _sidebar.Left;
        bool docked() => Math.Abs(_sidebar.Left - left0) < 1 || Math.Abs(_sidebar.Left + _sidebar.ActualWidth - right0) < 1;
        double outward = _sidebar.Left > SystemParameters.PrimaryScreenWidth / 2 ? -1 : 1;
        _sidebar.ResizeFrom(new Size(w0, h0), outward * 120, 60);
        await Task.Delay(300);
        Check($"拖大：{w0:0}x{h0:0} 变成 {_sidebar.ActualWidth:0}x{_sidebar.ActualHeight:0}，仍然贴边", Math.Abs(_sidebar.ActualWidth - w0 - 120) < 1 && Math.Abs(_sidebar.ActualHeight - h0 - 60) < 1 && docked());
        Shot(side, "sidebar-large.png");
        _sidebar.ResizeFrom(new Size(w0, h0), outward * -500, -120);
        await Task.Delay(300);
        Check($"拖小：有最小宽度，变成 {_sidebar.ActualWidth:0}x{_sidebar.ActualHeight:0}，仍然贴边", _sidebar.ActualWidth >= 189 && Math.Abs(_sidebar.ActualHeight - h0 + 120) < 1 && docked());
        Shot(side, "sidebar-small.png");
        _sidebar.ResetSize();
        await Task.Delay(300);
        Check($"双击恢复默认大小（{w0:0}x{h0:0}，恢复后 {_sidebar.ActualWidth:0}x{_sidebar.ActualHeight:0}）", Math.Abs(_sidebar.ActualWidth - w0) < 1 && Math.Abs(_sidebar.ActualHeight - h0) < 1);

        _sidebar.SetLocked(true);
        await Task.Delay(300);
        Check("锁定后点击穿过设备列表", !_sidebar.HitAtItems());
        Check("锁定后鼠标移到锁按钮上可以按到", _sidebar.HitAtLock());
        await Task.Delay(300);
        Shot(side, "sidebar-locked.png");
        _sidebar.SetLocked(false);
        Check("解锁后恢复点击", _sidebar.HitAtItems());

        var victim = _devices.First(d => d.Shown && d.BluetoothDevNode == 0);
        int before = _sidebar.Items.Items.Count;
        victim.Shown = false;
        Check($"取消勾选后从侧边栏消失（{victim.ShortName}）", _sidebar.Items.Items.Count < before && !_sidebar.Items.Items.Contains(victim));
        Check("默认主窗口仍保留未勾选设备", victim.InTree);
        _settings.HideInTree = true; UpdateShown();
        Check("勾选后主窗口也隐藏", !victim.InTree);
        await RefreshAsync();
        Check("重新扫描后仍然记得选择", _devices.Where(d => d.PrefKey == victim.PrefKey).All(d => !d.Shown && !d.InTree));

        ShowMain();
        await Task.Delay(300);
        Check("能从侧边栏回到主窗口", IsVisible && !_sidebar.IsVisible && WindowState == WindowState.Normal);

        _settings.HideInTree = false;
        _settings.Shown.Clear();
        // 语言：每种都切一遍，检查译文齐全、英文界面没有残留中文、记住的设置不受影响
        var prefs = _devices.Select(d => d.PrefKey).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var mouse = _devices.First(d => d.Shown && d.HasSpeed && !d.IsStorage).Key;
        foreach (var code in new[] { "en", "ja", "zh" })
        {
            await SetLanguageAsync(code);
            await Task.Delay(1500);
            _byId[mouse].IsSelected = true;
            await Task.Delay(300);
            var seen = Texts((FrameworkElement)Content).Select(x => x.Text).ToList();
            if (code != "zh") Shot((FrameworkElement)Content, $"window-{code}.png");
            PickPopup.IsOpen = true;
            await Task.Delay(400);
            seen.AddRange(Texts(PickPanel).Select(x => x.Text));
            if (code != "zh") Shot(PickPanel, $"picker-{code}.png");
            PickPopup.IsOpen = false;
            FillLanguages();
            LangPopup.IsOpen = true;
            await Task.Delay(400);
            Shot(LangPanel, $"language-{code}.png");
            LangPopup.IsOpen = false;
            double width = Width;
            Width = MinWidth;
            await Task.Delay(300);
            if (code != "zh") Shot((FrameworkElement)Content, $"window-narrow-{code}.png");
            Width = width;
            ShowSidebar();
            await Task.Delay(500);
            seen.AddRange(Texts(_sidebar).Select(x => x.Text));
            if (code != "zh") Shot((FrameworkElement)_sidebar.Content, $"sidebar-{code}.png");
            ShowMain();
            foreach (var n in _byId.Values) seen.AddRange(n.Props.Select(p => p.Key + " " + p.Value).Concat(n.Endpoints).Append(n.Title).Append(n.Detail));
            if (code == "en")
            {
                var left = seen.Where(x => System.Text.RegularExpressions.Regex.IsMatch(x, "[\u3000-\u9fff\uff00-\uffef]")).Distinct().ToList();
                Check("英文界面没有残留中文" + (left.Count > 0 ? "：" + string.Join(" | ", left) : ""), left.Count == 0);
            }
            Check($"{code}：设备的身份标识不随语言变", prefs.SequenceEqual(_devices.Select(d => d.PrefKey).OrderBy(k => k, StringComparer.Ordinal)));
        }
        Check("所有文字都有译文" + string.Join(" | ", Lang.Missing.Keys), Lang.Missing.IsEmpty);
        foreach (var r in _logi.Values) t.AppendLine(r.ToString());
        File.WriteAllText(Path.Combine(dir, "selftest.txt"), t.ToString());
        Close();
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

    void OnExpandAll(object sender, RoutedEventArgs e)
    {
        foreach (var n in _byId.Values) n.IsExpanded = true;
    }
}
