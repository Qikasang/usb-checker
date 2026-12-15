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
    }
    private var hidInfo: [UnsafeMutableRawPointer: HIDInfo] = [:]
    private var byHID: [UnsafeMutableRawPointer: Device] = [:]
    private var active: [String: Device] = [:]
    private var diskTotals: [UInt32: DiskBytes] = [:]
    private var volumesReadAt: TimeInterval = 0
    private var volumes: [UInt32: [VolumeInfo]] = [:]
    private var lastRates = ProcessInfo.processInfo.systemUptime
    private var logi: [String: LogiReading] = [:]

    private var manager: IOHIDManager?
    private var notifyPort: IONotificationPortRef?
    private var iterators: [io_iterator_t] = []
    private var timers: [Timer] = []
    private var rescan: DispatchWorkItem?
    private var readingLogi = false
    private var lastLogiRead = Date.distantPast

    init(settings: AppSettings) { self.settings = settings }

    var all: [Device] { devices + others }

    /// 可以选择要不要显示的实体设备（不含 Hub）
    var selectable: [Device] {
        var seen = Set<String>()
        return all.filter { !$0.isHub && seen.insert($0.prefKey).inserted }
    }
    var sidebarDevices: [Device] { all.filter { !$0.isHub && settings.isShown($0) } }
    var treeDevices: [Device] { devices.filter { $0.isHub || !settings.hideInTree || settings.isShown($0) } }
    var treeOthers: [Device] { others.filter { !settings.hideInTree || settings.isShown($0) } }

    func start() {
        watchUSB()
        watchHID()
        refresh()
        addTimer(1.0 / 30) { [weak self] in self?.updateGlow() }
        addTimer(1) { [weak self] in self?.updateRates() }
        addTimer(30) { [weak self] in
            guard let self = self else { return }
            self.applySystemBatteries()
            if Date().timeIntervalSince(self.lastLogiRead) > 120 { self.readLogi() }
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
        let found = Scanner.scan()
        var byKey: [String: Device] = [:]
        for device in found { byKey[device.key] = device }

        // 把每个 HID 输入设备对应到 USB 设备；对不上的（内置键盘、蓝牙）单独列一组
        var mapped: [UnsafeMutableRawPointer: Device] = [:]
        var extra: [String: Device] = [:]
        for (pointer, info) in hidInfo.sorted(by: { $0.value.entryID < $1.value.entryID }) {
            let device: Device
            if let location = info.location, let usb = byKey["usb:\(location)"] {
                device = usb
            } else {
                let key = "hid:\(info.product)"
                if let known = extra[key] {
                    device = known
                } else {
                    device = Device(key: key, name: T(info.product), vendor: "", prefKey: "HID|\(info.product)", port: 0, speedText: "",
                                    isHub: false, depth: 0, kind: .other,
                                    props: [Prop(key: T("名称"), value: T(info.product)), Prop(key: T("说明"), value: T("蓝牙或内置设备，不占 USB 口"))])
                    extra[key] = device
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

        byHID = mapped
        active.removeAll()
        for device in mapped.values { Store.markMeasurable(device) }
        devices = found
        others = extra.values.sorted { $0.name < $1.name }
        for device in all { device.customName = settings.names[device.nameKey] ?? "" }
        applyVolumes()
        volumesReadAt = 0
        updatedAt = Date()
        applyLogi()
        applySystemBatteries()
        readLogi()
    }

    /// 同型号的设备共用一个名字
    func rename(_ device: Device, to name: String) {
        for other in all where other.nameKey == device.nameKey { other.customName = name }
        let trimmed = name.trimmingCharacters(in: .whitespaces)
        settings.names[device.nameKey] = trimmed.isEmpty ? nil : trimmed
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
            product: text(kIOHIDProductKey) ?? "输入设备")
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
        // 休眠的罗技设备突然有输入，说明刚醒，马上重读电量
        if source.battery?.online == false, Date().timeIntervalSince(lastLogiRead) > 3 { readLogi() }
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
        let totals = Scanner.diskBytes()
        for device in devices where device.readRate != 0 || device.writeRate != 0 {
            device.readRate = 0
            device.writeRate = 0
        }
        for (location, total) in totals {
            guard let device = devices.first(where: { $0.key == "usb:\(location)" }) else { continue }
            Store.markMeasurable(device)
            guard let old = diskTotals[location] else { continue }
            let read = max(0, total.read - old.read), written = max(0, total.written - old.written)
            guard read + written > 0 else { continue }
            let seconds = max(0.1, now - lastRates)
            device.readRate = Double(read) / seconds
            device.writeRate = Double(written) / seconds
            var next: Device? = device
            while let current = next {
                current.windowBytes += read + written
                current.lastHit = now
                active[current.key] = current
                next = current.parent
            }
        }
        diskTotals = totals
        if now - volumesReadAt > 5 {
            volumesReadAt = now
            volumes = totals.isEmpty ? [:] : Scanner.volumes()
            applyVolumes()
        }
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
            if let percent = levels[device.name] { device.battery = Battery(percent: percent) }
        }
    }

    private func readLogi() {
        guard !readingLogi else { return }
        readingLogi = true
        lastLogiRead = Date()
        Thread.detachNewThread { [weak self] in
            let readings = HidPP.readAll()
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.readingLogi = false
                let old = self.logi
                self.logi.removeAll()
                for item in readings {
                    var reading = item
                    let key = "\(item.location)|\(item.index)"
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
        for (location, group) in Dictionary(grouping: logi.values, by: { $0.location }) {
            guard let device = devices.first(where: { $0.key == "usb:\(location)" }) else { continue }
            let sorted = group.sorted { $0.index < $1.index }
            device.linkedName = sorted.map { $0.name }.joined(separator: " + ")
            // 配了多个设备时，显示在线设备里电量最低的
            let online = sorted.filter { $0.battery.online }
            let lowest = online.min { ($0.battery.percent ?? 101) < ($1.battery.percent ?? 101) }
            device.battery = (lowest ?? sorted.first)?.battery
        }
    }
}
