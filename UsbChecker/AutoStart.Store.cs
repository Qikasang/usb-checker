using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;

namespace UsbChecker;

/// <summary>微软商店版的开机自动启动。商店应用写不进注册表的 Run，要用清单里登记的启动任务。</summary>
internal static class AutoStart
{
    const string TaskId = "UsbCheckerStartup"; // 和 store/AppxManifest.xml 一致

    /// <summary>用户在任务管理器里关掉后，程序不能自己重新打开，这时设成 true 也不会生效。</summary>
    public static bool Enabled
    {
        // 放到后台线程上等，避免卡住界面线程的消息
        get => Task.Run(async () => (await StartupTask.GetAsync(TaskId)).State).GetAwaiter().GetResult() is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        set => Task.Run(async () =>
        {
            var task = await StartupTask.GetAsync(TaskId);
            if (value) await task.RequestEnableAsync();
            else task.Disable();
        }).GetAwaiter().GetResult();
    }

    public static bool IsBackground(string[] args) => AppInstance.GetActivatedEventArgs()?.Kind == ActivationKind.StartupTask;

    public static void Follow() { } // 由系统管理路径
}
