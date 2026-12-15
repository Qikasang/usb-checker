using System.Diagnostics;

namespace UsbChecker;

/// <summary>一次回报率测试的结果。Steady 是保持在最高值九成以上的时间占比，0 到 1。</summary>
internal sealed record PollResult(double Average, double Peak, double Steady);

/// <summary>数 5 秒内设备实际上报了多少次。</summary>
internal static class PollTest
{
    const int WarmUp = 2, Slices = 20;        // 每段 0.25 秒，开头两段刚开始动，不计入结果

    /// <param name="progress">每段结束时给出这一段的回报率。</param>
    /// <returns>10 秒内没有收到输入时返回 null。</returns>
    /// <exception cref="OperationCanceledException">中途切换到了别的窗口。后台会被 Windows 限速，测了也不准。</exception>
    public static async Task<PollResult?> RunAsync(InputMonitor input, IReadOnlySet<IntPtr> devices, Action<double> progress)
    {
        var last = input.Total(devices);
        for (int waited = 0; input.Total(devices).Count == last.Count; waited += 50)
        {
            if (waited >= 10_000) return null;
            await Task.Delay(50);
            if (!InputMonitor.InForeground()) throw new OperationCanceledException();
        }

        var rates = new List<double>();
        last = input.Total(devices);
        for (int i = 0; i < WarmUp + Slices; i++)
        {
            await Task.Delay(250);
            if (!InputMonitor.InForeground()) throw new OperationCanceledException();
            var now = input.Total(devices);
            double rate = (now.Count - last.Count) * (double)Stopwatch.Frequency / (now.Ticks - last.Ticks);
            last = now;
            progress(rate);
            if (i >= WarmUp) rates.Add(rate);
        }
        double peak = rates.Max();
        return peak == 0 ? null : new PollResult(rates.Average(), peak, rates.Count(r => r >= peak * 0.9) / (double)rates.Count);
    }
}
