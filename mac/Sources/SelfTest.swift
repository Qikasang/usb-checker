import AppKit
import SwiftUI

/// 自检：USB Checker --selftest <文件夹>。用假设备走一遍界面，打印结果并存截图，全部通过时退出码是 0。
/// 用单独的设置，不影响用户自己的。
enum SelfTest {
    private static var failed = 0

    private static func check(_ name: String, _ ok: Bool) {
        print((ok ? "PASS  " : "FAIL  ") + name)
        if !ok { failed += 1 }
    }

    private static func settle(_ seconds: TimeInterval = 0.4) { RunLoop.main.run(until: Date().addingTimeInterval(seconds)) }

    private static func usb(_ key: String, _ name: String, _ kind: DeviceKind, _ parent: Device?) -> Device {
        let device = Device(key: "usb:" + key, name: name, vendor: "", prefKey: "USB|" + name, port: 1, speedText: "480 Mbps", isHub: kind == .hub,
                            depth: parent.map { $0.depth + 1 } ?? 0, kind: kind, props: [])
        device.parent = parent
        return device
    }

    @MainActor static func run(saveTo folder: URL) -> Never {
        let suite = "local.usbchecker.selftest"
        UserDefaults.standard.removePersistentDomain(forName: suite)
        let settings = AppSettings(saved: UserDefaults(suiteName: suite)!)
        settings.language = "zh"
        let store = Store(settings: settings)
        var notices: [String] = []
        store.onLowBattery = { notices.append($0) }
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        NSApp.setActivationPolicy(.regular)
        NSApp.finishLaunching()

        // 设备树：集线器里有三个设备，外面有两个
        let hub = usb("1", "USB Hub", .hub, nil)
        let mouse = usb("11", "Mouse", .mouse, hub), keyboard = usb("12", "Keyboard", .keyboard, hub), disk = usb("13", "Disk", .storage, hub)
        disk.volumes = [VolumeInfo(name: "DISK", total: 64_000_000_000, free: 20_000_000_000)]
        let game = usb("2", "Controller", .game, nil), camera = usb("3", "Camera", .camera, nil)
        store.show([hub, mouse, keyboard, disk, game, camera])
        func tree() -> [String] { store.treeDevices.map(\.name) }
        func sidebar() -> [String] { store.sidebarDevices.map(\.name) }
        check("没排过时保持原来的顺序", tree() == ["USB Hub", "Mouse", "Keyboard", "Disk", "Controller", "Camera"])

        // 蓝牙
        let json = """
        {"SPBluetoothDataType":[{"controller_properties":{"controller_state":"attrib_on"},
        "device_connected":[{"EDIFIER":{"device_address":"AA:BB:CC:00:11:22","device_batteryLevelMain":"60%","device_minorType":"Headset"}},
        {"Buds":{"device_address":"AA:BB:CC:00:11:33","device_batteryLevelLeft":"70%","device_batteryLevelRight":"40%","device_minorType":"Headphones"}},
        {"BT Keyboard":{"device_address":"AA:BB:CC:00:11:44","device_minorType":"Keyboard"}}],
        "device_not_connected":[{"Old":{"device_address":"AA:BB:CC:00:11:55","device_minorType":"Headset"}}]}]}
        """
        let found = BluetoothDevice.parse(Data(json.utf8))
        check("只取已连接的蓝牙设备", found.map(\.name) == ["EDIFIER", "Buds", "BT Keyboard"])
        check("蓝牙设备的类型", found.map(\.kind) == [.audio, .audio, .keyboard])
        check("蓝牙电量，左右耳取低的", found.map(\.percent) == [60, 40, nil])
        check("左右耳分开显示", found[1].parts == [70, 40, nil] && found[0].parts == nil
            && Battery(percent: 40, parts: found[1].parts).text == T("左 {0}%", 70) + "  " + T("右 {0}%", 40))
        check("蓝牙地址写法不同也能对上", found[2].matches(address: BluetoothDevice.normalize("aa-bb-cc-00-11-44"), name: "x"))
        check("BLE 优先用 DeviceAddress 而不是序列号", BluetoothDevice.hidAddress(deviceAddress: "dd-cc-91-90-61-66", serialNumber: "CF3E9D7C91247158") == "DDCC91906166"
            && BluetoothDevice.hidAddress(deviceAddress: nil, serialNumber: "aa-bb-cc-00-11-44") == "AABBCC001144")
        check("看不懂的内容当作没有设备", BluetoothDevice.parse(Data("oops".utf8)).isEmpty)
        store.apply(found)
        check("蓝牙耳机出现在列表里，键盘不重复列", Set(store.others.map(\.name)) == ["EDIFIER", "Buds"])
        check("蓝牙耳机有图标和电量", store.others.allSatisfy { $0.kind == .audio && $0.battery?.percent != nil })
        check("同名设备匹配：完整型号名能对上蓝牙短名",
              Store.sameModelName("G913 TKL LIGHTSPEED Wireless", "G913 TKL")
              && Store.sameModelName("G913 TKL", "G913 TKL")
              && !Store.sameModelName("G913", "G9130"))
        mouse.linkedName = "EDIFIER Wireless"
        mouse.battery = Battery(percent: nil, online: false)
        check("蓝牙在线时侧边栏自动隐藏离线接收器，主窗口保留物理口", !sidebar().contains("Mouse") && tree().contains("Mouse"))
        mouse.battery = Battery(percent: 80, online: true)
        check("切回 2.4G 在线后侧边栏恢复显示接收器", sidebar().contains("Mouse"))
        mouse.linkedName = nil
        mouse.battery = nil
        print("这台电脑上的蓝牙设备：\(BluetoothDevice.readConnected().count) 个")

        // 低电量
        check("电量够时不提醒", notices.isEmpty)
        mouse.battery = Battery(percent: 20)
        keyboard.battery = Battery(percent: 8)
        store.remindLowBattery()
        check("同时变低合成一条", notices == ["Mouse：20%\nKeyboard：8%"])
        store.remindLowBattery()
        check("同一个设备只提醒一次", notices.count == 1)
        check("已提醒的设备会存下来", AppSettings(saved: UserDefaults(suiteName: suite)!).lowBatteryAlerted.count == 2)
        mouse.battery = Battery(percent: 22)
        store.remindLowBattery()
        mouse.battery = Battery(percent: 19)
        store.remindLowBattery()
        check("在界线上来回跳不重复提醒", notices.count == 1)
        mouse.battery = Battery(percent: 30, charging: true)
        store.remindLowBattery()
        mouse.battery = Battery(percent: 15)
        store.remindLowBattery()
        check("充过电再变低会重新提醒", notices.count == 2 && notices.last == "Mouse：15%")
        settings.lowBatteryAlert = false
        store.setLowBattery(45)
        check("关掉提醒后只高亮", notices.count == 2 && store.others.contains { $0.name == "Buds" && settings.isLow($0) })
        store.setLowBattery(90)
        check("百分比最高 50", settings.lowBattery == 50)
        store.setLowBattery(20)
        check("离线和充电时不算低", !Battery(percent: 5, online: false).isLow(at: 20) && !Battery(percent: 5, charging: true).isLow(at: 20))

        // 窗口里拖动
        let window = NSWindow(contentRect: NSRect(x: 40, y: 60, width: 1120, height: 740), styleMask: [.titled], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = NSHostingView(rootView: MainView(store: store, settings: settings, toSidebar: {}))
        window.makeKeyAndOrderFront(nil)
        settle(1)
        snapshot(window, folder, "main")
        check("集线器不能拖，其他每行都能拖", handles(in: window).count == 7)
        drag("Mouse", onto: "Disk", in: window)
        check("主窗口里往下拖", tree() == ["USB Hub", "Keyboard", "Disk", "Mouse", "Controller", "Camera"])
        drag("Mouse", onto: "Keyboard", in: window)
        check("主窗口里往上拖", tree() == ["USB Hub", "Mouse", "Keyboard", "Disk", "Controller", "Camera"])
        drag("Mouse", onto: "Camera", in: window)
        check("拖出集线器时停在本组最后，不会跑到外面", tree() == ["USB Hub", "Keyboard", "Disk", "Mouse", "Controller", "Camera"])
        let before = settings.order
        press("Camera", in: window)
        settle()
        check("单击只选中，不改顺序", settings.order == before)
        snapshot(window, folder, "main-selected")

        let panel = SidebarPanel(store: store, settings: settings, openMain: {}, hide: {})
        panel.showDocked()
        settle(1)
        check("小窗里每行都能拖", handles(in: panel).count == 7)
        let corner = panel.frame.origin
        drag("Camera", onto: sidebar()[0], in: panel)
        check("小窗里拖到最上面", sidebar().first == "Camera")
        check("拖设备时小窗不会跟着动", panel.frame.origin == corner && handles(in: panel).allSatisfy { !$0.mouseDownCanMoveWindow })
        check("按在设备上的确是拖动区域", handles(in: panel).allSatisfy { handle in
            let middle = handle.convert(NSPoint(x: handle.bounds.midX, y: handle.bounds.midY), to: nil)
            return panel.contentView?.hitTest(panel.contentView!.superview!.convert(middle, from: nil)) === handle
        })
        check("主窗口用同一个顺序", tree().suffix(2) == ["Camera", "Controller"])
        check("顺序会存下来", AppSettings(saved: UserDefaults(suiteName: suite)!).order == settings.order)
        snapshot(panel, folder, "sidebar")

        let popover = NSWindow(contentRect: NSRect(x: 100, y: 100, width: 290, height: 420), styleMask: [.titled], backing: .buffered, defer: false)
        popover.isReleasedWhenClosed = false
        popover.appearance = NSAppearance(named: .darkAqua)
        popover.contentView = NSHostingView(rootView: StatusPopoverView(store: store, settings: settings, openMain: {}, openSidebar: {}, toggleLock: {}, quit: {})
            .background(Theme.panel))
        popover.orderFront(nil)
        settle()
        snapshot(popover, folder, "status-popover")
        popover.close()

        for language in ["zh", "en", "ja"] {
            settings.language = language
            let customize = NSWindow(contentRect: NSRect(x: 100, y: 100, width: 320, height: 700), styleMask: [.titled], backing: .buffered, defer: false)
            customize.isReleasedWhenClosed = false
            customize.appearance = NSAppearance(named: .darkAqua)
            customize.contentView = NSHostingView(rootView: CustomizeView(store: store, settings: settings).background(Theme.panel).foregroundColor(Theme.text))
            customize.orderFront(nil)
            settle()
            snapshot(customize, folder, "customize-" + language)
            customize.close()
        }

        settings.language = "zh"
        batteries()
        transfer(store, settings, window, panel, folder)
        icons(store, settings, mouse, window, folder)

        // 登录后自动启动。已经开着的话不动用户的设置。
        if !AutoStart.isOn {
            do {
                try AutoStart.set(true)
                let content = NSDictionary(contentsOf: AutoStart.file)
                check("启动文件指向本程序", (content?["ProgramArguments"] as? [String])?.contains(Bundle.main.bundlePath) == true)
                try? FileManager.default.copyItem(at: AutoStart.file, to: folder.appendingPathComponent("login.plist"))
                try AutoStart.set(false)
                check("关掉后启动文件删除", !AutoStart.isOn)
            } catch { check("登录后自动启动：\(error)", false) }
        }

        UserDefaults.standard.removePersistentDomain(forName: suite)
        print(failed == 0 ? "全部通过" : "\(failed) 项没通过")
        exit(failed == 0 ? 0 : 1)
    }

    // MARK: 电量格式

    private static func batteries() {
        func frame(_ hex: String) -> [UInt8] {
            let digits = Array(hex)
            let bytes = stride(from: 0, to: digits.count, by: 2).compactMap { UInt8(String(digits[$0...($0 + 1)]), radix: 16) }
            return VendorBattery.pad(bytes, 65)
        }
        typealias V = VendorBattery
        func level(_ percent: Int?, _ charging: Bool) -> V.Level? { V.Level(percent: percent, charging: charging) }
        // 前两条是真机应答
        check("迈从 A7X Ultra 电量：74%", V.parseMchoseA7(frame("11F9C8C7EEBFE1FAFCFFF6B5FFB4FF")) == level(74, false))
        check("Compx 键盘电量：100%", V.parseCompxKeyboard(frame("134A0100026401000000000000000000000000C5")) == level(100, false))
        check("Compx 鼠标电量：35%", V.parseCompxMouse(frame("08040000000223000E9400000000000082")) == level(35, false))
        let request = V.razerRequest(0x1F, 0x80)
        check("雷蛇：命令和 OpenRazer 一致", request.count == 91 && Array(request[0..<9]) == [0, 0, 0x1F, 0, 0, 0, 2, 7, 0x80] && request[89] == 0x85)
        var razer = request
        razer[1] = 2
        razer[10] = 204
        razer[89] ^= 204
        check("雷蛇：读到 204/255，别的命令的应答不用", V.parseRazer(razer, 0x80, acceptBusy: false) == 204 && V.parseRazer(razer, 0x84, acceptBusy: false) == nil)
        check("雷蛇：认得 Viper V3 Pro SE", V.razer[0xDE] == 0x1F && V.razer[0xDF] == 0x1F && V.razer[1] == nil)
        check("赛睿鼠标和耳机", V.parseSteelMouse(frame("00928B"), 0x92) == level(50, true) && V.parseArctis1(frame("06120340")) == level(64, false)
            && V.parseNova5(frame("00B003005001")) == level(80, true) && V.parseNova7(frame("00B0000203"), 25) == level(50, false))
        check("海盗船 Void、Glorious", V.parseCorsairVoid(frame("6400CB0001")) == level(75, false) && V.parseGlorious(frame("00A10002020083003C")) == level(60, false))
        var pad = [UInt8](repeating: 0, count: 64)
        pad[0] = 1
        pad[53] = 0x17
        pad[30] = 0x1B
        check("PS5 手柄 75% 正在充电，PS4 手柄充满", V.parseDualSense(pad) == level(75, true) && V.parseDualShock4(pad) == level(100, true))
        check("华硕鼠标：Harpe Ace 80% 在充电，老款 Keris 3 格 = 75%，出错时不用", V.parseAsusMouse(frame("0312070000500000000001"), 5, 1) == level(80, true)
            && V.parseAsusMouse(frame("0012070000030000000000"), 5, 25) == level(75, false) && V.parseAsusMouse(frame("00FFAA0000500000000000"), 5, 1) == nil
            && V.asusMice[0x1ACE] != nil && V.asusMice[0x1847] == nil)
        check("华硕真无线耳机：左 60 右 70 盒 90", V.asusBuds(60, 70, 90, 0)?.percent == 60 && V.asusBuds(60, 70, 90, 0)?.parts == [60, 70, 90] && V.asusBuds(0, 70, 90, 1)?.charging == true)
        let g733 = V.logitechHeadsets[0x0AB5]!
        let g733Level = V.parseLogitechHeadset(frame("11FF080A0F0A03"), g733)
        check("罗技 G733：3850 mV 约 60%，在充电；关机时不显示", g733Level?.percent == 60 && g733Level?.charging == true && g733Level?.approximate == true
            && V.parseLogitechHeadset(frame("11FF080A000001"), g733) == nil)
        check("罗技新接收器：报文格式", Array(V.centurionFrame([0x50, 0x23], [0, 1, 0, 3], exact: true)[0..<8]) == [0x50, 0x23, 5, 0, 0, 1, 0, 3]
            && V.centurionPayload(frame("5023050002110005"), [0x50, 0x23]) == [2, 0x11, 0, 5] && V.parseCenturionBattery([85, 0, 1]) == level(85, true))
        check("华硕键盘：Falchion 看第 11 位，Azoth 看第 6 位", V.parseAsusKeyboard(frame("00120100000008000001005A"), 11) == level(90, true)
            && V.parseAsusKeyboard(frame("00120100000040"), 6) == level(64, false))
        let v3 = frame("4D010010000900003738314000000000000001014B")
        check("迈从新一代（A7 V3 Pro）：75% 在充电", V.parseMchoseV3(v3) == level(75, true) && V.parseMchoseV3(frame("4D01001000090000373899400000000000000101 4B".replacingOccurrences(of: " ", with: ""))) == nil)
        check("飞智：带不带报文号都认", V.parseFlydigi(frame("5AA501000000000000000003"), 20) == level(60, false)
            && V.parseFlydigi(frame("035AA501000000000000000013"), 10) == level(30, true) && V.parseFlydigi(frame("5AA502000000000000000003"), 20) == nil)
        check("HyperX Cloud Flight：4200 mV 在充电", V.parseCloudFlight(frame("21FF051068")) == level(nil, true) && (V.parseCloudFlight(frame("21FF050F3C"))?.percent ?? 0) > 0)
        let shortMsg = HidPP.buildMessage([0x01, 0x00, 0x1B, 0x00, 0x00, 0x5A], longOnly: false)
        let bleMsg = HidPP.buildMessage([0xFF, 0x00, 0x1B, 0x00, 0x00, 0x5A], longOnly: true)
        check("罗技报文：USB 用短报文，BLE 强制长报文", shortMsg.count == 7 && shortMsg[0] == 0x10 && bleMsg.count == 20 && bleMsg[0] == 0x11 && bleMsg[1] == 0xFF)
        let stripped = [UInt8](repeating: 0, count: 19)
        check("罗技报文过滤：忽略普通键盘报文，缺失报文号时自动补回",
              HidPP.normalizeReport([0x01, 0, 0, 4, 0, 0, 0, 0], reportID: 1) == nil
              && HidPP.normalizeReport([0x11, 0xFF, 0, 0x1B, 4, 2, 0x5A], reportID: 0x11)?.first == 0x11
              && HidPP.normalizeReport([0xFF] + stripped.dropFirst(), reportID: 0x11)?.count == 20)
        check("罗技电量解析：统一/旧式/电压三种协议",
              HidPP.parseBattery(feature: 0x1004, reply: [75, 0, 1] + [UInt8](repeating: 0, count: 13)) == Battery(percent: 75, charging: true)
              && HidPP.parseBattery(feature: 0x1000, reply: [85, 70, 0] + [UInt8](repeating: 0, count: 13)) == Battery(percent: 85, charging: false)
              && HidPP.parseBattery(feature: 0x1001, reply: [0x0F, 0xA0, 0x00] + [UInt8](repeating: 0, count: 13)).approximate)
        print("这台电脑上能读电量的 USB 设备：\(V.readAll().count) 个")
    }

    // MARK: 硬盘传输

    @MainActor private static func transfer(_ store: Store, _ settings: AppSettings, _ window: NSWindow, _ panel: SidebarPanel, _ folder: URL) {
        let mb = 1_048_576
        let ssd = [VolumeInfo(name: "成片", total: 2_000_000_000_000, free: 600_000_000_000)]
        func disk(_ id: UInt64, _ name: String, _ read: Int, _ written: Int, _ volumes: [VolumeInfo]? = nil) -> DiskSample {
            DiskSample(id: id, model: "型号", read: read * mb, written: written * mb, volumes: volumes ?? [VolumeInfo(name: name, total: 1_000_000_000_000, free: 500_000_000_000)])
        }
        let t = store.transfer
        for _ in 0..<5 { t.update([disk(1, "系统", 2, 3), disk(2, "素材 1", 120, 0), disk(3, "素材 2", 80, 0), disk(4, "", 1, 200, ssd)], seconds: 1) }
        check("硬盘传输：两块盘同时写进一块", t.state.copying && t.state.sources.map(\.name) == ["素材 1", "素材 2"] && t.state.destinations.map(\.name) == ["成片"])
        check("硬盘传输：速度和写满时间", t.state.destinations.first?.rateText == "写 200.0 MB/s" && t.state.destinations.first?.totalText.hasSuffix("约 47 分钟写满") == true)
        for language in ["en", "ja", "zh"] {
            settings.language = language
            t.update([disk(1, "系统", 2, 3), disk(2, "素材 1", 120, 0), disk(3, "素材 2", 80, 0), disk(4, "", 1, 200, ssd)], seconds: 1)
            settle(0.6)
            snapshot(window, folder, "transfer-" + language)
            snapshot(panel, folder, "sidebar-transfer-" + language)
        }
        for _ in 0..<12 { t.update([disk(1, "系统", 0, 1), disk(4, "", 0, 0, ssd)], seconds: 1) }
        check("硬盘传输：拷完几秒后恢复空闲", !t.state.copying && !t.state.active)
        for _ in 0..<5 { t.update([disk(1, "系统", 1, 0), disk(4, "", 0, 100, ssd)], seconds: 1) }
        check("硬盘传输：没有盘在读时写明是其他来源", t.state.sources.map(\.name) == ["其他来源"] && !t.state.copying)

        let disks = Scanner.disks(), volumes = Scanner.volumes()
        print("这台电脑上的硬盘：" + disks.map { "\($0.model)（\((volumes[$0.id] ?? []).map(\.name).joined(separator: "，"))）" }.joined(separator: "；"))
        check("能看到真实硬盘的读写，分区能对上硬盘", disks.contains { $0.bytes.read > 0 && volumes[$0.id]?.isEmpty == false })
    }

    // MARK: 图标

    @MainActor private static func icons(_ store: Store, _ settings: AppSettings, _ device: Device, _ window: NSWindow, _ folder: URL) {
        let missing = CustomIcon.choices.filter { NSImage(systemSymbolName: $0.symbol, accessibilityDescription: nil) == nil }.map(\.symbol)
        check("每个可选图标系统里都有" + missing.joined(separator: "，"), missing.isEmpty)
        store.setIcon(device, to: "heart")
        store.show(store.devices)
        check("换了图标后重新扫描还在，设备类型不变", device.symbol == "heart.fill" && device.kind == .mouse && settings.icons.count == 1)
        check("自己的图片能存能读", CustomIcon.encode(folder.appendingPathComponent("main.png")).map { icon in
            store.setIcon(device, to: icon)
            return (device.picture?.size.width ?? 999) <= 96
        } == true)
        press("Mouse", in: window)
        settle()
        snapshot(window, folder, "icon")
        check("打不开的文件不会用", CustomIcon.encode(folder.appendingPathComponent("none.png")) == nil && CustomIcon.decode("png:坏的") == nil)
        let picker = NSWindow(contentRect: NSRect(x: 100, y: 100, width: 290, height: 260), styleMask: [.titled], backing: .buffered, defer: false)
        picker.isReleasedWhenClosed = false
        picker.appearance = NSAppearance(named: .darkAqua)
        picker.contentView = NSHostingView(rootView: IconPicker(device: device, choose: { _ in }).background(Theme.panel).foregroundColor(Theme.text))
        picker.orderFront(nil)
        settle()
        snapshot(picker, folder, "icons")
        picker.close()
        store.setIcon(device, to: "")
        check("恢复原图标", device.symbol == DeviceKind.mouse.symbol && device.picture == nil && settings.icons.isEmpty)
    }

    // MARK: 模拟鼠标

    @MainActor private static func handles(in window: NSWindow) -> [DragHandle.HandleView] {
        func find(_ view: NSView) -> [DragHandle.HandleView] { (view as? DragHandle.HandleView).map { [$0] } ?? view.subviews.flatMap(find) }
        return window.contentView.map(find) ?? []
    }

    @MainActor private static func handle(_ name: String, in window: NSWindow) -> DragHandle.HandleView? {
        handles(in: window).first { $0.row.key.hasSuffix(name) || names[$0.row.key] == name }
    }
    private static let names = ["usb:11": "Mouse", "usb:12": "Keyboard", "usb:13": "Disk", "usb:2": "Controller", "usb:3": "Camera",
                                "bt:AABBCC001122": "EDIFIER", "bt:AABBCC001133": "Buds"]

    @MainActor private static func event(_ type: NSEvent.EventType, _ point: NSPoint, _ window: NSWindow) -> NSEvent {
        NSEvent.mouseEvent(with: type, location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                           windowNumber: window.windowNumber, context: nil, eventNumber: 0, clickCount: 1, pressure: 1)!
    }

    @MainActor private static func middle(_ view: NSView) -> NSPoint { view.convert(NSPoint(x: view.bounds.midX, y: view.bounds.midY), to: nil) }

    @MainActor private static func press(_ name: String, in window: NSWindow) {
        guard let view = handle(name, in: window) else { return check("找不到 " + name, false) }
        view.mouseDown(with: event(.leftMouseDown, middle(view), window))
        view.mouseUp(with: event(.leftMouseUp, middle(view), window))
    }

    /// 分 30 步从一行拖到另一行的中间，中途不停下来等画面更新，模拟拖得很快的情况
    @MainActor private static func drag(_ name: String, onto target: String, in window: NSWindow) {
        guard let view = handle(name, in: window), let other = handle(target, in: window) else { return check("找不到 \(name) 或 \(target)", false) }
        let from = middle(view), to = middle(other)
        view.mouseDown(with: event(.leftMouseDown, from, window))
        for step in 1...30 {
            let y = from.y + (to.y - from.y) * CGFloat(step) / 30
            view.mouseDragged(with: event(.leftMouseDragged, NSPoint(x: from.x, y: y), window))
            if step % 3 == 0 { settle(0.03) }
        }
        settle(0.1)
        view.mouseDragged(with: event(.leftMouseDragged, to, window))
        view.mouseUp(with: event(.leftMouseUp, to, window))
        settle()
    }

    @MainActor private static func snapshot(_ window: NSWindow, _ folder: URL, _ name: String) {
        guard let view = window.contentView, let image = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return }
        view.cacheDisplay(in: view.bounds, to: image)
        try? image.representation(using: .png, properties: [:])?.write(to: folder.appendingPathComponent(name + ".png"))
    }
}
