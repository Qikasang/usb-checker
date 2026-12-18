using System.IO;
using System.Reflection;
using System.Text.Json;
using Jint;
using Acornima.Ast;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace UsbChecker;

/// <summary>一个 HID 通道（Windows 上的一个顶层集合）。Interface 为空 = 不是 USB 复合设备的某个接口。</summary>
internal sealed record HubChannel(string Path, int UsagePage, int Usage, int? Interface);

/// <summary>一个 USB 设备和它的全部 HID 通道，就是 Battery Hub 说的 logical device。</summary>
internal sealed record HubDevice(int VendorId, int ProductId, string Product, IReadOnlyList<HubChannel> Channels);

/// <summary>Battery Hub 驱动读写设备用的接口。和 node-hid 一样：报文开头是报文号，读到的报文号为 0 时去掉。读不到返回空数组。</summary>
internal interface IHubHost
{
    int Open(string path);
    byte[] Read(int handle, int timeoutMs);
    void Write(int handle, byte[] report);
    void SendFeature(int handle, byte[] report);
    byte[] GetFeature(int handle, int reportId, int length);
}

/// <summary>出错时的说明要和 node-hid 一样，驱动靠它判断（比如 "Cannot write" 时换个报文号再试）。</summary>
internal sealed class HubHostException(string message) : Exception(message);

/// <summary>
/// 运行 Battery Hub（github.com/battery-hub/battery-hub，MIT 许可）的 HID 电量驱动。
/// 驱动是 Battery Hub 原样的 JavaScript（vendor/battery-hub/bundle.js），用 Jint 运行；
/// runtime.js 代替它要的 Node 和 node-hid。更新驱动：tools/bundle-battery-hub.py。
/// </summary>
internal static class BatteryHubJs
{
    static readonly Lazy<Prepared<Script>[]> Scripts = new(() => new[] { Prepare("runtime.js"), Prepare("bundle.js") });

    static Prepared<Script> Prepare(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("battery-hub/" + name)
            ?? throw new InvalidOperationException("missing " + name);
        using var reader = new StreamReader(stream);
        return Engine.PrepareScript(reader.ReadToEnd(), name);
    }

    static readonly object DetectLock = new();
    static Engine? _detector;
    internal static string? LastError;

    /// <summary>Battery Hub 有没有能读这个设备的驱动，有就返回驱动名。不碰设备。</summary>
    public static string? Detect(HubDevice device)
    {
        lock (DetectLock)
        {
            try
            {
                _detector ??= NewEngine(null);
                var id = Call(_detector, "detect", ToJs(_detector, device));
                return id.IsString() ? id.AsString() : null;
            }
            catch (Exception ex) when (ex is JavaScriptException or JintException) { LastError = ex.Message; return null; }
        }
    }

    /// <summary>用驱动读电量。设备休眠、关机或不回答时返回 null。会同步等设备回答，要在后台线程上调用。</summary>
    public static VendorBattery.Level? Read(HubDevice device, string driver, IHubHost host)
    {
        var engine = NewEngine(host);
        Call(engine, "run", ToJs(engine, device), driver);
        var hub = engine.GetValue("BatteryHub");
        engine.Advanced.ProcessTasks();
        var r = hub.Get("result");
        if (!r.IsObject()) return null;
        var capacity = r.Get("capacity");
        if (!capacity.IsNumber()) return null;
        int percent = (int)Math.Round(capacity.AsNumber());
        bool charging = r.Get("charging") is { } c && c.IsBoolean() && c.AsBoolean();
        if (percent is < 0 or > 100) return null;
        return percent > 0 ? new(percent, charging) : charging ? new(null, true) : null;
    }

    static JsValue Call(Engine engine, string name, params JsValue[] args)
    {
        var hub = engine.GetValue("BatteryHub");
        return engine.Invoke(hub.Get(name), hub, args);
    }

    static Engine NewEngine(IHubHost? host)
    {
        var engine = new Engine(o => o.CatchClrExceptions(e => e is HubHostException).TimeoutInterval(TimeSpan.FromSeconds(25)));
        var api = new JsObject(engine);
        void Add(string name, Func<JsValue[], JsValue> body) =>
            api.Set(name, new ClrFunction(engine, name, (_, args) => body(args)));
        IHubHost Host() => host ?? throw new HubHostException("cannot open device");
        Add("open", a => Host().Open(a[0].AsString()));
        Add("read", a => Bytes(engine, Host().Read((int)a[0].AsNumber(), (int)Math.Max(0, a[1].AsNumber()))));
        Add("write", a => { var b = ToBytes(a[1]); Host().Write((int)a[0].AsNumber(), b); return b.Length; });
        Add("sendFeature", a => { var b = ToBytes(a[1]); Host().SendFeature((int)a[0].AsNumber(), b); return b.Length; });
        Add("getFeature", a => Bytes(engine, Host().GetFeature((int)a[0].AsNumber(), (int)a[1].AsNumber(), (int)a[2].AsNumber())));
        Add("sleep", a => { Thread.Sleep((int)Math.Clamp(a[0].AsNumber(), 0, 10000)); return JsValue.Undefined; });
        engine.SetValue("__host", api);
        foreach (var script in Scripts.Value) engine.Execute(script);
        return engine;
    }

    static JsValue ToJs(Engine engine, HubDevice d)
    {
        var json = JsonSerializer.Serialize(new
        {
            vendorId = d.VendorId, productId = d.ProductId, product = d.Product,
            channels = d.Channels.Select(c => new { path = c.Path, usagePage = c.UsagePage, usage = c.Usage, @interface = c.Interface }),
        });
        return engine.Evaluate("JSON.parse(" + JsonSerializer.Serialize(json) + ")");
    }

    static byte[] ToBytes(JsValue v)
    {
        var a = v.AsArray();
        var bytes = new byte[a.Length];
        for (uint i = 0; i < a.Length; i++) bytes[i] = (byte)(int)a[i].AsNumber();
        return bytes;
    }

    static JsValue Bytes(Engine engine, byte[] b) => new JsArray(engine, b.Select(x => (JsValue)(int)x).ToArray());

    /// <summary>自检用：模拟一个 Cooler Master MM712 接收器（46 81 -> 47 81 ... 第 10 字节电量 77，第 11 字节充电），看驱动能不能读出来。</summary>
    internal static string SelfCheck()
    {
        var device = new HubDevice(0x2516, 0x01B7, "MM712", new[] { new HubChannel("fake", 0xFF0A, 1, 3) });
        string? driver = Detect(device);
        var level = driver == null ? null : Read(device, driver, new FakeHost());
        return $"{driver} {level?.Percent}% {(level?.Charging == true ? "charging" : "")}".Trim();
    }

    sealed class FakeHost : IHubHost
    {
        readonly Queue<byte[]> _inbox = new();
        public int Open(string path) => 0;
        public byte[] Read(int handle, int timeoutMs)
        {
            if (_inbox.Count > 0) return _inbox.Dequeue();
            Thread.Sleep(Math.Min(timeoutMs, 10));
            return Array.Empty<byte>();
        }
        public void Write(int handle, byte[] report)
        {
            if (report.Length < 3 || report[1] != 0x46 || report[2] != 0x81) return;
            var r = new byte[64];
            r[0] = 0x47; r[1] = 0x81; r[10] = 77; r[11] = 1;
            _inbox.Enqueue(r);
        }
        public void SendFeature(int handle, byte[] report) { }
        public byte[] GetFeature(int handle, int reportId, int length) => new byte[length];
    }
}
