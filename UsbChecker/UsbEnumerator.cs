using System.Text.RegularExpressions;

namespace UsbChecker;

internal sealed class EnumResult
{
    public List<DeviceNode> Roots { get; } = new();
    public Dictionary<string, DeviceNode> ById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<IntPtr, DeviceNode> ByRawHandle { get; } = new();
    public List<DeviceNode> Devices { get; } = new();
    public int UsbDeviceCount;
    /// <summary>蓝牙地址 → 这个设备的各项服务。耳机的电量记在「免提」服务上，不在设备本身上。</summary>
    public Dictionary<string, List<uint>> BluetoothServices { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>遍历 Windows 设备树，挑出所有 USB 主控制器及其下面的 Hub、设备、接口。</summary>
internal static class UsbEnumerator
{
    static readonly Guid UsbClass = new("36fc9e60-c465-11cf-8056-444553540000");
    internal static readonly Regex BluetoothService = new(@"^BTHENUM\\\{.*&([0-9A-F]{12})_C[0-9A-F]{8}$", RegexOptions.IgnoreCase);
    internal static readonly Regex BluetoothAddress = new(@"^BTHENUM\\DEV_([0-9A-F]{12})\\", RegexOptions.IgnoreCase);
    static readonly Regex VidPid = new(@"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);

    static readonly Dictionary<ushort, string> Vendors = new()
    {
        [0x046D] = "Logitech 罗技", [0x045E] = "Microsoft", [0x05AC] = "Apple", [0x1532] = "Razer 雷蛇",
        [0x1038] = "SteelSeries 赛睿", [0x046A] = "Cherry", [0x0951] = "Kingston 金士顿", [0x0781] = "SanDisk 闪迪",
        [0x8087] = "Intel", [0x8086] = "Intel", [0x0BDA] = "Realtek 瑞昱", [0x1B1C] = "Corsair 海盗船",
        [0x3434] = "Keychron", [0x05E3] = "Genesys Logic", [0x2109] = "VIA Labs", [0x0B05] = "ASUS 华硕",
        [0x413C] = "Dell", [0x03F0] = "HP", [0x17EF] = "Lenovo 联想", [0x054C] = "Sony", [0x057E] = "Nintendo",
        [0x28DE] = "Valve", [0x0A12] = "CSR", [0x0E8D] = "MediaTek", [0x04E8] = "Samsung 三星", [0x18D1] = "Google",
        [0x2717] = "Xiaomi 小米", [0x12D1] = "Huawei 华为", [0x1A86] = "沁恒 WCH", [0x10C4] = "Silicon Labs",
        [0x0403] = "FTDI", [0x0C45] = "Microdia", [0x1022] = "AMD", [0x1002] = "AMD", [0x258A] = "SINO WEALTH",
        [0x373B] = "Compx", [0x3554] = "Compx", [0x093A] = "PixArt 原相", [0x0D8C] = "C-Media", [0x1395] = "Sennheiser/EPOS",
        [0x0E6F] = "PDP", [0x2DC8] = "8BitDo", [0x04D9] = "Holtek", [0x1EA7] = "SHARKOON", [0x320F] = "Telink",
        [0x04CA] = "Lite-On", [0x13D3] = "IMC Networks", [0x0489] = "Foxconn", [0x8564] = "Transcend 创见",
        [0x152D] = "JMicron", [0x174C] = "ASMedia", [0x1D6B] = "Linux Foundation", [0x30C9] = "Luxshare", [0x0909] = "Audio-Technica 铁三角", [0x3837] = "MCHOSE 迈从", [0x2CA3] = "DJI 大疆", [0x2D99] = "EDIFIER 漫步者",
    };

    public static EnumResult Enumerate(bool showEmptyPorts)
    {
        var res = new EnumResult();
        if (Cm.CM_Locate_DevNodeW(out uint root, null, 0) != Cm.CR_SUCCESS) return res;
        Walk(root, null, false, res, showEmptyPorts);
        AddOtherInputs(res);
        foreach (var d in res.Devices.Where(d => d.BluetoothDevNode != 0)) ApplyBluetooth(d, res);
        foreach (var group in res.Devices.Where(d => d.BluetoothDevNode != 0).GroupBy(AdapterOf).ToList()) if (group.Key != null) ShowUnderAdapter(group.Key, group, res);
        foreach (var n in res.ById.Values) Finish(n);
        foreach (var r in res.Roots) FinishPlaceholders(r);
        MapRawInput(res);
        return res;
    }

    static void Walk(uint dn, DeviceNode? parent, bool inUsb, EnumResult res, bool showEmpty)
    {
        string id = Cm.GetDeviceId(dn);
        bool isUsb = id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase);
        bool isDevice = Cm.IsUsbDevice(id) && !id.Contains("ROOT_HUB", StringComparison.OrdinalIgnoreCase);
        bool isController = !inUsb && !isUsb && Cm.GetGuid(dn, Keys.ClassGuid) == UsbClass;

        if (BluetoothService.Match(id) is { Success: true } service)
        {
            if (!res.BluetoothServices.TryGetValue(service.Groups[1].Value, out var services)) res.BluetoothServices[service.Groups[1].Value] = services = new();
            services.Add(dn);
        }

        DeviceNode? me = null;
        if (inUsb || isController)
        {
            me = Build(dn, id, isController);
            me.Parent = parent;
            if (isController) me.IsExpanded = true;
            if (parent == null) res.Roots.Add(me); else parent.Children.Add(me);
            res.ById[id] = me;
            if (isDevice) res.UsbDeviceCount++;
        }

        if (Cm.CM_Get_Child(out uint child, dn, 0) == Cm.CR_SUCCESS)
        {
            while (true)
            {
                Walk(child, me, inUsb || isController, res, showEmpty);
                if (Cm.CM_Get_Sibling(out uint next, child, 0) != Cm.CR_SUCCESS) break;
                child = next;
            }
        }

        if (me != null && isUsb)
        {
            var hubPath = Cm.GetInterfaces(UsbHub.HubInterface, id).FirstOrDefault();
            if (hubPath != null) ApplyHub(me, hubPath, showEmpty);
            else if (isDevice && !id.Contains("LAMPARRAY", StringComparison.OrdinalIgnoreCase))
            {
                var m = VidPid.Match(id);
                // 用 VID:PID + 名字而不是实例 ID，换个口插还认得
                MarkDevice(res, me, $"USB|{(m.Success ? m.Value.ToUpperInvariant() : id)}|{me.RawName}");
                me.DefaultShown = me.Icon != Icons.Bluetooth;
                if (me.Icon is Icons.Usb or Icons.Wireless) me.Icon = MainFunctionIcon(me) ?? me.Icon;
            }
        }
        else if (me != null && (id.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase)))
        {
            me.BluetoothDevNode = dn;
            MarkDevice(res, me, $"BT|{me.RawName}");
        }
    }

    static DeviceNode? AdapterOf(DeviceNode device)
    {
        var n = device.Parent;
        while (n != null && !Cm.IsUsbDevice(n.Key)) n = n.Parent;
        return n;
    }

    /// <summary>蓝牙设备直接列在适配器下面并展开；系统自己的枚举器和服务收到一项里。</summary>
    static void ShowUnderAdapter(DeviceNode adapter, IEnumerable<DeviceNode> devices, EnumResult res)
    {
        foreach (var d in devices) d.Parent!.Children.Remove(d);
        var system = new DeviceNode { Key = adapter.Key + "|system", Name = Lang.T("系统的蓝牙组件"), Icon = Icons.Chip, Parent = adapter };
        foreach (var c in adapter.Children) { c.Parent = system; system.Children.Add(c); }
        adapter.Children.Clear();
        foreach (var d in devices) { d.Parent = adapter; adapter.Children.Add(d); }
        if (system.Children.Count > 0) { adapter.Children.Add(system); res.ById[system.Key] = system; }
        adapter.IsExpanded = true;
    }

    static void ApplyBluetooth(DeviceNode device, EnumResult res)
    {
        // 经典蓝牙设备的各项服务在系统里和设备并列，挪到设备下面，打字时才会点亮键盘而不是电脑的蓝牙适配器
        if (BluetoothAddress.Match(device.Key) is { Success: true } a && res.BluetoothServices.TryGetValue(a.Groups[1].Value, out var services))
        {
            device.BluetoothServices = services;
            foreach (uint dn in services)
            {
                if (!res.ById.TryGetValue(Cm.GetDeviceId(dn), out var service) || service.Parent == null || service.Parent != device.Parent) continue;
                service.Parent.Children.Remove(service);
                service.Parent = device;
                device.Children.Add(service);
            }
        }
        device.Icon = BluetoothIcon(Cm.GetUInt(device.BluetoothDevNode, Keys.BluetoothClass), MainFunctionIcon(device), device.RawName);
        device.DetailParts.Remove("Microsoft"); // 这是驱动的厂商
        if (!device.DetailParts.Contains(Lang.T("蓝牙"))) device.DetailParts.Insert(0, Lang.T("蓝牙"));
    }

    /// <summary>先看设备自报的类型，再看它提供的功能，最后看名字。</summary>
    internal static string BluetoothIcon(uint? deviceClass, string? function, string name)
    {
        uint major = (deviceClass ?? 0) >> 8 & 0x1F, minor = (deviceClass ?? 0) >> 2 & 0x3F;
        if (major == 4) return Icons.Audio;
        if (major == 5)
        {
            if ((minor & 0xF) is 1 or 2) return Icons.Game;
            if ((minor >> 4) is 1 or 3) return Icons.Keyboard; // 3 = 键盘带触摸板
            if (minor >> 4 == 2) return Icons.Mouse;
        }
        if (function != null) return function;
        bool Has(params string[] words) => words.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));
        return Has("keyboard", "键盘") ? Icons.Keyboard : Has("mouse", "鼠标") ? Icons.Mouse : Has("headphone", "headset", "earbuds", "buds", "耳机", "音箱") ? Icons.Audio
            : Has("controller", "gamepad", "手柄") ? Icons.Game : Icons.Bluetooth;
    }

    /// <summary>设备的第一个接口通常就是它的主要功能：鼠标的 0 号接口是鼠标，键盘的是键盘。</summary>
    static string? MainFunctionIcon(DeviceNode device)
    {
        foreach (var itf in device.Children.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase))
            foreach (var n in itf.Children.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase).Prepend(itf))
                if (n.Icon is Icons.Mouse or Icons.Keyboard or Icons.Audio or Icons.Drive or Icons.Camera or Icons.Game) return n.Icon;
        return null;
    }

    static void MarkDevice(EnumResult res, DeviceNode n, string prefKey)
    {
        n.IsDevice = true;
        n.PrefKey = prefKey;
        res.Devices.Add(n);
    }

    static DeviceNode Build(uint dn, string id, bool isController)
    {
        string? friendly = Cm.GetString(dn, Keys.FriendlyName);
        string? bus = Cm.GetString(dn, Keys.BusReportedDeviceDesc);
        string? desc = Cm.GetString(dn, Keys.DeviceDesc);
        string? mfg = Cm.GetString(dn, Keys.Manufacturer);
        string? cls = Cm.GetString(dn, Keys.Class);
        string? loc = Cm.GetString(dn, Keys.LocationInfo);
        string? svc = Cm.GetString(dn, Keys.Service);
        uint? addr = Cm.GetUInt(dn, Keys.Address);
        uint problem = Cm.GetProblem(dn);
        bool isUsb = id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase);

        string name = friendly ?? (isUsb ? bus : null) ?? desc ?? bus ?? id; // 没装驱动的设备可能什么名字都没有
        var slot = Regex.Match(id, @"&LAMPARRAY\\.*_SLOT(\d+)$", RegexOptions.IgnoreCase);
        string raw = name;
        name = slot.Success ? Lang.T("灯效槽位 {0}（{1} 的 LampArray 接口）", slot.Groups[1].Value, name) : Lang.DeviceName(name);
        if (desc != null) desc = Lang.DeviceName(desc);
        if (bus != null) bus = Lang.DeviceName(bus);
        if (loc != null) loc = Lang.DeviceName(loc);

        ushort vid = 0;
        string? vidPid = null;
        var m = VidPid.Match(id);
        if (m.Success)
        {
            vid = Convert.ToUInt16(m.Groups[1].Value, 16);
            vidPid = $"{m.Groups[1].Value.ToUpper()}:{m.Groups[2].Value.ToUpper()}";
        }
        if (name == id && vidPid != null) name = Vendors.TryGetValue(vid, out var maker) ? Lang.T("{0} 设备（{1}）", Lang.Vendor(maker), vidPid) : Lang.T("未命名设备（{0}）", vidPid);
        if (mfg != null) mfg = Lang.DeviceName(mfg);
        // 驱动厂商常常是 "Microsoft"（通用驱动），不代表设备真是微软的
        bool mfgUsable = mfg != null && !mfg.StartsWith("(") && !mfg.StartsWith("（") && !(mfg == "Microsoft" && vid != 0 && vid != 0x045E);
        string? vendor = Vendors.TryGetValue(vid, out var vn) ? Lang.Vendor(vn) : (mfgUsable ? mfg : null);
        var n = new DeviceNode { Key = id, Name = name, RawName = raw };
        if (isUsb && addr is uint a and > 0 and < 256) n.Port = (int)a;
        if (vendor != null && !isController) n.DetailParts.Insert(0, vendor);
        if (problem != 0) n.DetailParts.Add(Lang.T("⚠ 设备有问题（代码 {0}）", problem));

        n.Icon = PickIcon(id, cls, raw, desc, isController, vid);

        n.Props.Add(new(Lang.T("名称"), name));
        if (desc != null && desc != name) n.Props.Add(new(Lang.T("驱动描述"), desc));
        if (bus != null && bus != name) n.Props.Add(new(Lang.T("设备自报名"), bus));
        if (vendor != null) n.Props.Add(new(Lang.T("厂商"), vendor));
        if (mfg != null && mfg != vendor) n.Props.Add(new(Lang.T("驱动厂商"), mfg));
        if (vidPid != null) n.Props.Add(new("VID:PID", vidPid));
        if (cls != null) n.Props.Add(new(Lang.T("设备类别"), cls));
        if (svc != null) n.Props.Add(new(Lang.T("驱动服务"), svc));
        if (loc != null) n.Props.Add(new(Lang.T("位置"), loc));
        if (problem != 0) n.Props.Add(new(Lang.T("问题代码"), problem.ToString()));
        n.Props.Add(new(Lang.T("实例 ID"), id));
        return n;
    }

    static string PickIcon(string id, string? cls, string name, string? desc, bool isController, ushort vid)
    {
        if (isController) return Icons.Chip;
        string all = $"{id} {cls} {name} {desc}".ToLowerInvariant();
        if (cls == "Mouse") return Icons.Mouse;
        if (cls == "Keyboard") return Icons.Keyboard;
        if (all.Contains("hub") || all.Contains("集线器")) return Icons.Usb;
        if (cls is "DiskDrive" or "Volume" or "SCSIAdapter" or "WPD" || all.Contains("usbstor") || all.Contains("uaspstor")) return Icons.Drive;
        if (cls is "MEDIA" or "AudioEndpoint" || all.Contains("audio") || all.Contains("音频")) return Icons.Audio;
        if (cls is "Camera" or "Image") return Icons.Camera;
        if (cls == "Bluetooth" || all.Contains("bluetooth") || all.Contains("蓝牙")) return Icons.Bluetooth;
        if (cls == "Net") return Icons.Network;
        if (cls == "Printer" || all.Contains("usbprint")) return Icons.Printer;
        if (all.Contains("receiver") || all.Contains("接收器") || all.Contains("dongle") || all.Contains("unifying") || all.Contains("bolt")) return Icons.Wireless;
        if (all.Contains("game") || all.Contains("游戏") || all.Contains("xbox") || all.Contains("controller") && !all.Contains("system controller")) return Icons.Game;
        if (all.Contains("mouse") || all.Contains("鼠标")) return Icons.Mouse;
        if (all.Contains("keyboard") || all.Contains("键盘")) return Icons.Keyboard;
        if (cls == "HIDClass") return Icons.Devices;
        return Icons.Usb;
    }

    static void ApplyHub(DeviceNode hub, string path, bool showEmpty)
    {
        hub.IsHub = true;
        hub.IsExpanded = true;
        hub.Icon = Icons.Hub;
        using var h = UsbHub.Open(path);
        if (h == null) { hub.DetailParts.Add(Lang.T("无法读取端口信息")); return; }
        int count = UsbHub.GetPortCount(h);
        if (count <= 0) return;

        var ports = new Dictionary<int, PortInfo>();
        for (int p = 1; p <= count; p++) ports[p] = UsbHub.GetPort(h, p);

        foreach (var child in hub.Children)
        {
            if (child.Port == 0 || !ports.TryGetValue(child.Port, out var info)) continue;
            ApplyPort(child, info);
        }

        int used = ports.Values.Count(p => p.Connected);
        // 一个物理 USB3 口在系统里是两个端口（USB2 + USB3 伴随口），只统计成一个
        var physical = ports.Values.Where(p => p.UserConnectable)
            .Where(p => !(p.CompanionPort > 0 && p.CompanionPort < p.Port && ports.ContainsKey(p.CompanionPort)))
            .ToList();
        int connectable = physical.Count;
        hub.DetailParts.Add(connectable > 0 ? Lang.T("{0} 个端口在用 / {1} 个可插的口", used, connectable) : Lang.T("{0} 个端口在用 / 共 {1} 个", used, count));
        hub.Props.Add(new(Lang.T("端口数"), Lang.T("{0}（其中 {1} 个是外部可插的物理口）", count, connectable)));

        if (showEmpty)
        {
            foreach (var p in ports.Values.OrderBy(p => p.Port))
            {
                if (p.Connected || !p.UserConnectable) continue;
                if (p.CompanionPort > 0 && ports.TryGetValue(p.CompanionPort, out var comp))
                {
                    if (comp.Connected) continue;          // 伴随口已经插了设备
                    if (p.CompanionPort < p.Port) continue; // 两个都空，只显示一次
                }
                var ph = new DeviceNode
                {
                    Key = $"{hub.Key}#port{p.Port}",
                    Name = Lang.T("端口 {0}（空闲）", p.CompanionPort > 0 ? $"{p.Port}/{p.CompanionPort}" : $"{p.Port}"),
                    Icon = Icons.Usb,
                    IsPlaceholder = true,
                    Parent = hub,
                    Port = p.Port,
                };
                if (p.TypeC) ph.DetailParts.Add("Type-C");
                ph.Props.Add(new(Lang.T("状态"), Lang.T("没有设备")));
                hub.Children.Add(ph);
            }
        }

        var sorted = hub.Children.OrderBy(c => c.Port == 0 ? int.MaxValue : c.Port).ToList();
        hub.Children.Clear();
        foreach (var c in sorted) hub.Children.Add(c);
    }

    static void ApplyPort(DeviceNode n, PortInfo p)
    {
        n.SpeedText = UsbHub.SpeedText(p.Speed, p.SuperSpeedPlus);
        n.DetailParts.Add(Lang.T("端口 {0}", p.Port) + (p.TypeC ? " · Type-C" : ""));
        n.Props.Add(new(Lang.T("连接速度"), UsbHub.SpeedText(p.Speed, p.SuperSpeedPlus)));
        n.Props.Add(new(Lang.T("端口"), p.TypeC ? $"{p.Port} (Type-C)" : p.Port.ToString()));
        if (p.BcdUsb != 0) n.Props.Add(new(Lang.T("设备 USB 版本"), $"USB {p.BcdUsb >> 8}.{(p.BcdUsb >> 4) & 0xF}"));

        double bestPeriod = double.MaxValue;
        foreach (var e in p.Endpoints)
        {
            n.Endpoints.Add(UsbHub.DescribeEndpoint(e, p.Speed));
            if (e.TransferType == 3 && e.IsIn) bestPeriod = Math.Min(bestPeriod, e.PeriodUs(p.Speed));
        }
        if (bestPeriod < double.MaxValue && !p.IsHub)
        {
            double hz = 1_000_000 / bestPeriod;
            n.PollHz = hz;
            n.Props.Add(new(Lang.T("最快轮询"), Lang.T("{0}，即每秒最多 {1} 次上报（理论最低延迟）", UsbHub.FormatPeriod(bestPeriod), hz.ToString("0"))));
        }
    }

    /// <summary>不在 USB 树里的输入设备（蓝牙、笔记本内置键盘触摸板、远程桌面虚拟设备等）。</summary>
    static void AddOtherInputs(EnumResult res)
    {
        DeviceNode? group = null;
        foreach (var h in RawInput.ListDevices())
        {
            var inst = RawInput.GetInstanceId(h);
            if (inst == null || res.ById.ContainsKey(inst)) continue;
            if (Cm.CM_Locate_DevNodeW(out uint dn, inst, 0) != Cm.CR_SUCCESS) continue;

            uint anc = dn;
            string ancId = inst;
            while (ancId.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) ||
                   ancId.StartsWith(@"BTHLEDEVICE\", StringComparison.OrdinalIgnoreCase))
            {
                if (Cm.CM_Get_Parent(out uint p, anc, 0) != Cm.CR_SUCCESS) break;
                anc = p;
                ancId = Cm.GetDeviceId(anc);
            }

            if (group == null)
            {
                group = new DeviceNode { Key = "__other__", Name = Lang.T("其他输入设备"), Icon = Icons.Devices, IsExpanded = true };
                group.DetailParts.Add(Lang.T("蓝牙 / 笔记本内置 / 虚拟设备，不占 USB 口"));
                group.Props.Add(new(Lang.T("说明"), Lang.T("这些设备通过 Raw Input 能收到输入，但不挂在 USB 控制器下面。")));
                res.Roots.Add(group);
                res.ById[group.Key] = group;
            }

            if (!res.ById.TryGetValue(ancId, out var parentNode))
            {
                parentNode = Build(anc, ancId, false);
                if (ancId.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)) { parentNode.Icon = Icons.Bluetooth; parentNode.DetailParts.Insert(0, Lang.T("蓝牙")); }
                parentNode.Parent = group;
                parentNode.IsExpanded = true;
                group.Children.Add(parentNode);
                res.ById[ancId] = parentNode;
                if (ancId.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase)) parentNode.BluetoothDevNode = anc;
                MarkDevice(res, parentNode, $"OTHER|{parentNode.RawName}");
            }
            if (ReferenceEquals(parentNode, group)) continue;

            var leaf = Build(dn, inst, false);
            leaf.Parent = parentNode;
            parentNode.Children.Add(leaf);
            res.ById[inst] = leaf;
        }
    }

    static void MapRawInput(EnumResult res)
    {
        foreach (var h in RawInput.ListDevices())
        {
            var inst = RawInput.GetInstanceId(h);
            if (inst != null && res.ById.TryGetValue(inst, out var node)) res.ByRawHandle[h] = node;
        }
    }

    static void Finish(DeviceNode n) => n.Detail = string.Join(" · ", n.DetailParts);

    static void FinishPlaceholders(DeviceNode n)
    {
        if (n.IsPlaceholder) Finish(n);
        foreach (var c in n.Children) FinishPlaceholders(c);
    }
}
