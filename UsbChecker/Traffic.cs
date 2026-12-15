using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UsbChecker;

/// <summary>
/// 不需要管理员权限就能拿到的流量：U 盘/移动硬盘读磁盘计数器，声卡按正在播放或录音的格式换算。
/// 输入设备的流量在 MainWindow 里按报文长度累加。Sample 在后台线程上调用，不能同时调用两次。
/// </summary>
internal sealed class Traffic
{
    /// <summary>只记路径，用时才打开。一直开着句柄会让「安全弹出」失败。</summary>
    sealed class Disk { public required string Key; public required string Path; public long Read = -1, Written; }
    sealed record Endpoint(string Key, IAudioSessionManager2 Sessions, int BytesPerSecond);

    static readonly Guid DiskInterface = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
    const uint IOCTL_DISK_PERFORMANCE = 0x70020;

    readonly List<Disk> _disks = new();
    readonly List<Endpoint> _audio = new();
    HashSet<string>? _wanted;
    DateTime _built;

    /// <summary>能测到流量的设备节点（实例 ID）。</summary>
    public IReadOnlyCollection<string> Sources { get; private set; } = Array.Empty<string>();

    /// <summary>最近一次采样里每个磁盘读、写了多少字节。</summary>
    public IReadOnlyDictionary<string, (long Read, long Written)> DiskActivity { get; private set; } = new Dictionary<string, (long, long)>();
    /// <summary>每个磁盘上的分区。读卡器没插卡时是空列表。</summary>
    public IReadOnlyDictionary<string, List<VolumeLine>> Volumes { get; private set; } = new Dictionary<string, List<VolumeLine>>();
    DateTime _volumesRead;

    /// <summary>设备树变了之后调用，下次采样时重新查找磁盘和声卡。</summary>
    public void Reset(IEnumerable<string> nodeIds) => Volatile.Write(ref _wanted, new HashSet<string>(nodeIds, StringComparer.OrdinalIgnoreCase));

