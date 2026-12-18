import CoreAudio
import Foundation
import IOKit
import IOKit.hid
import IOKit.usb

/// 把扫描结果、HID 输入和电量合在一起。所有属性都只在主线程读写。
final class Store: ObservableObject {
    let settings: AppSettings

    @Published private(set) var devices: [Device] = []
    @Published private(set) var others: [Device] = []
    @Published private(set) var updatedAt = Date()
    @Published private(set) var totalRate = 0
    /// 没有「输入监控」权限时收不到键盘输入
    @Published private(set) var inputAllowed = true

    private struct HIDInfo {
        let entryID: UInt64
        let location: UInt32?
        let usage: Int
        let product: String
        /// 蓝牙设备的地址，其他设备为空
        let address: String?
    }
    private var hidInfo: [UnsafeMutableRawPointer: HIDInfo] = [:]
    private var byHID: [UnsafeMutableRawPointer: Device] = [:]
    private var active: [String: Device] = [:]
    let transfer = DiskTransfer()
    private var diskTotals: [UInt64: DiskBytes] = [:]
    private var volumesReadAt: TimeInterval = 0
    private var volumes: [UInt32: [VolumeInfo]] = [:]
    private var diskVolumes: [UInt64: [VolumeInfo]] = [:]
    private var lastRates = ProcessInfo.processInfo.systemUptime
    private var logi: [String: LogiReading] = [:]
    private var bluetooth: [BluetoothDevice] = []
    private var bluetoothOf: [String: BluetoothDevice] = [:]
    private var readingBluetooth = false
    private var lastBluetoothRead = Date.distantPast
    /// 有设备刚降到低电量，参数是通知的内容
    var onLowBattery: (String) -> Void = { _ in }

    private var manager: IOHIDManager?
    private var notifyPort: IONotificationPortRef?
    private var iterators: [io_iterator_t] = []
    private var timers: [Timer] = []
    private var rescan: DispatchWorkItem?
    private var readingLogi = false
    private var lastLogiRead = Date.distantPast

    init(settings: AppSettings) { self.settings = settings }

    var all: [Device] { devices + others }

    private var sorted: [Device] { DeviceOrder.sort(settings.order, all.filter { !$0.isHub }) }

    /// 可以选择要不要显示的实体设备（不含 Hub）
    var selectable: [Device] {
        var seen = Set<String>()
        return sorted.filter { seen.insert($0.prefKey).inserted }
    }
    var sidebarDevices: [Device] { sorted.filter { settings.isShown($0) && !isOfflineDuplicate($0) } }
    var treeDevices: [Device] { DeviceOrder.sortTree(settings.order, devices).filter { $0.isHub || !settings.hideInTree || settings.isShown($0) } }
    var treeOthers: [Device] { DeviceOrder.sort(settings.order, others).filter { !settings.hideInTree || settings.isShown($0) } }

    /// 2.4G 接收器当前离线，且同名蓝牙设备正在连接并显示时，在侧边栏和状态栏弹窗里隐藏离线接收器以免重复。
    private func isOfflineDuplicate(_ device: Device) -> Bool {
        guard device.key.hasPrefix("usb:"), device.battery?.online == false,
              let linked = device.linkedName, !linked.contains(" + ") else { return false }
        return others.contains { other in
            bluetoothOf[other.key] != nil && settings.isShown(other) && Store.sameModelName(linked, other.name)
        }
    }

    /// 判断接收器上报的设备名和蓝牙设备名是不是同一台设备（如 "G913 TKL LIGHTSPEED ..." 与 "G913 TKL"）
    static func sameModelName(_ a: String, _ b: String) -> Bool {
        let x = a.trimmingCharacters(in: .whitespaces).lowercased()
        let y = b.trimmingCharacters(in: .whitespaces).lowercased()
        guard !x.isEmpty, !y.isEmpty else { return false }
        return x == y || x.hasPrefix(y + " ") || y.hasPrefix(x + " ")
    }

    func start() {
        watchUSB()
        watchHID()
        watchAudio()
        refresh()
        addTimer(1.0 / 30) { [weak self] in self?.updateGlow() }
        addTimer(1) { [weak self] in self?.updateRates() }
        addTimer(30) { [weak self] in
            guard let self = self else { return }
            self.applySystemBatteries()
            if Date().timeIntervalSince(self.lastLogiRead) > 120 { self.readLogi() }
            if Date().timeIntervalSince(self.lastBluetoothRead) > 120 { self.readBluetooth() }
        }
    }

