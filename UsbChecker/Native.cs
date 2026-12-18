using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace UsbChecker;

[StructLayout(LayoutKind.Sequential)]
internal struct DEVPROPKEY
{
    public Guid fmtid;
    public uint pid;
    public DEVPROPKEY(string g, uint p) { fmtid = new Guid(g); pid = p; }
}

internal static class Keys
{
    const string Dev = "a45c254e-df1c-4efd-8020-67d146a850e0";
    public static DEVPROPKEY DeviceDesc = new(Dev, 2);
    public static DEVPROPKEY Service = new(Dev, 6);
    public static DEVPROPKEY Class = new(Dev, 9);
    public static DEVPROPKEY ClassGuid = new(Dev, 10);
    public static DEVPROPKEY Manufacturer = new(Dev, 13);
    public static DEVPROPKEY FriendlyName = new(Dev, 14);
    public static DEVPROPKEY LocationInfo = new(Dev, 15);
    public static DEVPROPKEY Address = new(Dev, 30);
    public static DEVPROPKEY BusReportedDeviceDesc = new("540b947e-8b40-45bc-a8a2-6a0b894cbda2", 4);
    public static DEVPROPKEY BluetoothBattery = new("104ea319-6ee2-4701-bd47-8ddbf425bbe5", 2);
    public static DEVPROPKEY BluetoothConnected = new("83da6326-97a6-4088-9453-a1923f573b29", 15);
    /// <summary>经典蓝牙设备自报的类型（Class of Device）。</summary>
    public static DEVPROPKEY BluetoothClass = new("2bd67d8b-8beb-48d5-87e0-6cda3428040a", 10);
    public static DEVPROPKEY InstanceId = new("78c34fc8-104a-4aca-9ea4-524d52996e57", 256);
}

/// <summary>CfgMgr32 设备树 API 的薄封装。</summary>
internal static class Cm
{
    public const int CR_SUCCESS = 0;

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Locate_DevNodeW(out uint pdnDevInst, string? pDeviceID, uint ulFlags);

    [DllImport("CfgMgr32.dll")]
    public static extern int CM_Get_Child(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("CfgMgr32.dll")]
    public static extern int CM_Get_Sibling(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("CfgMgr32.dll")]
    public static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_IDW(uint dnDevInst, char[] Buffer, int BufferLen, uint ulFlags);

