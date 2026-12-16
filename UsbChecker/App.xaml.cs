using System.Windows;

namespace UsbChecker;

public partial class App : Application
{
    static EventWaitHandle? _wake;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--dump")) AppSettings.ReadOnly = true;
        else
        {
            if (Updater.Enabled) Updater.FinishInstall(e.Args);
            // 缩成侧边栏后任务栏里没有图标，再次双击 exe 时应当唤出已经在跑的那个
            _wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\UsbChecker.ShowMain", out bool first);
            if (!first) { _wake.Set(); Environment.Exit(0); }
            ThreadPool.RegisterWaitForSingleObject(_wake, (_, _) => Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ShowMain()), null, -1, false);
        }
        ShutdownMode = ShutdownMode.OnMainWindowClose;

        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.ToString(), Lang.T("USB Checker 出错了"), MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        base.OnStartup(e);

        if (!AppSettings.ReadOnly) AutoStart.Follow();
        var main = new MainWindow();
        MainWindow = main;
        if (AutoStart.IsBackground(e.Args)) main.StartInBackground();
        else main.Show();
    }
}
