using System.Diagnostics;
using System.IO;
using System.Windows;

namespace UsbChecker;

/// <summary>检查和安装新版本。</summary>
public partial class MainWindow
{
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
}
