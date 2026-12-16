using Microsoft.Win32;

namespace UsbChecker;

/// <summary>开机自动启动。写在当前用户的 Run 里，不需要管理员权限，任务管理器的「启动应用」里也能看到和关掉。</summary>
internal static class AutoStart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"; // 任务管理器里的开关
    /// <summary>带这个参数启动时只显示侧边栏。</summary>
    public const string Argument = "--background";

    /// <summary>自检时换成别的名字，不碰用户的设置。</summary>
    internal static string Name = "UsbChecker";

    static string Command => $"\"{Environment.ProcessPath}\" {Argument}";

    public static bool Enabled
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            bool turnedOff = approved?.GetValue(Name) is byte[] { Length: > 0 } state && (state[0] & 1) != 0;
            return run?.GetValue(Name) != null && !turnedOff;
        }
        set
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) run.SetValue(Name, Command);
            else run.DeleteValue(Name, false);
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, true);
            approved?.DeleteValue(Name, false);
        }
    }

    public static bool IsBackground(string[] args) => args.Contains(Argument);

    /// <summary>换了新版本或挪了位置后，让开机启动跟着指向现在这个 exe。</summary>
    public static void Follow()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (run?.GetValue(Name) is string old && old != Command) run.SetValue(Name, Command);
    }
}