    [DllImport("CfgMgr32.dll")]
    static extern int CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY PropertyKey, out uint PropertyType,
        byte[]? PropertyBuffer, ref uint PropertyBufferSize, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_List_SizeW(out uint pulLen, ref Guid InterfaceClassGuid, string? pDeviceID, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_ListW(ref Guid InterfaceClassGuid, string? pDeviceID, char[] Buffer, uint BufferLen, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_PropertyW(string pszDeviceInterface, ref DEVPROPKEY PropertyKey, out uint PropertyType,
        byte[]? PropertyBuffer, ref uint PropertyBufferSize, uint ulFlags);

    public static string GetDeviceId(uint dn)
    {
        var buf = new char[512];
        if (CM_Get_Device_IDW(dn, buf, buf.Length, 0) != CR_SUCCESS) return "";
        int len = Array.IndexOf(buf, '\0');
        return new string(buf, 0, len < 0 ? buf.Length : len);
    }

    public static uint GetProblem(uint dn)
    {
        return CM_Get_DevNode_Status(out _, out uint problem, dn, 0) == CR_SUCCESS ? problem : 0;
    }

    static byte[]? GetRaw(uint dn, DEVPROPKEY key, out uint type)
    {
        uint size = 0;
        CM_Get_DevNode_PropertyW(dn, ref key, out type, null, ref size, 0);
        if (size == 0) return null;
        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(dn, ref key, out type, buf, ref size, 0) != CR_SUCCESS) return null;
        return buf;
    }

    public static string? GetString(uint dn, DEVPROPKEY key)
    {
        var b = GetRaw(dn, key, out uint type);
        if (b == null || type != 0x12) return null; // DEVPROP_TYPE_STRING
        var s = Encoding.Unicode.GetString(b).TrimEnd('\0').Trim();
        return s.Length == 0 ? null : s;
    }

    public static uint? GetUInt(uint dn, DEVPROPKEY key)
    {
        var b = GetRaw(dn, key, out uint type);
        if (b == null || b.Length < 4 || type != 0x7) return null; // DEVPROP_TYPE_UINT32
        return BitConverter.ToUInt32(b, 0);
    }

    /// <summary>读单字节属性（BYTE 或 BOOLEAN）。</summary>
    public static byte? GetByte(uint dn, DEVPROPKEY key)
    {
        var b = GetRaw(dn, key, out uint type);
        return b is { Length: 1 } && type is 0x3 or 0x11 ? b![0] : null;
    }

    public static Guid? GetGuid(uint dn, DEVPROPKEY key)
    {
        var b = GetRaw(dn, key, out uint type);
        if (b == null || b.Length < 16 || type != 0x0D) return null; // DEVPROP_TYPE_GUID
        return new Guid(b.AsSpan(0, 16));
    }

    /// <summary>是不是一个完整的 USB 设备，而不是它的某个接口。</summary>
    public static bool IsUsbDevice(string id) =>
        id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) && !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase);

    public static string[] GetInterfaces(Guid iface, string? deviceId)
    {
        if (CM_Get_Device_Interface_List_SizeW(out uint len, ref iface, deviceId, 0) != CR_SUCCESS || len <= 1)
            return Array.Empty<string>();
        var buf = new char[len];
        if (CM_Get_Device_Interface_ListW(ref iface, deviceId, buf, len, 0) != CR_SUCCESS)
            return Array.Empty<string>();
        return new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public static string? GetInterfaceInstanceId(string path)
    {
        var key = Keys.InstanceId;
        uint size = 0;
        CM_Get_Device_Interface_PropertyW(path, ref key, out _, null, ref size, 0);
        if (size == 0) return null;
        var buf = new byte[size];
        if (CM_Get_Device_Interface_PropertyW(path, ref key, out uint type, buf, ref size, 0) != CR_SUCCESS || type != 0x12)
            return null;
        return Encoding.Unicode.GetString(buf).TrimEnd('\0');
    }
}

internal static class Kernel
{
    /// <summary>只查询信息，不申请读写权限，也不妨碍别的程序使用。</summary>
    public static SafeFileHandle OpenForQuery(string path) => CreateFileW(path, 0, 3, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_WRITE = 0x2;
    public const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
        byte[] lpInBuffer, int nInBufferSize, byte[] lpOutBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);
}

/// <summary>HID 设备的用途和报文长度。</summary>
internal readonly record struct HidCaps(ushort UsagePage, int InputLength, int OutputLength, int FeatureLength, ushort Usage = 0);

