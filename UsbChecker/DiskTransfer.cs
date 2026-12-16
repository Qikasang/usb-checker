using System.ComponentModel;
using System.Windows.Media;

namespace UsbChecker;

/// <summary>一块硬盘在这一秒读写了多少。Volumes 为空 = 没有能认出的分区。</summary>
internal sealed record DiskSample(string Key, string Model, long Read, long Written, IReadOnlyList<VolumeLine> Volumes);

/// <summary>硬盘传输面板里的一行。</summary>
public sealed record TransferLine(string Key, string Name, string RateText, string TotalText, double Share, Brush BarBrush, bool HasBar)
{
    internal double Rate { get; init; }
}

/// <summary>
/// 看哪几块盘正在读、哪几块盘正在写，拼成「从哪里拷到哪里」。
/// Windows 只按盘记总数，不说哪个字节去了哪里，所以是按同一时间的读写速度对应的估算。
/// 界面绑定这个对象，每秒 Update 一次。
/// </summary>
public sealed class DiskTransfer : INotifyPropertyChanged
{
    const double Floor = 2 << 20;       // 慢于 2 MB/s 的当成系统的日常读写
    const double AutoFloor = 5 << 20;   // 写得比这快才自动弹出来
    const int Window = 4;               // Windows 攒一批再写，取几秒的平均才不会忽快忽慢
    const double HoldSeconds = 6;       // 停了以后多留几秒，文件之间的间隙不会闪

    sealed class Disk
    {
        public readonly Queue<(long Read, long Written, double Seconds)> Recent = new();
        public double Read, Written;
        public long TotalRead, TotalWritten;
        public double SourceFor = double.MaxValue, DestinationFor = double.MaxValue; // 离上次算作来源或去向过了几秒
    }

    readonly Dictionary<string, Disk> _disks = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<TransferLine> Sources { get; private set; } = Array.Empty<TransferLine>();
    public IReadOnlyList<TransferLine> Destinations { get; private set; } = Array.Empty<TransferLine>();
    /// <summary>有盘正在写入。</summary>
    public bool IsActive => Destinations.Count > 0;
    public bool IsIdle => !IsActive;
    /// <summary>有一块盘在读、另一块盘在写，看起来是在拷文件。</summary>
    public bool IsCopying { get; private set; }
    public string Summary { get; private set; } = "";
    public string Note { get; private set; } = "";

