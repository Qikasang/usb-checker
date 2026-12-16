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
        check("蓝牙地址写法不同也能对上", found[2].matches(address: BluetoothDevice.normalize("aa-bb-cc-00-11-44"), name: "x"))
        check("看不懂的内容当作没有设备", BluetoothDevice.parse(Data("oops".utf8)).isEmpty)
        store.apply(found)
        check("蓝牙耳机出现在列表里，键盘不重复列", Set(store.others.map(\.name)) == ["EDIFIER", "Buds"])
        check("蓝牙耳机有图标和电量", store.others.allSatisfy { $0.kind == .audio && $0.battery?.percent != nil })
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