internal static class Hid
{
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);

    [DllImport("hid.dll")] static extern bool HidD_SetFeature(SafeFileHandle h, byte[] report, int length);
    [DllImport("hid.dll")] static extern bool HidD_GetFeature(SafeFileHandle h, byte[] report, int length);

    const uint GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_READ = 1;
    const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    static readonly Guid Interface = new("4d1e55b2-f16f-11cf-88cb-001111000030");

    public static IEnumerable<string> GetPaths() => Cm.GetInterfaces(Interface, null);

    public static HidCaps? GetCaps(string path)
    {
        using var h = Kernel.OpenForQuery(path);
        if (h.IsInvalid || !HidD_GetPreparsedData(h, out var data)) return null;
        var caps = new ushort[32]; // HIDP_CAPS：Usage、UsagePage、三种报文的 ReportByteLength……
        int status = HidP_GetCaps(data, caps);
        HidD_FreePreparsedData(data);
        return status == 0x00110000 ? new(caps[1], caps[2], caps[3], caps[4], caps[0]) : null; // HIDP_STATUS_SUCCESS
    }

    [DllImport("hid.dll", CharSet = CharSet.Unicode)] static extern bool HidD_GetProductString(SafeFileHandle h, char[] buffer, int length);

    /// <summary>HID 设备报的产品名，没有时返回空字符串。</summary>
    public static string GetProduct(string path)
    {
        using var h = Kernel.OpenForQuery(path);
        var buffer = new char[127];
        return !h.IsInvalid && HidD_GetProductString(h, buffer, buffer.Length * 2) ? new string(buffer).TrimEnd('\0').Trim() : "";
    }

    public static SafeFileHandle Open(string path, bool overlapped)
    {
        var h = Kernel.CreateFileW(path, GENERIC_READ | Kernel.GENERIC_WRITE, FILE_SHARE_READ | Kernel.FILE_SHARE_WRITE, IntPtr.Zero, Kernel.OPEN_EXISTING, overlapped ? FILE_FLAG_OVERLAPPED : 0, IntPtr.Zero);
        if (!h.IsInvalid) return h;
        h.Dispose();
        throw new System.IO.IOException("Cannot open the HID channel");
    }

    public static bool SetFeature(SafeFileHandle h, byte[] report) => HidD_SetFeature(h, report, report.Length);
    public static bool GetFeature(SafeFileHandle h, byte[] report) => HidD_GetFeature(h, report, report.Length);

    /// <summary>HID 通道所在的 USB 设备的实例 ID。</summary>
    public static string? FindUsbOwner(string path)
    {
        var inst = Cm.GetInterfaceInstanceId(path);
        if (inst == null || Cm.CM_Locate_DevNodeW(out uint dn, inst, 0) != Cm.CR_SUCCESS) return null;
        for (int depth = 0; depth < 8; depth++)
        {
            var id = Cm.GetDeviceId(dn);
            if (Cm.IsUsbDevice(id)) return id;
            if (Cm.CM_Get_Parent(out dn, dn, 0) != Cm.CR_SUCCESS) return null;
        }
        return null;
    }
}

internal enum InputKind { Other, Mouse, Gamepad }

/// <summary>Raw Input：系统级接收鼠标/键盘/手柄等 HID 输入（只读包头，不读按键内容）。</summary>
internal static class RawInput
{
    public const int WM_INPUT = 0x00FF;
    public const int WM_INPUT_DEVICE_CHANGE = 0x00FE;
    const uint RIDEV_INPUTSINK = 0x00000100;
    const uint RIDEV_DEVNOTIFY = 0x00002000;
    const uint RID_HEADER = 0x10000005;
    const uint RIDI_DEVICENAME = 0x20000007;
    const uint RIDI_DEVICEINFO = 0x2000000B;

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICE { public ushort usUsagePage; public ushort usUsage; public uint dwFlags; public IntPtr hwndTarget; }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTHEADER { public uint dwType; public uint dwSize; public IntPtr hDevice; public IntPtr wParam; }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICELIST { public IntPtr hDevice; public uint dwType; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll")]
    static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, out RAWINPUTHEADER pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetRawInputDeviceInfoW(IntPtr hDevice, uint uiCommand, char[]? pData, ref uint pcbSize);

    /// <summary>RID_DEVICE_INFO，只列出用到的字段。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    struct RID_DEVICE_INFO
    {
        [FieldOffset(0)] public uint cbSize;
        [FieldOffset(4)] public uint dwType; // 0 鼠标，1 键盘，2 其他 HID
        [FieldOffset(20)] public ushort usUsagePage;
        [FieldOffset(22)] public ushort usUsage;
    }

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")]
    static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, ref RID_DEVICE_INFO pData, ref uint pcbSize);

    [DllImport("user32.dll")]
    static extern uint GetRawInputDeviceList([Out] RAWINPUTDEVICELIST[]? pRawInputDeviceList, ref uint puiNumDevices, uint cbSize);

