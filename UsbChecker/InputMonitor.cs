using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UsbChecker;

/// <summary>一个输入设备从上次读取到现在的上报情况。Gaps 和 GapTicks 是连续上报之间的间隔数和总时长。</summary>
internal readonly record struct InputReading(IntPtr Device, int Count, long LastTicks, int Gaps, long GapTicks);

/// <summary>
/// 在单独的线程上接收所有输入设备的上报，只计数。8000 Hz 的鼠标每 0.125 毫秒报一次，
/// 在界面线程上逐个处理既占 CPU 又会漏，所以界面隔一会儿来取一次总数。
/// </summary>
internal sealed class InputMonitor
{
    /// <summary>间隔超过 20 毫秒算停下来了，不计入回报率。</summary>
    static readonly long Pause = Stopwatch.Frequency / 50;

    sealed class Counter { public long Total, Last, GapTicks; public int New, Gaps; }

    readonly Dictionary<IntPtr, Counter> _counters = new();

    /// <summary>输入设备插上或拔掉。在接收线程上触发。</summary>
    public event Action? DevicesChanged;

    /// <returns>Windows 是否接受了注册。</returns>
    public Task<bool> StartAsync()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() => Run(started)) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "Input" }.Start();
        return started.Task;
    }

    void Run(TaskCompletionSource<bool> started)
    {
        var hwnd = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        started.SetResult(RawInput.Register(hwnd));
        while (GetMessageW(out var m, IntPtr.Zero, 0, 0) > 0)
        {
            if (m.message == RawInput.WM_INPUT) Add(RawInput.GetSourceDevice(m.lParam), Stopwatch.GetTimestamp());
            else if (m.message == RawInput.WM_INPUT_DEVICE_CHANGE) DevicesChanged?.Invoke();
            DispatchMessageW(ref m);
        }
    }

    void Add(IntPtr device, long now)
    {
        lock (_counters)
        {
            if (!_counters.TryGetValue(device, out var c)) _counters[device] = c = new();
            if (now - c.Last < Pause) { c.Gaps++; c.GapTicks += now - c.Last; }
            c.Last = now;
            c.Total++;
            c.New++;
        }
    }

    /// <summary>取走上次以来有输入的设备。</summary>
    public List<InputReading> Take()
    {
        var result = new List<InputReading>();
        lock (_counters)
            foreach (var (device, c) in _counters)
            {
                if (c.New == 0) continue;
                result.Add(new(device, c.New, c.Last, c.Gaps, c.GapTicks));
                c.New = c.Gaps = 0;
                c.GapTicks = 0;
            }
        return result;
    }

    /// <summary>这些设备一共上报过多少次，以及读取的时刻。不影响 Take。</summary>
    public (long Count, long Ticks) Total(IReadOnlySet<IntPtr> devices)
    {
        lock (_counters) return (_counters.Where(c => devices.Contains(c.Key)).Sum(c => c.Value.Total), Stopwatch.GetTimestamp());
    }

    /// <summary>本程序在不在最前面。不在时 Windows 11 对每个鼠标最多每秒只给约 125 次。</summary>
    public static bool InForeground()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out int process);
        return process == Environment.ProcessId;
    }

    static readonly IntPtr HWND_MESSAGE = new(-3);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowExW(uint exStyle, string className, string? name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] static extern int GetMessageW(out MSG m, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr hwnd, out int process);
}