    internal void Update(IReadOnlyCollection<DiskSample> samples, double seconds)
    {
        seconds = Math.Max(0.1, seconds);
        bool wasIdle = IsIdle;
        foreach (var gone in _disks.Keys.Except(samples.Select(s => s.Key), StringComparer.OrdinalIgnoreCase).ToList()) _disks.Remove(gone);
        foreach (var s in samples)
        {
            if (!_disks.TryGetValue(s.Key, out var d)) _disks[s.Key] = d = new();
            d.Recent.Enqueue((s.Read, s.Written, seconds));
            if (d.Recent.Count > Window) d.Recent.Dequeue();
            double time = d.Recent.Sum(x => x.Seconds);
            d.Read = d.Recent.Sum(x => x.Read) / time;
            d.Written = d.Recent.Sum(x => x.Written) / time;
            d.SourceFor += seconds;
            d.DestinationFor += seconds;
        }

        // 比最忙的那块盘慢二十倍以上的，多半是系统自己的读写
        double busiest = _disks.Values.Select(d => Math.Max(d.Read, d.Written)).DefaultIfEmpty().Max();
        double floor = Math.Max(Floor, busiest * 0.05);
        bool fresh = !_disks.Values.Any(d => d.DestinationFor <= HoldSeconds);
        foreach (var d in _disks.Values) if (d.Written >= floor) d.DestinationFor = 0;
        if (fresh) foreach (var d in _disks.Values) { d.TotalRead = d.TotalWritten = 0; d.SourceFor = double.MaxValue; } // 新的一次，重新累计
        var writing = _disks.Values.Where(d => d.DestinationFor <= HoldSeconds).ToHashSet();
        if (writing.Count > 0)
            foreach (var d in _disks.Values)
                // 一边写一边读的盘，读得不多就只算去向（例如杀毒软件在检查刚写进去的文件）
                if (d.Read >= floor && (!writing.Contains(d) || d.Read >= d.Written * 0.5)) d.SourceFor = 0;
        var reading = _disks.Values.Where(d => writing.Count > 0 && d.SourceFor <= HoldSeconds).ToHashSet();
        foreach (var s in samples)
        {
            var d = _disks[s.Key];
            d.TotalRead += s.Read;
            d.TotalWritten += s.Written;
        }

        if (wasIdle && writing.Count == 0) return; // 大多数时候都是这样，不用刷新界面

        double read = reading.Sum(d => d.Read), written = writing.Sum(d => d.Written);
        IsCopying = written >= AutoFloor && reading.Any(r => writing.Any(w => w != r)) || IsCopying && writing.Count > 0 && reading.Count > 0;

        var sources = new List<TransferLine>();
        var destinations = new List<TransferLine>();
        foreach (var s in samples)
        {
            var d = _disks[s.Key];
            string name = s.Volumes.Count > 0 ? string.Join("  ", s.Volumes.Select(v => v.Name)) : s.Model;
            if (reading.Contains(d))
                sources.Add(new(s.Key, name, Lang.T("读 {0}", DeviceNode.FormatRate(d.Read)), Lang.T("已读 {0}", VolumeLine.Size(d.TotalRead)),
                    read > 0 ? d.Read / read : 0, Icons.Accent, reading.Count > 1) { Rate = d.Read });
            if (!writing.Contains(d)) continue;
            var space = new VolumeLine("", s.Volumes.Sum(v => v.Total), s.Volumes.Sum(v => v.Free));
            var total = new List<string> { Lang.T("已写 {0}", VolumeLine.Size(d.TotalWritten)) };
            if (space.Total > 0) total.Add(Lang.T("剩 {0}", VolumeLine.Size(space.Free)));
            if (space.Total > 0 && d.Written >= floor) total.Add(TimeToFull(space.Free / d.Written));
            destinations.Add(new(s.Key, name, Lang.T("写 {0}", DeviceNode.FormatRate(d.Written)), string.Join(" · ", total), space.UsedShare, space.BarBrush, space.Total > 0) { Rate = d.Written });
        }
        if (writing.Count > 0 && written >= floor && read < written * 0.5)
            sources.Add(new("", Lang.T("其他来源"), DeviceNode.FormatRate(written - read), Lang.T("网络、手机，或软件自己生成的内容"), 0, Icons.Accent, false) { Rate = written - read });

        Sources = sources.OrderByDescending(s => s.Key.Length > 0).ThenByDescending(s => s.Rate).ToList();
        Destinations = destinations.OrderByDescending(s => s.Rate).ToList();
        Summary = writing.Count > 0 ? Lang.T("合计写入 {0}", DeviceNode.FormatRate(written)) : "";
        Note = writing.Count > 1 ? Lang.T("同时有几块盘在写，系统不区分哪块写到哪块。") : Lang.T("按同一时间的读写速度对应，是估算。");
        foreach (var name in new[] { nameof(Sources), nameof(Destinations), nameof(IsActive), nameof(IsIdle), nameof(IsCopying), nameof(Summary), nameof(Note) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    static string TimeToFull(double seconds) =>
        seconds < 60 ? Lang.T("不到 1 分钟写满") : seconds < 7200 ? Lang.T("约 {0} 分钟写满", (int)(seconds / 60)) : Lang.T("约 {0} 小时写满", (int)(seconds / 3600));

    public event PropertyChangedEventHandler? PropertyChanged;
}
