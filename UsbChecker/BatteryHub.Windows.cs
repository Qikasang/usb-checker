using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UsbChecker;

/// <summary>
/// Windows 上给 Battery Hub 驱动用的 HID 读写，照 hidapi 的规矩：读到的报文号为 0 时去掉；
/// 写的报文不够长就补 0 到通道的长度。每个通道打开后就一直在后台收报文，驱动随时取。
/// </summary>
internal sealed class WinHubHost : IHubHost, IDisposable
{
    sealed class Channel(string path, HidCaps caps, SafeFileHandle readHandle, FileStream writer) : IDisposable
    {
        public readonly string Path = path;
        public readonly HidCaps Caps = caps;
        public readonly FileStream Writer = writer;
        public readonly BlockingCollection<byte[]> Inbox = new(new ConcurrentQueue<byte[]>(), 256);
        public readonly CancellationTokenSource Stop = new();
        public SafeFileHandle? Feature;

        public async Task ListenAsync()
        {
            using var reader = new FileStream(readHandle, FileAccess.Read, 0, true);
            var buffer = new byte[Math.Max(Caps.InputLength, 1)];
            try
            {
                while (!Stop.IsCancellationRequested)
                {
                    int n = await reader.ReadAsync(buffer, Stop.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    var frame = buffer[0] == 0 ? buffer[1..n] : buffer[..n];
                    if (!Inbox.TryAdd(frame)) { Inbox.TryTake(out _); Inbox.TryAdd(frame); } // 满了丢最旧的
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            Stop.Cancel();
            Writer.Dispose();
            Feature?.Dispose();
        }
    }

    readonly List<Channel> _channels = new();
    readonly List<Task> _listeners = new();

    public int Open(string path)
    {
        int found = _channels.FindIndex(c => c.Path == path);
        if (found >= 0) return found;
        if (Hid.GetCaps(path) is not { } caps) throw new HubHostException("cannot open device");
        SafeFileHandle read, write;
        try { read = Hid.Open(path, true); }
        catch (IOException) { throw new HubHostException("cannot open device"); }
        try { write = Hid.Open(path, true); }
        catch (IOException) { read.Dispose(); throw new HubHostException("cannot open device"); }
        var channel = new Channel(path, caps, read, new FileStream(write, FileAccess.ReadWrite, 0, true));
        _channels.Add(channel);
        _listeners.Add(Task.Run(channel.ListenAsync));
        return _channels.Count - 1;
    }

    Channel Get(int handle) => handle >= 0 && handle < _channels.Count ? _channels[handle] : throw new HubHostException("device not open");

    public byte[] Read(int handle, int timeoutMs)
    {
        var c = Get(handle);
        return c.Inbox.TryTake(out var frame, timeoutMs) ? frame : Array.Empty<byte>();
    }

    public void Write(int handle, byte[] report)
    {
        var c = Get(handle);
        if (c.Caps.OutputLength == 0 || report.Length == 0) throw new HubHostException("Cannot write to hid device");
        var padded = report.Length >= c.Caps.OutputLength ? report : Pad(report, c.Caps.OutputLength);
        try
        {
            using var timeout = new CancellationTokenSource(1000);
            c.Writer.WriteAsync(padded, timeout.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            throw new HubHostException("Cannot write to hid device");
        }
    }

    public void SendFeature(int handle, byte[] report)
    {
        var c = Get(handle);
        var padded = report.Length >= c.Caps.FeatureLength ? report : Pad(report, c.Caps.FeatureLength);
        if (c.Caps.FeatureLength == 0 || !HidD_SetFeature(FeatureHandle(c), padded, padded.Length))
            throw new HubHostException("could not send feature report to device");
    }

    public byte[] GetFeature(int handle, int reportId, int length)
    {
        var c = Get(handle);
        var buffer = new byte[Math.Max(length, 1)];
        buffer[0] = (byte)reportId;
        if (c.Caps.FeatureLength == 0 || !HidD_GetFeature(FeatureHandle(c), buffer, buffer.Length))
            throw new HubHostException("could not get feature report from device");
        return buffer;
    }

    static SafeFileHandle FeatureHandle(Channel c)
    {
        if (c.Feature is { IsInvalid: false } h) return h;
        try { return c.Feature = Hid.Open(c.Path, false); }
        catch (IOException) { throw new HubHostException("cannot open device"); }
    }

    static byte[] Pad(byte[] report, int length)
    {
        var padded = new byte[length];
        report.CopyTo(padded, 0);
        return padded;
    }

    public void Dispose()
    {
        foreach (var c in _channels) c.Dispose();
        try { Task.WaitAll(_listeners.ToArray(), 2000); } catch (AggregateException) { }
    }

    [DllImport("hid.dll")] static extern bool HidD_SetFeature(SafeFileHandle h, byte[] report, int length);
    [DllImport("hid.dll")] static extern bool HidD_GetFeature(SafeFileHandle h, byte[] report, int length);
}
