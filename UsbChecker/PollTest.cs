using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UsbChecker;

/// <summary>一次回报率测试的结果。Steady 是保持在最高值九成以上的时间占比，0 到 1。</summary>
internal sealed record PollResult(double Average, double Peak, double Steady);

/// <summary>
/// 数 5 秒内鼠标实际上报了多少次。8000 Hz 时每 0.125 毫秒就有一次，
/// 所以在单独的高优先级线程上收，不受界面刷新影响。
/// 本程序不在最前面时，Windows 11 最多每秒只给 125 次，测了也不准，所以直接中断。
/// </summary>
internal static class PollTest
{
    const int WarmUp = 2, Slices = 20;        // 每段 0.25 秒，开头两段刚开始动，不计入结果
    const double SliceSeconds = 0.25;

    /// <param name="isTarget">哪些输入设备算数。在测试线程上调用。</param>
    /// <param name="progress">每段结束时给出这一段的回报率。在测试线程上调用。</param>
    /// <returns>10 秒内没有收到输入时返回 null。中途切换到别的窗口时任务变成已取消。</returns>
    public static Task<PollResult?> RunAsync(Func<IntPtr, bool> isTarget, Action<double> progress)
    {
        var done = new TaskCompletionSource<PollResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            var hwnd = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            try
            {
                RawInput.RegisterMouse(hwnd);
                SetTimer(hwnd, 1, 50, IntPtr.Zero); // 鼠标停下时也要按时结束
                done.SetResult(Count(isTarget, progress));
            }
            catch (OperationCanceledException) { done.SetCanceled(); }
            catch (Exception ex) { done.SetException(ex); }
            finally { DestroyWindow(hwnd); }
        }) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();
        return done.Task;
    }

    static PollResult? Count(Func<IntPtr, bool> isTarget, Action<double> progress)
    {
        var counts = new int[WarmUp + Slices];
        double opened = Now(), start = 0;
        int last = 0;
        while (GetMessageW(out var m, IntPtr.Zero, 0, 0) > 0)
        {
            double now = Now();
            bool hit = m.message == RawInput.WM_INPUT && isTarget(RawInput.GetSourceDevice(m.lParam));
            DispatchMessageW(ref m);
            if (m.message == WM_TIMER && !InForeground()) throw new OperationCanceledException();
            if (start == 0)
            {
                if (hit) start = now;
                else if (now - opened > 10) return null;
                else continue;
            }
            int slice = (int)((now - start) / SliceSeconds);
            if (slice > last)
            {
                progress(counts[last] / SliceSeconds);
                last = slice;
            }
            if (slice >= counts.Length) break;
            if (hit) counts[slice]++;
        }
        var rates = counts.Skip(WarmUp).Select(c => c / SliceSeconds).ToList();
        double peak = rates.Max();
        return peak == 0 ? null : new PollResult(rates.Average(), peak, rates.Count(r => r >= peak * 0.9) / (double)rates.Count);
    }

    static bool InForeground()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out int process);
        return process == Environment.ProcessId;
    }

    static double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    const uint WM_TIMER = 0x0113;
    static readonly IntPtr HWND_MESSAGE = new(-3);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowExW(uint exStyle, string className, string? name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr hwnd, out int process);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr callback);
    [DllImport("user32.dll")] static extern int GetMessageW(out MSG m, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG m);
}
