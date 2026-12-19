using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace UsbChecker;

/// <summary>自检：UsbChecker.exe --dump 目录。逐项检查功能，写出设备树、窗口截图和结果后退出。平时不会运行。</summary>
public partial class MainWindow
{
    /// <summary>第一次扫描完成后调用，命令行没有 --dump 时什么都不做。</summary>
    void StartSelfTest(EnumResult res)
    {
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

    /// <summary>按固定频率模拟鼠标上报（位移为 0，指针不会动），检查回报率测试会不会漏数。</summary>
    static int SimulateMouse(int hz, CancellationToken stop)
    {
        var input = new byte[40]; // INPUT：类型 0 = 鼠标，第 20 字节是标志，1 = 移动
        input[20] = 1;
        double step = System.Diagnostics.Stopwatch.Frequency / (double)hz, next = System.Diagnostics.Stopwatch.GetTimestamp();
        int sent = 0;
        for (; !stop.IsCancellationRequested; next += step, sent++)
        {
            while (System.Diagnostics.Stopwatch.GetTimestamp() < next) Thread.SpinWait(20);
            SendInput(1, input, input.Length);
        }
        return sent;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint SendInput(uint count, byte[] inputs, int size);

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
        foreach (var (h, n) in _byHandle) sb.AppendLine($"每次上报 {RawInput.ReportLength(h),3} B  {RawInput.GetKind(h),-7}  {n.Name}  {n.Key}");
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
#if !STORE
        AutoStart.Name = "UsbChecker.SelfTest";
#endif
        AutoStart.Enabled = true;
        bool on = AutoStart.Enabled;
        AutoStart.Enabled = false;
        Check("开机自动启动能打开也能关掉", on && !AutoStart.Enabled);
        string hubCheck = await Task.Run(BatteryHubJs.SelfCheck);
        Check($"Battery Hub 的驱动能读模拟的 MM712：{hubCheck}", hubCheck == "tabled 77% charging");
        string readError = await Task.Run(async () =>
        {
            try { await VendorBattery.ReadAllAsync(); await HidPp.ReadAllAsync(); return ""; }
            catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
        });
        Check($"读一遍全部电量不出错{(readError == "" ? "" : "：" + readError)}", readError == "");
        if (!_devices.Any(d => d.CanTestPoll))
        {
            t.AppendLine("跳过其余检查：没有接 USB 鼠标"); // GitHub 的编译机上就是这样
            File.WriteAllText(Path.Combine(dir, "selftest.txt"), t.ToString());
            Quit();
        }
        foreach (var d in _devices.Where(d => d.IsStorage)) t.AppendLine($"存储：{d.ShortName}：{string.Join("；", d.Volumes.Select(v => $"{v.Name} {v.Text}"))}　{d.LiveText}");
        foreach (int hz in new[] { 1000, 8000 })
        {
            using var stop = new CancellationTokenSource();
            var sender = Task.Run(() => SimulateMouse(hz, stop.Token));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            PollResult? r = null;
            bool interrupted = false;
            Activate();
            try { r = await PollTest.RunAsync(_input, new HashSet<IntPtr> { IntPtr.Zero }, _ => { }); }
            catch (OperationCanceledException) { interrupted = true; }
            stop.Cancel();
            double real = await sender / watch.Elapsed.TotalSeconds;
            if (interrupted) t.AppendLine($"跳过：测 {hz} Hz 时窗口不在最前面");
            else Check($"回报率测试不漏数：模拟 {hz} Hz，实际发出 {real:0}，测得 {r}", r != null && Math.Abs(r.Average / real - 1) < 0.02);
        }
        // 等自动刷新（如果有）做完，结果应该还在
        bool rescanning = _refreshDebounce.IsEnabled;
        string tested = _devices.First(d => d.CanTestPoll).Key;
        _byId[tested].SetPollResult(new PollResult(1000, 1000, 1));
        await Task.Delay(1500);
        Check("测完回报率不会触发重新扫描", !rescanning);
        Check("测完 1.5 秒后结果还在", _byId[tested].HasPollResult);
        await RefreshAsync();
        Check("重新扫描后回报率结果还在", _byId[tested].HasPollResult);
        _byId[tested].SetPollResult(null);

        // 把模拟的输入当成鼠标，看实时回报率
        foreach (bool poll in new[] { true, false })
        {
            _settings.View.ShowPoll = poll;
            _byHandle[IntPtr.Zero] = _byId[tested];
            Activate();
            using (var stop = new CancellationTokenSource(3500))
            {
                var sender = Task.Run(() => SimulateMouse(1000, stop.Token));
                await Task.Delay(3000);
                string text = _byId[tested].RateText;
                bool front = InputMonitor.InForeground();
                await sender;
                double shown = double.TryParse(text.TrimStart('≥').Split(' ')[0], out double v) ? v : 0;
                if (!front) t.AppendLine($"跳过：看实时回报率时窗口不在最前面，显示 {text}");
                else Check($"实时回报率{(poll ? "打开" : "关闭")}：模拟 1000 Hz，显示 {text}", text.EndsWith("Hz") == poll && Math.Abs(shown - 1000) < (poll ? 20 : 120));
            }
            _byHandle.Remove(IntPtr.Zero);
        }
        _settings.View.ShowPoll = true;

        OnToggleExpand(this, new RoutedEventArgs());
        await Task.Delay(300);
        Shot((FrameworkElement)Content, "window-expanded.png");
        Check("点一下全部展开", _byId.Values.All(n => n.Children.Count == 0 || n.IsExpanded));
        OnToggleExpand(this, new RoutedEventArgs());
        await Task.Delay(300);
        Shot((FrameworkElement)Content, "window-collapsed.png");
        Check("再点一下收起，集线器仍然展开", _byId.Values.All(n => n.IsExpanded == (n.IsHub || n.Parent == null)));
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
        t.AppendLine("能测流量的设备：" + string.Join("，", _devices.Where(d => d.Measurable).Select(d => d.ShortName)) + "；磁盘/声卡/网卡来源：" + string.Join("，", _traffic.Sources));
        _devices.First(d => d.Shown && d.HasSpeed && !d.IsStorage).IsSelected = true; // 硬盘的实例 ID 里有序列号，不放进截图
        await Task.Delay(300);
        Shot((FrameworkElement)Content, "window-detail.png");
        SetBattery(_devices.First(d => d.Shown && d.HasSpeed && !d.IsStorage), true, 12, false, false);
        await Task.Delay(200);
        Shot((FrameworkElement)Content, "window-low.png");
        SetUiSize(150);
        OnPick(this, new RoutedEventArgs());
        await Task.Delay(400);
        double popup = (PickPanel.PointToScreen(new Point(100, 0)).X - PickPanel.PointToScreen(new Point(0, 0)).X) / (PointToScreen(new Point(100, 0)).X - PointToScreen(new Point(0, 0)).X);
        double tall = PickPanel.ActualHeight * popup;
        Check($"界面 150% 时「自定义」也放大到 {popup:0.00} 倍，高 {tall:0}，放得下", Math.Abs(popup - 1.5) < 0.02 && tall <= SystemParameters.WorkArea.Height);
        Check("界面 150% 时主窗口顶栏和详情没有被挤出去", BtnPick.TranslatePoint(new Point(BtnPick.ActualWidth, 0), this).X <= ActualWidth && ActualWidth >= Math.Min(870 * 1.5, SystemParameters.WorkArea.Width) - 1);
        Shot((FrameworkElement)Content, "window-150.png");
        Shot(PickPanel, "picker-150.png");
        PickPopup.IsOpen = false;
        SetUiSize(100);
        await Task.Delay(200);
        ApplyBatteries();
        OnPick(this, new RoutedEventArgs());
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
        ApplyBatteries();
        _rateTimer.Start();

        // 低电量：高亮，每个设备只提醒一次，充过电才重新提醒
        async Task<string> Drain(int percent, bool charging = false)
        {
            _lastLowNotice = "";
            SetBattery(sample, true, percent, charging, false);
            await Task.Delay(200);
            return _lastLowNotice;
        }
        _settings.LowBatteryAlerted.Clear();
        Check("电量 21% 时不提醒", await Drain(21) == "" && !sample.BatteryLow);
        Check("电量降到 20% 时高亮并提醒", (await Drain(20)).Contains("20%") && sample.BatteryLow);
        Shot(side, "sidebar-low.png");
        Check("继续下降不再提醒", await Drain(19) == "" && await Drain(5) == "" && sample.BatteryLow);
        Check("在界线上来回跳不重复提醒", await Drain(21) == "" && await Drain(20) == "");
        Check("充过电再变低会重新提醒", await Drain(30, true) == "" && (await Drain(18)).Contains("18%"));
        _settings.LowBattery = 10;
        Check("改成 10% 后，18% 不算低", await Drain(18) == "" && !sample.BatteryLow && (await Drain(10)).Contains("10%"));
        _settings.LowBatteryAlerted.Clear();
        _settings.LowBatteryAlert = false;
        Check("关掉通知后只高亮", await Drain(8) == "" && sample.BatteryLow);
        _settings.LowBattery = 20;
        _settings.LowBatteryAlert = true;
        _lastLowNotice = "";
        var other = _devices.First(d => d.Shown && d.PrefKey != sample.PrefKey);
        SetBattery(sample, true, 12, false, false); SetBattery(other, true, 9, false, false);
        await Task.Delay(200);
        Check("两个设备同时变低时合成一条通知", _lastLowNotice.Contains("12%") && _lastLowNotice.Contains("9%"));
        foreach (var d in new[] { sample, other }) { SetBattery(d, true, null, false, false); }
        ApplyBatteries(); UpdateBluetooth();

        // 小窗右键隐藏
        int count = _sidebar.ShownCount;
        _sidebar.BuildMenu(sample).Items[0].PerformClick();
        await Task.Delay(100);
        Check("右键「不在小窗里显示」后设备消失", !sample.Shown && _sidebar.ShownCount == count - 1);
        sample.Shown = true;
        await Task.Delay(100);
        Check("重新打开后设备回来", _sidebar.ShownCount == count);
        bool gear = _sidebar.HitAtChoose();
        _sidebar.PressChoose();
        await Task.Delay(800);
        Check("点小窗的齿轮后，主窗口打开并弹出选择面板", gear && IsVisible && PickPopup.IsOpen);
        PickPopup.IsOpen = false;
        WindowState = WindowState.Minimized;
        await Task.Delay(500);
        Check("蓝牙图标：按设备自报的类型（真机：JBL 音箱、Xbox 手柄）", UsbEnumerator.BluetoothIcon(2360340, null, "x") == Icons.Audio && UsbEnumerator.BluetoothIcon(9480, null, "x") == Icons.Game);
        Check("蓝牙图标：键盘 0x540、鼠标 0x580、键盘带触摸板 0x5C0", UsbEnumerator.BluetoothIcon(0x540, null, "x") == Icons.Keyboard && UsbEnumerator.BluetoothIcon(0x580, null, "x") == Icons.Mouse && UsbEnumerator.BluetoothIcon(0x5C0, null, "x") == Icons.Keyboard);
        Check("蓝牙图标：没有类型时看功能，再看名字", UsbEnumerator.BluetoothIcon(null, Icons.Mouse, "x") == Icons.Mouse && UsbEnumerator.BluetoothIcon(null, null, "EK887 BT keyboard") == Icons.Keyboard && UsbEnumerator.BluetoothIcon(null, null, "x") == Icons.Bluetooth);
        foreach (var d in _devices.Where(d => d.BluetoothDevNode != 0)) t.AppendLine($"蓝牙：{d.Name}：{d.Detail}，图标 U+{(int)d.Icon[0]:X4}，下面有 {d.Children.Count} 项");
        Check("蓝牙服务都在各自的设备下面", _byId.Values.Where(n => UsbEnumerator.BluetoothService.Match(n.Key).Success).All(n => n.Parent is { } p && (p.BluetoothDevNode != 0 || !_devices.Any(d => UsbEnumerator.BluetoothAddress.Match(d.Key).Groups[1].Value.Equals(UsbEnumerator.BluetoothService.Match(n.Key).Groups[1].Value, StringComparison.OrdinalIgnoreCase)))));
        Check("蓝牙服务能对上设备", UsbEnumerator.BluetoothService.Match(@"BTHENUM\{0000111E-0000-1000-8000-00805F9B34FB}_LOCALMFG&0002\7&2EF08B1F&0&AABBCCDDEEFF_C00000000").Groups[1].Value == "AABBCCDDEEFF"
            && UsbEnumerator.BluetoothAddress.Match(@"BTHENUM\DEV_AABBCCDDEEFF\7&2EF08B1F&0&BLUETOOTHDEVICE_AABBCCDDEEFF").Groups[1].Value == "AABBCCDDEEFF");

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

        SetUiSize(150);
        await Task.Delay(300);
        Check($"界面 150% 时小窗等比放大到 {_sidebar.ActualWidth:0}x{_sidebar.ActualHeight:0}，仍然贴边", Math.Abs(_sidebar.ActualWidth - w0 * 1.5) < 2 && _sidebar.ActualHeight > h0 * 1.4 && docked());
        Check("放大后按钮还能按到", _sidebar.HitAtHide() && _sidebar.HitAtGrip());
        _sidebar.ResizeFrom(new Size(_sidebar.ActualWidth, _sidebar.ActualHeight), outward * 30, 0);
        await Task.Delay(300);
        Check("放大后拖 30 就宽 30", Math.Abs(_sidebar.ActualWidth - w0 * 1.5 - 30) < 2);
        _sidebar.ResetSize();
        await Task.Delay(300);
        Shot(side, "sidebar-150.png");
        SetUiSize(999);
        Check("界面大小最大 200%", _settings.UiSize == 200 && !BtnSizeMore.IsEnabled);
        SetUiSize(100);
        await Task.Delay(300);
        Check("调回 100% 后和原来一样大", Math.Abs(_sidebar.ActualWidth - w0) < 1 && Math.Abs(_sidebar.ActualHeight - h0) < 1);

        _sidebar.SetLocked(true);
        await Task.Delay(300);
        Check("锁定后点击穿过设备列表", !_sidebar.HitAtItems());
        Check("锁定后鼠标移到锁按钮上可以按到", _sidebar.HitAtLock());
        await Task.Delay(300);
        Shot(side, "sidebar-locked.png");
        _sidebar.SetLocked(false);
        Check("解锁后恢复点击", _sidebar.HitAtItems());

        // 把侧边栏最后一个设备拖到最上面，再拖回第二个
        var rows = _sidebar.Items;
        List<DeviceNode> Rows() => rows.Items.Cast<DeviceNode>().ToList();
        var natural = Rows();
        if (natural.Count >= 3)
        {
            var moved = natural[^1];
            DragReorder.MoveTo(rows, moved, -5);
            Check("侧边栏：拖到最上面", Rows().SequenceEqual(natural.SkipLast(1).Prepend(moved)));
            var first = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromIndex(0);
            var second = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromIndex(1);
            double target = first.ActualHeight + second.ActualHeight - 3;
            DragReorder.MoveTo(rows, moved, target);
            var wanted = Rows();
            Check("侧边栏：拖到第二个", wanted[0] == natural[0] && wanted[1] == moved);
            DragReorder.MoveTo(rows, moved, target);
            Check("侧边栏：鼠标不动时顺序不会来回跳", Rows().SequenceEqual(wanted));
            var hubPlaces = _byId.Values.SelectMany(n => n.Children.Select((c, i) => (c, i))).Where(x => x.c.IsHub).ToList();
            OnReordered(Rows());
            Check("在侧边栏排序不会挪动主窗口里的集线器", hubPlaces.All(x => _byId.Values.Any(n => n.Children.ElementAtOrDefault(x.i) == x.c)));
            var keys = wanted.Select(d => d.Key).ToList();
            await RefreshAsync();
            Check("重新扫描后侧边栏顺序不变", Rows().Select(d => d.Key).SequenceEqual(keys));
            Shot(side, "sidebar-order.png");
            Check("选择设备的列表也按这个顺序", PickList.Items.Cast<DeviceNode>().Select(d => d.PrefKey).Where(k => wanted.Any(w => w.PrefKey == k)).SequenceEqual(wanted.Select(w => w.PrefKey).Distinct()));
            _settings.Order.Clear();
            await RefreshAsync();
            Check("恢复默认顺序", Rows().Select(d => d.Key).SequenceEqual(natural.Select(d => d.Key)));
        }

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
        Tree.UpdateLayout();
        var hubRow = (System.Windows.Controls.TreeViewItem)Tree.ItemContainerGenerator.ContainerFromIndex(0);
        var rootHub = (System.Windows.Controls.ItemsControl?)hubRow.ItemContainerGenerator.ContainerFromIndex(0);
        if (rootHub != null && rootHub.Items.Cast<DeviceNode>().Where(n => n.InTree).ToList() is { Count: >= 3 } shownRows)
        {
            var up = shownRows[^1];
            up.IsSelected = true;
            DragReorder.MoveTo(rootHub, up, -5);
            Check("主窗口：拖到同一个集线器的最上面", rootHub.Items.Cast<DeviceNode>().First(n => n.InTree) == up);
            Check("主窗口：拖动后仍然选中", Tree.SelectedItem == up && up.IsSelected);
            OnReordered(rootHub.Items.Cast<DeviceNode>().ToList());
            await RefreshAsync(); await Task.Delay(200);
            rootHub = (System.Windows.Controls.ItemsControl)((System.Windows.Controls.TreeViewItem)Tree.ItemContainerGenerator.ContainerFromIndex(0)).ItemContainerGenerator.ContainerFromIndex(0);
            Check("重新扫描后主窗口顺序不变", rootHub.Items.Cast<DeviceNode>().First(n => n.InTree).Key == up.Key);
            Shot((FrameworkElement)Content, "window-order.png");
            _settings.Order.Clear();
            await RefreshAsync(); await Task.Delay(200);
        }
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
            _byId[mouse].SetPollResult(new PollResult(987.2, 1000, 0.95)); // 假结果，只看排版和文字
            await Task.Delay(300);
            var seen = Texts((FrameworkElement)Content).Select(x => x.Text).ToList();
            Shot((FrameworkElement)Content, $"window-poll-{code}.png");
            Check($"{code}：显示回报率结果", seen.Contains("987 Hz") && seen.Contains("95%"));
            _byId[mouse].SetPollResult(null);
            await Task.Delay(100);
            if (code != "zh") Shot((FrameworkElement)Content, $"window-{code}.png");
            OnPick(this, new RoutedEventArgs());
            await Task.Delay(400);
            seen.AddRange(Texts(PickPanel).Select(x => x.Text));
            if (code != "zh") Shot(PickPanel, $"picker-{code}.png");
            PickPopup.IsOpen = false;
            ShowUpdate(new Release(new Version(9, 0, 0), "", "", 66_444_829, ""));
            UpdatePopup.IsOpen = true;
            await Task.Delay(300);
            Check($"{code}：有新版本时显示更新按钮", BtnUpdate.IsVisible && UpdateText.Text.Contains("9.0.0"));
            Shot((FrameworkElement)Content, $"window-update-{code}.png");
            Shot(UpdatePanel, $"update-{code}.png");
            UpdatePopup.IsOpen = false;
            ShowUpdate(null);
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

        string Reply(string tag, string url = "https://github.com/Qikasang/usb-checker/releases/download/v9.0.0/UsbChecker-Windows-9.0.0.zip", string digest = "sha256:d59520c0f2b879f258f77f1bc9284469df77f06a84183119de7e835bbf4b8949") =>
            $$"""{"tag_name":"{{tag}}","assets":[{"name":"UsbChecker-Windows.zip"},{"name":"UsbChecker-Windows-{{tag.TrimStart('v')}}.zip","size":66444829,"digest":"{{digest}}","browser_download_url":"{{url}}"}]}""";
        static bool Refused(string json) { try { Updater.Parse(json, new Version(0, 10, 0)); return false; } catch (InvalidDataException) { return true; } }
        var ten = new Version(0, 10, 0);
        Check("更新：0.10.1 和 0.11.0 比 0.10.0 新", Updater.Parse(Reply("v0.10.1"), ten) != null && Updater.Parse(Reply("v0.11.0"), ten)?.Size == 66444829);
        Check("更新：0.9.0 和 0.10.0 不算新版本", Updater.Parse(Reply("v0.9.0"), ten) == null && Updater.Parse(Reply("v0.10.0"), ten) == null);
        Check("更新：不接受别处的下载地址", Refused(Reply("v9.0.0", "https://example.com/UsbChecker-Windows.zip")));
        Check("更新：没有校验值就不下载", Refused(Reply("v9.0.0", digest: "")) && Refused("{}") && Refused("<html>"));

        var next = new Version(9, 8, 7);
        Check("更新：文件名里的版本号跟着变，自己起的名字不变", Updater.TargetFor($@"C:\x\UsbChecker-{Updater.Current}.exe", next) == @"C:\x\UsbChecker-9.8.7.exe" && Updater.TargetFor(@"C:\x\UsbChecker.exe", next) == @"C:\x\UsbChecker.exe");
        Check("蓝牙设备直接列在适配器下面，适配器默认展开", _devices.Where(d => d.BluetoothDevNode != 0 && d.Parent is { } p && p.Key != "__other__").All(d => Cm.IsUsbDevice(d.Parent!.Key)));

        // 真机应答，按十六进制原样保存
        static byte[] Frame(string hex, int length) { var b = new byte[length]; Convert.FromHexString(hex).CopyTo(b, 0); return b; }
        var a7 = Frame("11F9C8C7EEBFE1FAFCFFF6B5FFB4FF", 65);
        Check("迈从 A7X Ultra 电量：74%", VendorBattery.ParseMchoseA7(a7) == new VendorBattery.Level(74, false));
        a7[2] = a7[3] = 0xFF;
        Check("迈从 A7X Ultra 休眠时不显示电量", VendorBattery.ParseMchoseA7(a7) == null);
        Check("迈从 AX5 休眠时回 0%，不当成没电", VendorBattery.ParseMchoseA5(Frame("00A00002020083", 65)) == null);
        Check("Compx 键盘电量：100%", VendorBattery.ParseCompxKeyboard(Frame("134A0100026401000000000000000000000000C5", 20)) == new VendorBattery.Level(100, false));
        Check("Compx 键盘应答校验不对就不用", VendorBattery.ParseCompxKeyboard(Frame("134A0100026301000000000000000000000000C5", 20)) == null);
        // 下面这条来自公开资料，不是真机
        Check("Compx 鼠标电量：35%", VendorBattery.ParseCompxMouse(Frame("0804000000022300 0E94000000000000 82".Replace(" ", ""), 17)) == new VendorBattery.Level(35, false));

        // 下面这些没有真机，按公开资料里的格式拼出来
        static VendorBattery.Level Lv(int? percent, bool charging) => new(percent, charging);
        Check("雷蛇：查询电量的命令和 OpenRazer 一致", Convert.ToHexString(VendorBattery.RazerRequest(0x1F, 0x80))[..18] == "00001F000000020780" && VendorBattery.RazerRequest(0x1F, 0x80)[89] == 0x85);
        var razer = VendorBattery.RazerRequest(0x1F, 0x80);
        razer[1] = 2; razer[10] = 204; razer[89] ^= 204;
        Check("雷蛇：204/255 是 80%", VendorBattery.ParseRazer(razer, 0x80, false) is { } raw && Math.Round(raw / 2.55) == 80);
        Check("雷蛇：答的是别的命令、校验不对、正忙时都不用", VendorBattery.ParseRazer(razer, 0x84, false) == null && VendorBattery.ParseRazer(razer.Select((b, i) => i == 10 ? (byte)9 : b).ToArray(), 0x80, false) == null
            && VendorBattery.ParseRazer(razer.Select((b, i) => i == 1 ? (byte)1 : b).ToArray(), 0x80, false) == null);
        Check("雷蛇：认得 Viper V3 Pro SE 插线和接收器，不认识的型号不去问", VendorBattery.RazerTransaction(0xDE) == 0x1F && VendorBattery.RazerTransaction(0xDF) == 0x1F && VendorBattery.RazerTransaction(0x0001) == 0);
        Check("赛睿鼠标：50% 正在充电，关机时没有电量", VendorBattery.ParseSteelMouse(Frame("00928B", 64), 0x92) == Lv(50, true) && VendorBattery.ParseSteelMouse(Frame("00D200", 64), 0xD2) == null);
        Check("赛睿耳机：各型号", VendorBattery.ParseArctis1(Frame("06120340", 64)) == Lv(64, false) && VendorBattery.ParseArctis1(Frame("06120140", 64)) == null
            && VendorBattery.ParseArctis9(Frame("00AA01009A00", 64)) == Lv(100, false) && VendorBattery.ParseArctis7Plus(Frame("00B0000301", 64)) == Lv(75, true)
            && VendorBattery.ParseNova5(Frame("00B003005001", 64)) == Lv(80, true) && VendorBattery.ParseNova5(Frame("00B002005001", 64)) == null
            && VendorBattery.ParseNova7(Frame("00B0000203", 64), 25) == Lv(50, false) && VendorBattery.ParseNova7(Frame("00B0004203", 64), 1) == Lv(66, false) && VendorBattery.ParseNova7(Frame("00B0004200", 64), 1) == null
            && VendorBattery.ParseNovaPro(Frame("06B000000000040000000000000000" + "08", 64)) == Lv(50, false));
        Check("海盗船 Void：麦克风抬起时电量也对", VendorBattery.ParseCorsairVoid(Frame("6400CB0001", 64)) == Lv(75, false) && VendorBattery.ParseCorsairVoid(Frame("6400CB0000", 64)) == null);
        Check("Glorious：60%，休眠时不显示", VendorBattery.ParseGlorious(Frame("00A100020200" + "83003C", 65)) == Lv(60, false) && VendorBattery.ParseGlorious(Frame("00A400020200" + "83003C", 65)) == null);
        var pad = new byte[64]; pad[0] = 1; pad[53] = 0x17; pad[30] = 0x1B;
        Check("PS5 手柄 75% 正在充电，PS4 手柄充满", VendorBattery.ParseDualSense(pad) == Lv(75, true) && VendorBattery.ParseDualShock4(pad) == Lv(100, true));
        Check("华硕鼠标：Harpe Ace 80% 在充电，老款 Keris 3 格 = 75%，休眠时不显示", VendorBattery.ParseAsusMouse(Frame("0312070000500000000001", 64), 5, 1) == Lv(80, true)
            && VendorBattery.ParseAsusMouse(Frame("0012070000030000000000", 65), 5, 25) == Lv(75, false) && VendorBattery.ParseAsusMouse(Frame("0012070000000000000000", 65), 5, 1) == null
            && VendorBattery.ParseAsusMouse(Frame("00FFAA0000500000000000", 65), 5, 1) == null && VendorBattery.AsusMouse(0x1ACE) != null && VendorBattery.AsusMouse(0x1847) == null);
        Check("华硕真无线耳机：左 60 右 70 盒 90，显示较低的那只", VendorBattery.AsusBuds(60 | 70 << 8 | 90 << 16, 0) is { Percent: 60, Parts: [60, 70, 90] }
            && VendorBattery.AsusBuds(0 | 70 << 8 | 90 << 16, 1) is { Percent: 70, Charging: true } && MainWindow.PartsText(new[] { 0, 70, 90 }, false) == Lang.T("右 {0}%", 70) + "  " + Lang.T("盒 {0}%", 90));
        var g733 = VendorBattery.LogitechHeadset(0x0AB5)!.Value;
        Check("罗技 G733：3850 mV 约 60%，充电状态 3，关机时电压 0", VendorBattery.ParseLogitechHeadset(Frame("11FF080A0F0A03", 20), g733.A, g733.B, g733.Mv, g733.Pct) is { Percent: 60, Charging: true, Approximate: true }
            && VendorBattery.ParseLogitechHeadset(Frame("11FF080A000001", 20), g733.A, g733.B, g733.Mv, g733.Pct) == null
            && VendorBattery.ParseLogitechHeadset(Frame("11FF070A0F0A01", 20), g733.A, g733.B, g733.Mv, g733.Pct) == null);
        var x3 = new byte[] { 0x50, 0x23 };
        Check("罗技新接收器：报文格式和 HeadsetControl 一致", Convert.ToHexString(VendorBattery.CenturionFrame(x3, new byte[] { 0, 1, 0, 3 }, true))[..16] == "5023050000010003"
            && VendorBattery.CenturionFrame(new byte[] { 0x51 }, new byte[] { 0, 1 }, false)[1] == 65
            && VendorBattery.CenturionPayload(Frame("5023050002110005", 64), x3) is [0x02, 0x11, 0x00, 0x05] && VendorBattery.CenturionPayload(Frame("5123050002110005", 64), x3) == null);
        Check("罗技新接收器：电量 85% 在充电", VendorBattery.ParseCenturionBattery(new byte[] { 85, 0, 1 }) == Lv(85, true) && VendorBattery.ParseCenturionBattery(new byte[] { 0xFF }) == null);
        Check("华硕键盘：Falchion 看第 11 位，Azoth 看第 6 位", VendorBattery.ParseAsusKeyboard(Frame("0012010000000800000100" + "5A", 65), 11) == Lv(90, true)
            && VendorBattery.ParseAsusKeyboard(Frame("00120100000040", 65), 6) == Lv(64, false) && VendorBattery.ParseAsusKeyboard(Frame("00120200000040", 65), 6) == null);
        var v3 = new byte[64]; Convert.FromHexString("4D010010000900003738314000000000000001014B").CopyTo(v3, 0);
        Check("迈从新一代（A7 V3 Pro）：75% 在充电，没连上时不显示", VendorBattery.ParseMchoseV3(v3) == Lv(75, true)
            && VendorBattery.ParseMchoseV3(v3.Select((b, i) => i is 19 or 20 or 18 ? (byte)0 : b).ToArray()) == null
            && VendorBattery.ParseMchoseV3(v3.Select((b, i) => i == 10 ? (byte)0x99 : b).ToArray()) == null);
        Check("飞智：带不带报文号都认，3 格 = 60%，Apex 6 一格 10%", VendorBattery.ParseFlydigi(Frame("5AA501000000000000000003", 64), 20) == Lv(60, false)
            && VendorBattery.ParseFlydigi(Frame("035AA501000000000000000013", 64), 10) == Lv(30, true) && VendorBattery.ParseFlydigi(Frame("5AA501000000000000000020", 64), 20) == Lv(100, true)
            && VendorBattery.ParseFlydigi(Frame("5AA502000000000000000003", 64), 20) == null);
        Check("HyperX Cloud Flight：3900 mV 有电量，4200 mV 在充电", VendorBattery.ParseCloudFlight(Frame("21FF050F3C", 20)) is { Percent: > 0, Charging: false }
            && VendorBattery.ParseCloudFlight(Frame("21FF051068", 20)) is { Percent: null, Charging: true });

        // 硬盘传输：用假的读写速度检查，不动真的硬盘
        const long MB = 1 << 20, GB = 1 << 30;
        var ssd = new[] { new VolumeLine("E: 成片", 2000 * GB, 600 * GB) };
        DiskSample Dk(string key, long read, long write, params VolumeLine[] v) => new(key, key + " 型号", read * MB, write * MB, v.Length > 0 ? v : new[] { new VolumeLine(key, 1000 * GB, 500 * GB) });
        var moving = new DiskTransfer();
        for (int i = 0; i < 5; i++) moving.Update(new[] { Dk("C:", 2, 3), Dk("D: 素材 1", 120, 0), Dk("F: 素材 2", 80, 0), Dk("G:", 0, 0), Dk("E:", 1, 200, ssd) }, 1);
        Check($"硬盘传输：两块盘同时写进一块（{string.Join("，", moving.Sources.Select(x => x.Name + " " + x.RateText))}；{string.Join("，", moving.Destinations.Select(x => x.Name + " " + x.RateText + " " + x.TotalText))}）",
            moving.IsCopying && moving.Sources.Select(x => x.Name).SequenceEqual(new[] { "D: 素材 1", "F: 素材 2" }) && moving.Destinations.Single().Name == "E: 成片" && moving.Destinations[0].RateText == "写 200 MB/s");
        Check("硬盘传输：累计量和写满时间", moving.Sources[0].TotalText == "已读 600 MB" && moving.Destinations[0].TotalText == "已写 1000 MB · 剩 600 GB · 约 51 分钟写满");
        foreach (bool pinned in new[] { false, true })
        {
            _rateTimer.Stop();
            foreach (var p in new[] { _transfer }) for (int i = 0; i < 5; i++) p.Update(new[] { Dk("C:", 2, 3), Dk("D: 素材 1", 120, 0), Dk("F: 素材 2", 80, 0), Dk("E:", 1, 200, ssd) }, 1);
            _settings.TransferPinned = pinned;
            ShowTransfer();
            await Task.Delay(300);
            Check(pinned ? "硬盘传输：固定显示" : "硬盘传输：开始拷文件时自动出现", TransferPanel.IsVisible);
        }
        foreach (var code in new[] { "ja", "en", "zh" })
        {
            Lang.Current.Set(code);
            _transfer.Update(new[] { Dk("C:", 2, 3), Dk("D: 素材 1", 120, 0), Dk("F: 素材 2", 80, 0), Dk("E:", 1, 200, ssd) }, 1);
            await Task.Delay(200);
            Shot((FrameworkElement)Content, $"window-transfer-{code}.png");
            ShowSidebar();
            await Task.Delay(400);
            Shot((FrameworkElement)_sidebar.Content, $"sidebar-transfer-{code}.png");
            ShowMain();
            await Task.Delay(200);
        }
        OnTransferClose(this, new RoutedEventArgs());
        Check("硬盘传输：收起后这次不再弹出", !TransferPanel.IsVisible && !_settings.TransferPinned);
        for (int i = 0; i < 12; i++) moving.Update(new[] { Dk("C:", 0, 1), Dk("D: 素材 1", 0, 0), Dk("E:", 0, 0, ssd) }, 1);
        Check("硬盘传输：拷完几秒后恢复空闲", !moving.IsCopying && moving.Sources.Count == 0);
        for (int i = 0; i < 5; i++) moving.Update(new[] { Dk("C:", 1, 0), Dk("E:", 0, 100, ssd) }, 1);
        Check("硬盘传输：没有盘在读时写明是其他来源，不会自动弹出", moving.Sources.Single().Name == "其他来源" && !moving.IsCopying);
        Check("硬盘传输：新的一次重新累计", moving.Destinations[0].TotalText.StartsWith("已写 500 MB"));
        OnTransfer(this, new RoutedEventArgs());
        for (int i = 0; i < 12; i++) _transfer.Update(Array.Empty<DiskSample>(), 1);
        await Task.Delay(200);
        Shot((FrameworkElement)Content, "window-transfer-idle.png");
        Check("硬盘传输：空闲时点按钮能打开，再点收起", TransferPanel.IsVisible);
        OnTransfer(this, new RoutedEventArgs());
        Check("硬盘传输：按钮再点一下收起", !TransferPanel.IsVisible);
        _rateTimer.Start();
        await Task.Delay(2500);
        t.AppendLine("真实硬盘：" + string.Join("；", _traffic.AllDisks.Select(d => $"{d.Model}（{string.Join("，", d.Volumes.Select(v => v.Name))}）")));
        Check("能看到系统盘的读写", _traffic.AllDisks.Any(d => d.Volumes.Any(v => v.Name.StartsWith(Environment.SystemDirectory[..2]))));

        // 自定义图标
        var iconed = _devices.First(d => d.Shown && d.HasSpeed && !d.IsStorage);
        string normal = iconed.IconGlyph;
        iconed.IsSelected = true;
        await Task.Delay(300);
        OnIcon(this, new RoutedEventArgs());
        await Task.Delay(300);
        Shot(IconPanel, "icons.png");
        Check("图标：能打开选择面板，每个图标都有译名", IconPopup.IsOpen && IconList.Children.Count == Icons.Choices.Length);
        SetIcon(iconed, "heart");
        await RefreshAsync();
        iconed = _byId[iconed.Key];
        Check("图标：换了以后重新扫描还在，设备类型不变", iconed.IconGlyph == "\uEB52" && iconed.Icon == normal && !IconPopup.IsOpen);
        string picture = Path.Combine(dir, "icon-test.png");
        using (var ico = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream)
        using (var file = File.Create(picture)) ico.CopyTo(file);
        SetIcon(iconed, Icons.EncodePicture(picture)!);
        Check("图标：自己的图片缩到 96 以内", iconed.IconPicture is { Width: <= 96.5 } && iconed.IconGlyph == "");
        iconed.IsSelected = true;
        await Task.Delay(300);
        Shot((FrameworkElement)Content, "window-icon.png");
        Check("图标：打不开的文件不会用", Icons.EncodePicture(Path.Combine(dir, "tree.txt")) == null && Icons.DecodePicture("png:坏的") == null);
        SetIcon(iconed, "");
        Check("图标：恢复原来的", iconed.IconGlyph == normal && _settings.Icons.Count == 0);
        Check("新功能的文字都有译文" + string.Join(" | ", Lang.Missing.Keys), Lang.Missing.IsEmpty);
        foreach (var r in _batteries.Values) t.AppendLine(r.ToString());
        File.WriteAllText(Path.Combine(dir, "selftest.txt"), t.ToString());
        Close();
    }
}