    /// <summary>距离上次采样传输的字节数，按设备节点返回。</summary>
    public Dictionary<string, long> Sample(double seconds)
    {
        // 播放设备可能被用户切换格式，所以隔一阵重新读一次
        var wanted = Interlocked.Exchange(ref _wanted, null);
        if (wanted != null) _known = wanted;
        if (wanted != null || DateTime.UtcNow - _built > TimeSpan.FromSeconds(30)) Build(wanted != null);

        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, long bytes) { if (bytes > 0) result[key] = result.GetValueOrDefault(key) + bytes; }
        var activity = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in _disks)
        {
            using var h = OpenForQuery(d.Path);
            if (h.IsInvalid || ReadDisk(h) is not { } now) continue;
            if (d.Read >= 0)
            {
                activity[d.Key] = (now.Read - d.Read, now.Written - d.Written);
                Add(d.Key, now.Read - d.Read + now.Written - d.Written);
            }
            (d.Read, d.Written) = now;
        }
        DiskActivity = activity;
        if (wanted != null || DateTime.UtcNow - _volumesRead > TimeSpan.FromSeconds(5)) ReadVolumes();
        foreach (var e in _audio)
            if (IsStreaming(e.Sessions)) Add(e.Key, (long)(e.BytesPerSecond * seconds));
        return result;
    }

    HashSet<string> _known = new();

    void Build(bool disks)
    {
        _built = DateTime.UtcNow;
        if (disks)
        {
            _disks.Clear();
            foreach (var path in Cm.GetInterfaces(DiskInterface, null))
            {
                if (Cm.GetInterfaceInstanceId(path) is not { } id || !_known.Contains(id)) continue;
                _disks.Add(new Disk { Key = id, Path = path });
            }
        }
        foreach (var e in _audio) Marshal.ReleaseComObject(e.Sessions);
        _audio.Clear();
        try { FindAudio(); }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { } // 音频服务没运行
        Sources = _disks.Select(d => d.Key).Concat(_audio.Select(a => a.Key)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static SafeFileHandle OpenForQuery(string path) => Kernel.CreateFileW(path, 0, 3, IntPtr.Zero, Kernel.OPEN_EXISTING, 0, IntPtr.Zero);

    // ---- 容量 ----

    const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x2D1080;

    void ReadVolumes()
    {
        _volumesRead = DateTime.UtcNow;
        var result = _disks.ToDictionary(d => d.Key, _ => new List<VolumeLine>(), StringComparer.OrdinalIgnoreCase);
        if (_disks.Count > 0)
        {
            var byNumber = new Dictionary<long, string>();
            foreach (var d in _disks) if (DeviceNumber(d.Path) is { } n) byNumber[n] = d.Key;
            foreach (var drive in System.IO.DriveInfo.GetDrives())
            {
                if (drive.DriveType is not (System.IO.DriveType.Fixed or System.IO.DriveType.Removable)) continue;
                var letter = drive.Name[..2];
                if (DeviceNumber(@"\\.\" + letter) is not { } n || !byNumber.TryGetValue(n, out var key)) continue;
                try { if (drive.IsReady) result[key].Add(new VolumeLine($"{letter} {drive.VolumeLabel}".Trim(), drive.TotalSize, drive.TotalFreeSpace)); }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { } // 刚好被拔掉，或分区已加密锁定
            }
        }
        Volumes = result;
    }

    static long? DeviceNumber(string path)
    {
        using var h = OpenForQuery(path);
        var buf = new byte[12]; // STORAGE_DEVICE_NUMBER：类型、编号、分区
        return !h.IsInvalid && Kernel.DeviceIoControl(h, IOCTL_STORAGE_GET_DEVICE_NUMBER, Array.Empty<byte>(), 0, buf, buf.Length, out _, IntPtr.Zero)
            ? ((long)BitConverter.ToInt32(buf, 0) << 32) | BitConverter.ToUInt32(buf, 4) : null;
    }

    /// <summary>累计读写字节数。</summary>
    static (long Read, long Written)? ReadDisk(SafeFileHandle h)
    {
        var buf = new byte[88]; // DISK_PERFORMANCE，开头是 BytesRead、BytesWritten
        return Kernel.DeviceIoControl(h, IOCTL_DISK_PERFORMANCE, Array.Empty<byte>(), 0, buf, buf.Length, out int got, IntPtr.Zero) && got >= 16
            ? (BitConverter.ToInt64(buf, 0), BitConverter.ToInt64(buf, 8)) : null;
    }

    // ---- 声卡 ----

    static readonly DEVPROPKEY HardwarePath = new("b3f8fa53-0004-438e-9003-51a46e139bfc", 2); // "{1}.USB\VID_…\…"
    static readonly DEVPROPKEY DeviceFormat = new("f19f064d-082c-4e27-bc73-6882a1bb8e4c", 0);

    void FindAudio()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        enumerator.EnumAudioEndpoints(2 /* 播放和录音 */, 1 /* 已启用 */, out var list);
        list.GetCount(out int count);
        for (int i = 0; i < count; i++)
        {
            list.Item(i, out var device);
            device.OpenPropertyStore(0, out var props);
            string? path = null;
            int rate = 0;
            var key = HardwarePath;
            if (props.GetValue(ref key, out var v) >= 0)
            {
                if (v.Type == 31) path = Marshal.PtrToStringUni(v.Pointer);
                PropVariantClear(ref v);
            }
            key = DeviceFormat;
            if (props.GetValue(ref key, out v) >= 0)
            {
                if (v.Type == 65 && v.BlobSize >= 16) rate = Marshal.ReadInt32(v.BlobData, 8); // WAVEFORMATEX.nAvgBytesPerSec
                PropVariantClear(ref v);
            }
            int dot = path?.IndexOf('.') ?? -1;
            if (dot < 0 || rate <= 0 || !_known.Contains(path![(dot + 1)..])) continue;
            var iid = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref iid, 23, IntPtr.Zero, out var manager) >= 0) _audio.Add(new Endpoint(path[(dot + 1)..], (IAudioSessionManager2)manager, rate));
        }
    }

    static bool IsStreaming(IAudioSessionManager2 manager)
    {
        if (manager.GetSessionEnumerator(out var sessions) < 0) return false;
        try
        {
            sessions.GetCount(out int n);
            for (int i = 0; i < n; i++)
            {
                if (sessions.GetSession(i, out var s) < 0) continue;
                bool active = s.GetState(out int state) >= 0 && state == 1;
                Marshal.ReleaseComObject(s);
                if (active) return true;
            }
            return false;
        }
        finally { Marshal.ReleaseComObject(sessions); }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
        [FieldOffset(8)] public int BlobSize;
        [FieldOffset(16)] public IntPtr BlobData;
    }

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant v);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator { void EnumAudioEndpoints(int flow, int states, out IMMDeviceCollection list); }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection { void GetCount(out int count); void Item(int index, out IMMDevice device); }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr args, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        void OpenPropertyStore(int access, out IPropertyStore store);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out int count);
        void GetAt(int index, out DEVPROPKEY key);
        [PreserveSig] int GetValue(ref DEVPROPKEY key, out PropVariant value);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void Unused1();
        void Unused2();
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl { [PreserveSig] int GetState(out int state); }
}

/// <summary>HID 设备一次上报有多少字节。</summary>
internal static class HidReport
{
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);

    public static int InputLength(string? path)
    {
        if (path == null) return 0;
        using var h = Traffic.OpenForQuery(path);
        if (h.IsInvalid || !HidD_GetPreparsedData(h, out var data)) return 0;
        var caps = new ushort[32]; // HIDP_CAPS：Usage、UsagePage、InputReportByteLength……
        int ok = HidP_GetCaps(data, caps);
        HidD_FreePreparsedData(data);
        return ok == 0x00110000 ? caps[2] : 0;
    }
}