    private func addTimer(_ interval: TimeInterval, _ body: @escaping () -> Void) {
        let timer = Timer(timeInterval: interval, repeats: true) { _ in body() }
        RunLoop.main.add(timer, forMode: .common)
        timers.append(timer)
    }

    // MARK: 扫描

    func scheduleRefresh() {
        rescan?.cancel()
        let work = DispatchWorkItem { [weak self] in self?.refresh() }
        rescan = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.6, execute: work)
    }

    func refresh() {
        show(Scanner.scan())
        readLogi()
        readBluetooth()
    }

    func show(_ found: [Device]) {
        var byKey: [String: Device] = [:]
        for device in found { byKey[device.key] = device }

        // 把每个 HID 输入设备对应到 USB 设备；对不上的（内置键盘、蓝牙）单独列一组
        var mapped: [UnsafeMutableRawPointer: Device] = [:]
        var extra: [String: Device] = [:]
        bluetoothOf.removeAll()
        func addExtra(_ key: String, _ name: String, _ kind: DeviceKind, _ prefKey: String) -> Device {
            let device = Device(key: key, name: T(name), vendor: "", prefKey: prefKey, port: 0, speedText: "", isHub: false, depth: 0, kind: kind,
                                props: [Prop(key: T("名称"), value: T(name)), Prop(key: T("说明"), value: T("蓝牙或内置设备，不占 USB 口"))])
            extra[key] = device
            return device
        }
        for (pointer, info) in hidInfo.sorted(by: { $0.value.entryID < $1.value.entryID }) {
            let device: Device
            if let location = info.location, let usb = byKey["usb:\(location)"] {
                device = usb
            } else {
                let key = "hid:\(info.product)"
                device = extra[key] ?? addExtra(key, info.product, .other, "HID|\(info.product)")
                if let address = info.address, let match = bluetooth.first(where: { $0.matches(address: address, name: info.product) }) {
                    bluetoothOf[key] = match
                }
            }
            // 先登记的接口编号小，通常就是设备的主要功能
            if device.kind == .other {
                switch info.usage {
                case kHIDUsage_GD_Mouse: device.kind = .mouse
                case kHIDUsage_GD_Keyboard: device.kind = .keyboard
                case kHIDUsage_GD_GamePad, kHIDUsage_GD_Joystick: device.kind = .game
                default: break
                }
            }
            mapped[pointer] = device
        }
        for (key, match) in bluetoothOf {
            if let device = extra[key], device.kind == .other { device.kind = match.kind }
        }
        // 耳机和音箱不是输入设备，只能从系统的蓝牙列表里知道
        let used = Set(bluetoothOf.values.map(\.key))
        for item in bluetooth where item.kind == .audio && !used.contains(item.key) {
            _ = addExtra(item.key, item.name, .audio, "BT|\(item.name)")
            bluetoothOf[item.key] = item
        }

        byHID = mapped
        active.removeAll()
        for device in mapped.values { Store.markMeasurable(device) }
        devices = found
        others = extra.values.sorted { $0.name < $1.name }
        for device in all {
            device.customName = settings.names[device.nameKey] ?? ""
            device.customIcon = settings.icons[device.nameKey] ?? ""
        }
        applyVolumes()
        volumesReadAt = 0
        updatedAt = Date()
        applyLogi()
        applySystemBatteries()
    }

    /// 拖动后把 key 移到 target 的位置。画面还没来得及更新时，方向会对不上，这次就不动。
    func move(_ key: String, to target: String, down: Bool, inSidebar: Bool) {
        var list = sidebarDevices
        if !inSidebar, let device = all.first(where: { $0.key == key }) {
            let group = treeGroup(device)
            list = (treeDevices + treeOthers).filter { !$0.isHub && treeGroup($0) == group }
        }
        guard let from = list.firstIndex(where: { $0.key == key }), let to = list.firstIndex(where: { $0.key == target }),
              from != to, (to > from) == down else { return }
        list.insert(list.remove(at: from), at: to)
        settings.order = DeviceOrder.remember(settings.order, list)
    }

    /// 主窗口里只有同一组的设备可以互换位置
    func treeGroup(_ device: Device) -> String { device.parent?.key ?? (device.key.hasPrefix("usb:") ? "usb" : "other") }

    /// 同型号的设备共用一个名字
    func rename(_ device: Device, to name: String) {
        for other in all where other.nameKey == device.nameKey { other.customName = name }
        let trimmed = name.trimmingCharacters(in: .whitespaces)
        settings.names[device.nameKey] = trimmed.isEmpty ? nil : trimmed
    }

    /// 同型号的设备共用一个图标
    func setIcon(_ device: Device, to icon: String) {
        for other in all where other.nameKey == device.nameKey { other.customIcon = icon }
        settings.icons[device.nameKey] = icon.isEmpty ? nil : icon
    }

    private func watchUSB() {
        guard let port = IONotificationPortCreate(kIOMainPortDefault) else { return }
        notifyPort = port
        CFRunLoopAddSource(CFRunLoopGetMain(), IONotificationPortGetRunLoopSource(port).takeUnretainedValue(), .defaultMode)
        let context = Unmanaged.passUnretained(self).toOpaque()
        let callback: IOServiceMatchingCallback = { context, iterator in
            Store.drain(iterator)
            guard let context = context else { return }
            Unmanaged<Store>.fromOpaque(context).takeUnretainedValue().scheduleRefresh()
        }
        for type in [kIOFirstMatchNotification, kIOTerminatedNotification] {
            var iterator: io_iterator_t = 0
            if IOServiceAddMatchingNotification(port, type, IOServiceMatching("IOUSBHostDevice"), callback, context, &iterator) == KERN_SUCCESS {
                Store.drain(iterator) // 取空一次，通知才会开始工作
                iterators.append(iterator)
            }
        }
    }

    private static func drain(_ iterator: io_iterator_t) {
        while true {
            let entry = IOIteratorNext(iterator)
            if entry == 0 { return }
            IOObjectRelease(entry)
        }
    }

    /// 蓝牙耳机连上或断开时声卡会变
    private func watchAudio() {
        var address = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices, mScope: kAudioObjectPropertyScopeGlobal,
                                                 mElement: kAudioObjectPropertyElementMain)
        AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &address, .main) { [weak self] _, _ in self?.scheduleRefresh() }
    }

    // MARK: 输入活动

    private func watchHID() {
        if IOHIDCheckAccess(kIOHIDRequestTypeListenEvent) != kIOHIDAccessTypeGranted {
            inputAllowed = IOHIDRequestAccess(kIOHIDRequestTypeListenEvent)
        }
        let manager = IOHIDManagerCreate(kCFAllocatorDefault, IOOptionBits(kIOHIDOptionsTypeNone))
        self.manager = manager
        let usages = [kHIDUsage_GD_Mouse, kHIDUsage_GD_Keyboard, kHIDUsage_GD_Joystick, kHIDUsage_GD_GamePad]
        let matches: [[String: Int]] = usages.map {
            [kIOHIDDeviceUsagePageKey: kHIDPage_GenericDesktop, kIOHIDDeviceUsageKey: $0]
        }
        IOHIDManagerSetDeviceMatchingMultiple(manager, matches as CFArray)

        let context = Unmanaged.passUnretained(self).toOpaque()
        IOHIDManagerRegisterDeviceMatchingCallback(manager, { context, _, _, device in
            guard let context = context else { return }
            Unmanaged<Store>.fromOpaque(context).takeUnretainedValue().hidAdded(device)
        }, context)
        IOHIDManagerRegisterDeviceRemovalCallback(manager, { context, _, _, device in
            guard let context = context else { return }
            Unmanaged<Store>.fromOpaque(context).takeUnretainedValue().hidRemoved(device)
        }, context)
        // 只数报文个数，不看内容
        IOHIDManagerRegisterInputReportCallback(manager, { context, _, sender, _, _, _, length in
            guard let context = context, let sender = sender else { return }
            Unmanaged<Store>.fromOpaque(context).takeUnretainedValue().hit(sender, bytes: Int(length))
        }, context)
        IOHIDManagerScheduleWithRunLoop(manager, CFRunLoopGetMain(), CFRunLoopMode.commonModes.rawValue)
        if IOHIDManagerOpen(manager, IOOptionBits(kIOHIDOptionsTypeNone)) != kIOReturnSuccess { inputAllowed = false }
    }

    private func hidAdded(_ device: IOHIDDevice) {
        func number(_ key: String) -> NSNumber? { IOHIDDeviceGetProperty(device, key as CFString) as? NSNumber }
        func text(_ key: String) -> String? { IOHIDDeviceGetProperty(device, key as CFString) as? String }
        var entryID: UInt64 = 0
        IORegistryEntryGetRegistryEntryID(IOHIDDeviceGetService(device), &entryID)
        hidInfo[Unmanaged.passUnretained(device).toOpaque()] = HIDInfo(
            entryID: entryID,
            location: text(kIOHIDTransportKey) == "USB" ? number(kIOHIDLocationIDKey)?.uint32Value : nil,
            usage: number(kIOHIDPrimaryUsageKey)?.intValue ?? 0,
            product: text(kIOHIDProductKey) ?? "输入设备",
            address: text(kIOHIDTransportKey)?.hasPrefix("Bluetooth") == true
                ? BluetoothDevice.hidAddress(deviceAddress: text("DeviceAddress"), serialNumber: text(kIOHIDSerialNumberKey))
                : nil)
        scheduleRefresh()
    }

    private func hidRemoved(_ device: IOHIDDevice) {
        let pointer = Unmanaged.passUnretained(device).toOpaque()
        hidInfo[pointer] = nil
        byHID[pointer] = nil
        scheduleRefresh()
    }

    private func hit(_ sender: UnsafeMutableRawPointer, bytes: Int) {
        guard let source = byHID[sender] else { return }
        let now = ProcessInfo.processInfo.systemUptime
        var next: Device? = source
        while let device = next {
            device.lastHit = now
            device.windowCount += 1
            device.windowBytes += bytes
            active[device.key] = device
            next = device.parent
        }
        // 休眠的设备突然有输入，说明刚醒，马上重读电量。一直读不到的隔久一点再试。
        if source.canReadBattery, source.battery?.online != true, Date().timeIntervalSince(lastLogiRead) > (source.battery == nil ? 30 : 3) { readLogi() }
    }

    private func updateGlow() {
        guard !active.isEmpty else { return }
        let now = ProcessInfo.processInfo.systemUptime
        for (key, device) in active {
            let level = max(0, 1 - (now - device.lastHit) / 0.45)
            device.glow = level * level
            if level == 0 { active[key] = nil }
        }
    }

    private static func markMeasurable(_ device: Device) {
        var next: Device? = device
        while let current = next, !current.measurable {
            current.measurable = true
            next = current.parent
        }
    }

    /// 读 U 盘和移动硬盘的读写量，累加到上级集线器
    private func sampleDisks() {
        let now = ProcessInfo.processInfo.systemUptime
        let seconds = max(0.1, now - lastRates)
        let disks = Scanner.disks()
        var changes: [DiskSample] = []
        for disk in disks {
            guard let old = diskTotals[disk.id] else { continue }
            changes.append(DiskSample(id: disk.id, model: disk.model, read: max(0, disk.bytes.read - old.read), written: max(0, disk.bytes.written - old.written),
                                      volumes: diskVolumes[disk.id] ?? []))
        }
        diskTotals = Dictionary(uniqueKeysWithValues: disks.map { ($0.id, $0.bytes) })
        for device in devices where device.readRate != 0 || device.writeRate != 0 {
            device.readRate = 0
            device.writeRate = 0
        }
        for disk in disks {
            guard let location = disk.location, let device = devices.first(where: { $0.key == "usb:\(location)" }) else { continue }
            Store.markMeasurable(device)
            guard let change = changes.first(where: { $0.id == disk.id }), change.read + change.written > 0 else { continue }
            let read = change.read, written = change.written
            device.readRate += Double(read) / seconds // 一个读卡器可能有几个盘
            device.writeRate += Double(written) / seconds
            var next: Device? = device
            while let current = next {
                current.windowBytes += read + written
                current.lastHit = now
                active[current.key] = current
                next = current.parent
            }
        }
        if now - volumesReadAt > 5 {
            volumesReadAt = now
            diskVolumes = Scanner.volumes()
            volumes.removeAll()
            for disk in disks { if let location = disk.location { volumes[location, default: []] += diskVolumes[disk.id] ?? [] } }
            applyVolumes()
        }
        transfer.update(changes, seconds: seconds)
    }

    private func applyVolumes() {
        for device in devices {
            let found = volumes.first { device.key == "usb:\($0.key)" }?.value ?? []
            if device.volumes != found { device.volumes = found }
        }
    }

    func splitItems(of hub: Device) -> [Device] { hub.isHub ? devices.filter { $0.parent === hub } : [] }

    private func updateSplit(_ hub: Device) {
        let items = splitItems(of: hub)
        guard !items.isEmpty else { return }
        let sum = items.reduce(0) { $0 + $1.averageBytes }
        for item in items {
            item.share = sum > 0 ? item.averageBytes / sum : 0
            if !item.measurable {
                item.shareText = item.isHub && splitItems(of: item).isEmpty ? T("没有设备") : T("测不到")
            } else if sum > 0 {
                item.shareText = String(format: "%.0f%% · ", item.share * 100) + Device.format(item.averageBytes)
            } else {
                item.shareText = "0 B/s"
            }
        }
        var summary = sum > 0 ? T("合计 {0}", Device.format(sum)) : T("现在没有流量")
        if sum > 0 && hub.linkBits > 0 {
            let used = sum * 8 / hub.linkBits * 100
            summary = T("合计 {0}，占上行 {1} 的 {2}", Device.format(sum), hub.speedText, used < 0.1 ? T("不到 0.1%") : String(format: "%.1f%%", used))
        }
        hub.splitSummary = summary
    }

    private func updateRates() {
        sampleDisks()
        let now = ProcessInfo.processInfo.systemUptime
        let seconds = max(0.1, now - lastRates)
        lastRates = now
        var sum = 0
        for device in all {
            let count = device.windowCount
            device.windowCount = 0
            if device.rate != count { device.rate = count }
            let speed = Double(device.windowBytes) / seconds
            device.windowBytes = 0
            device.averageBytes = speed < 1 && device.averageBytes < 1 ? 0 : (device.averageBytes + speed) / 2
            if device.bytesPerSecond != speed { device.bytesPerSecond = speed }
            if count > 0 { device.total += count }
            if !device.isHub { sum += count }
        }
        for device in devices where device.isHub { updateSplit(device) }
        if totalRate != sum { totalRate = sum }
    }

    // MARK: 电量

    private func applySystemBatteries() {
        let levels = Scanner.systemBatteries()
        for device in all {
            if let percent = levels[device.name] ?? bluetoothOf[device.key]?.percent {
                device.battery = Battery(percent: percent, parts: levels[device.name] == nil ? bluetoothOf[device.key]?.parts : nil)
            }
        }
        remindLowBattery()
    }

    private func readBluetooth() {
        guard !readingBluetooth else { return }
        readingBluetooth = true
        lastBluetoothRead = Date()
        Thread.detachNewThread { [weak self] in
            let found = BluetoothDevice.readConnected()
            DispatchQueue.main.async {
                self?.readingBluetooth = false
                self?.apply(found)
            }
        }
    }

    func apply(_ found: [BluetoothDevice]) {
        guard found != bluetooth else { return }
        bluetooth = found
        show(devices)
    }

    func setLowBattery(_ percent: Int) {
        settings.lowBattery = min(max(percent, AppSettings.lowBatteryRange.lowerBound), AppSettings.lowBatteryRange.upperBound)
        remindLowBattery()
    }

    /// 每个设备只提醒一次，充过电以后再变低才会重新提醒。几个设备同时变低时合成一条。
    func remindLowBattery() {
        var lines: [String] = []
        for device in all {
            guard let battery = device.battery, battery.online, let percent = battery.percent else { continue }
            if battery.isLow(at: settings.lowBattery) {
                guard settings.lowBatteryAlert, settings.lowBatteryAlerted.insert(device.nameKey).inserted else { continue }
                lines.append(T("{0}：{1}%", device.shortName, percent))
            } else if battery.charging || percent >= settings.lowBattery + 5 {
                // 高出 5% 才算充过电，免得电量在界线上来回跳时反复弹
                settings.lowBatteryAlerted.remove(device.nameKey)
            }
        }
        if !lines.isEmpty { onLowBattery(lines.joined(separator: "\n")) }
    }

    private func readLogi() {
        guard !readingLogi else { return }
        readingLogi = true
        lastLogiRead = Date()
        Thread.detachNewThread { [weak self] in
            let readings = HidPP.readAll() + VendorBattery.readAll()
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.readingLogi = false
                let old = self.logi
                self.logi.removeAll()
                for item in readings {
                    var reading = item
                    let key = "\(item.deviceKey)|\(item.index)"
                    // 休眠时读不到电量：保留上次的名字和读数
                    if !item.battery.online, let last = old[key] {
                        reading = last
                        reading.battery.online = false
                        reading.battery.charging = false
                    }
                    self.logi[key] = reading
                }
                self.applyLogi()
            }
        }
    }

    private func applyLogi() {
        for (deviceKey, group) in Dictionary(grouping: logi.values, by: { $0.deviceKey }) {
            guard let device = all.first(where: { $0.key == deviceKey }) else { continue }
            device.canReadBattery = true
            let sorted = group.sorted { $0.index < $1.index }
            let names = sorted.compactMap(\.name)
            if !names.isEmpty {
                device.linkedName = names.joined(separator: " + ")
            } else if sorted.allSatisfy({ $0.battery.percent == nil && !$0.battery.charging }) {
                continue // 还没读到过电量：先不显示，等它有输入时再读
            }
            // 配了多个设备时，显示在线设备里电量最低的
            let online = sorted.filter { $0.battery.online }
            let lowest = online.min { ($0.battery.percent ?? 101) < ($1.battery.percent ?? 101) }
            device.battery = (lowest ?? sorted.first)?.battery
        }
        if !logi.isEmpty { objectWillChange.send() }
        remindLowBattery()
    }
}