    public static bool Register(IntPtr hwnd)
    {
        (ushort page, ushort usage)[] wanted =
        {
            (0x01, 0x02), // 鼠标
            (0x01, 0x06), // 键盘
            (0x01, 0x04), // 摇杆
            (0x01, 0x05), // 手柄
            (0x0C, 0x01), // 多媒体键（音量等）
        };
        var arr = wanted.Select(w => new RAWINPUTDEVICE
        {
            usUsagePage = w.page, usUsage = w.usage,
            dwFlags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, hwndTarget = hwnd
        }).ToArray();
        return RegisterRawInputDevices(arr, (uint)arr.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
    }

    public static IntPtr GetSourceDevice(IntPtr lParam)
    {
        uint size = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        uint r = GetRawInputData(lParam, RID_HEADER, out var hdr, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>());
        return r == uint.MaxValue ? IntPtr.Zero : hdr.hDevice;
    }

    public static List<IntPtr> ListDevices()
    {
        uint n = 0, cb = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
        GetRawInputDeviceList(null, ref n, cb);
        if (n == 0) return new();
        var arr = new RAWINPUTDEVICELIST[n + 8];
        n = (uint)arr.Length;
        uint got = GetRawInputDeviceList(arr, ref n, cb);
        if (got == uint.MaxValue) return new();
        return arr.Take((int)got).Select(d => d.hDevice).ToList();
    }

    static readonly Dictionary<IntPtr, int> Lengths = new();
    /// <summary>这个输入设备一次上报多少字节。</summary>
    public static int ReportLength(IntPtr hDevice)
    {
        if (!Lengths.TryGetValue(hDevice, out int n)) Lengths[hDevice] = n = GetDevicePath(hDevice) is { } path ? Hid.GetCaps(path)?.InputLength ?? 0 : 0;
        return n;
    }

    static readonly Dictionary<IntPtr, InputKind> Kinds = new();
    /// <summary>按设备自己声明的类型判断，和名字、系统语言无关，蓝牙手柄也认得出。</summary>
    public static InputKind GetKind(IntPtr hDevice)
    {
        if (hDevice == IntPtr.Zero) return InputKind.Mouse; // 自检模拟的鼠标
        if (Kinds.TryGetValue(hDevice, out var kind)) return kind;
        uint size = (uint)Marshal.SizeOf<RID_DEVICE_INFO>();
        var info = new RID_DEVICE_INFO { cbSize = size };
        bool ok = GetRawInputDeviceInfo(hDevice, RIDI_DEVICEINFO, ref info, ref size) is not (0 or uint.MaxValue);
        return Kinds[hDevice] = !ok ? InputKind.Other
            : info.dwType == 0 ? InputKind.Mouse
            : info is { dwType: 2, usUsagePage: 0x01, usUsage: 0x04 or 0x05 } ? InputKind.Gamepad : InputKind.Other;
    }

    /// <summary>句柄可能被新设备重用，重新扫描时清掉。</summary>
    public static void ForgetDevices() { Lengths.Clear(); Kinds.Clear(); }

    public static string? GetDevicePath(IntPtr hDevice)
    {
        uint size = 0;
        GetRawInputDeviceInfoW(hDevice, RIDI_DEVICENAME, null, ref size);
        if (size == 0) return null;
        var buf = new char[size + 1];
        if (GetRawInputDeviceInfoW(hDevice, RIDI_DEVICENAME, buf, ref size) == uint.MaxValue) return null;
        int len = Array.IndexOf(buf, '\0');
        return new string(buf, 0, len < 0 ? buf.Length : len);
    }

    /// <summary>把 \\?\HID#VID_046D&amp;PID_C52B...#{guid} 转成设备实例 ID。</summary>
    public static string? GetInstanceId(IntPtr hDevice)
    {
        var path = GetDevicePath(hDevice);
        if (string.IsNullOrEmpty(path)) return null;
        var viaCm = Cm.GetInterfaceInstanceId(path);
        if (!string.IsNullOrEmpty(viaCm)) return viaCm;
        var s = path.StartsWith(@"\\?\") ? path[4..] : path;
        int g = s.LastIndexOf("#{", StringComparison.Ordinal);
        if (g > 0) s = s[..g];
        return s.Replace('#', '\\');
    }
}
