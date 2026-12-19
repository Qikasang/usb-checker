import AppKit
import SwiftUI

enum DeviceKind {
    case mouse, keyboard, game, audio, storage, camera, bluetooth, wireless, printer, hub, other

    /// 与 Windows 版一致：名称像无线接收器的设备用无线图标，不按第一个 HID 接口判成键盘/鼠标
    static func receiver(named name: String) -> DeviceKind? {
        let name = name.lowercased()
        let words = ["receiver", "接收器", "dongle", "unifying", "bolt"]
        return words.contains(where: name.contains) ? .wireless : nil
    }

    var symbol: String {
        switch self {
        case .mouse: return "computermouse"
        case .keyboard: return "keyboard"
        case .game: return "gamecontroller"
        case .audio: return "headphones"
        case .storage: return "externaldrive"
        case .camera: return "camera"
        case .bluetooth: return "dot.radiowaves.left.and.right"
        case .wireless: return "wifi"
        case .printer: return "printer"
        case .hub: return "point.3.connected.trianglepath.dotted"
        case .other: return "cable.connector"
        }
    }

    var color: Color {
        switch self {
        case .mouse, .bluetooth: return Color(hex: 0x5AB0FF)
        case .keyboard: return Color(hex: 0xB18CFF)
        case .audio: return Color(hex: 0xFF8FB8)
        case .storage: return Color(hex: 0x5BD68A)
        case .camera, .game: return Color(hex: 0xFFB05C)
        case .printer, .wireless: return Color(hex: 0x4FD1C5)
        case .hub, .other: return Color(hex: 0x9AA4B8)
        }
    }
}

struct Prop: Identifiable {
    let key: String
    let value: String
    var id: String { key }
}

struct DiskBytes {
    var read = 0
    var written = 0
}

/// 一个分区的容量
struct VolumeInfo: Equatable, Identifiable {
    let name: String
    let total: Int
    let free: Int
    var id: String { name }
    var usedShare: Double { total > 0 ? 1 - Double(free) / Double(total) : 0 }
    var isLow: Bool { total > 0 && Double(free) < Double(total) * 0.1 }
    var freeText: String { T("剩 {0}", VolumeInfo.size(free)) }
    var text: String { T("剩 {0} / 共 {1}", VolumeInfo.size(free), VolumeInfo.size(total)) }

    static func size(_ bytes: Int) -> String { ByteCountFormatter.string(fromByteCount: Int64(bytes), countStyle: .file) }
}

struct Battery: Equatable {
    var percent: Int?
    var charging = false
    var approximate = false
    var online = true
    /// 真无线耳机：左耳、右耳、充电盒，0 或空 = 没读到
    var parts: [Int?]? = nil

    var text: String {
        guard online else {
            if let percent = percent { return T("上次 {0}%", percent) }
            return T("离线")
        }
        if let parts = parts, parts.contains(where: { ($0 ?? 0) > 0 }) {
            let labels = ["左 {0}%", "右 {0}%", "盒 {0}%"]
            let text = zip(labels, parts).compactMap { label, p in (p ?? 0) > 0 ? T(label, p!) : nil }.joined(separator: "  ")
            return charging ? T("充电中") + "  " + text : text
        }
        guard let percent = percent else { return charging ? T("充电中") : "" }
        return charging ? T("充电 {0}%", percent) : approximate ? T("约 {0}%", percent) : "\(percent)%"
    }
    func isLow(at level: Int) -> Bool { online && !charging && (percent ?? 100) <= level }
}

/// 一台设备。key 在插拔刷新之间保持不变：USB 设备用位置编号，其他输入设备用名字。
final class Device: ObservableObject, Identifiable {
    let key: String
    var id: String { key }
    let name: String
    let vendor: String
    let prefKey: String
    let port: Int
    let speedText: String
    let isHub: Bool
    let depth: Int
    var kind: DeviceKind
    var props: [Prop]
    weak var parent: Device?

    @Published var glow: Double = 0
    @Published var rate: Int = 0
    @Published var total: Int = 0
    @Published var linkedName: String?
    /// 用户起的名字，空 = 用原名
    @Published var customName = ""
    /// 用户选的图标，见 CustomIcon，空 = 用原来的。kind 仍然是设备真正的类型。
    @Published var customIcon = "" { didSet { if customIcon != oldValue { picture = CustomIcon.decode(customIcon) } } }
    @Published private(set) var picture: NSImage?
    @Published var battery: Battery?
    /// 电量要主动去问的设备
    var canReadBattery = false

    /// 最近一秒的流量（字节/秒）
    @Published var bytesPerSecond: Double = 0
    /// 硬盘和存储卡：各分区的容量，以及正在读写的速度
    @Published var volumes: [VolumeInfo] = []
    @Published var readRate: Double = 0
    @Published var writeRate: Double = 0
    /// 占上级集线器流量的比例，0 到 1
    @Published var share: Double = 0
    @Published var shareText = ""
    @Published var splitSummary = ""
    /// 有没有办法测到它的流量
    var measurable = false
    var windowBytes = 0
    /// 平滑后的流量，比例不会跳来跳去
    var averageBytes: Double = 0

    var lastHit: TimeInterval = 0
    var windowCount = 0

    init(key: String, name: String, vendor: String, prefKey: String, port: Int, speedText: String,
         isHub: Bool, depth: Int, kind: DeviceKind, props: [Prop]) {
        self.key = key
        self.name = name
        self.vendor = vendor
        self.prefKey = prefKey
        self.port = port
        self.speedText = speedText
        self.isHub = isHub
        self.depth = depth
        self.kind = kind
        self.props = props
    }

    private var chosenIcon: CustomIcon.Choice? { customIcon.isEmpty ? nil : CustomIcon.choices.first { $0.id == customIcon } }
    var symbol: String { chosenIcon?.symbol ?? kind.symbol }
    var color: Color { chosenIcon.map { Color(hex: $0.color) } ?? kind.color }

    /// 设备换了 USB 口名字仍然跟着走；Hub 按所在位置区分
    var nameKey: String { isHub ? key : prefKey }
    private var trimmedName: String { customName.trimmingCharacters(in: .whitespaces) }

    var shortName: String { trimmedName.isEmpty ? (linkedName ?? name) : trimmedName }
    var title: String { trimmedName.isEmpty ? defaultTitle : trimmedName }
    var defaultTitle: String {
        if let linked = linkedName, linked != name { return T("{0}（{1}）", linked, name) }
        return name
    }
    /// 侧边栏里的一行：流量，有输入时再加次数
    var liveText: String {
        var disk: [String] = []
        if readRate > 0 { disk.append(T("读 {0}", Device.format(readRate))) }
        if writeRate > 0 { disk.append(T("写 {0}", Device.format(writeRate))) }
        if !disk.isEmpty { return disk.joined(separator: " · ") }
        guard measurable else { return rate > 0 ? T("{0} 次/秒", rate) : "" }
        let data = Device.format(bytesPerSecond)
        return rate > 0 ? data + " · " + T("{0} 次/秒", rate) : data
    }
    /// 所有分区加起来，给侧边栏和设备列表用
    var storageTotal: VolumeInfo? {
        guard !volumes.isEmpty else { return nil }
        return VolumeInfo(name: "", total: volumes.reduce(0) { $0 + $1.total }, free: volumes.reduce(0) { $0 + $1.free })
    }
    var isLive: Bool { bytesPerSecond > 0 || rate > 0 }

    /// 连接速度（比特/秒），不知道时为 0
    var linkBits: Double {
        let parts = speedText.split(separator: " ")
        guard parts.count == 2, let value = Double(parts[0]) else { return 0 }
        return value * (parts[1].hasPrefix("G") ? 1e9 : 1e6)
    }

    static func format(_ bytes: Double) -> String {
        if bytes < 1024 { return String(format: "%.0f B/s", bytes) }
        if bytes < 1024 * 1024 { return String(format: "%.1f KB/s", bytes / 1024) }
        return String(format: "%.1f MB/s", bytes / 1024 / 1024)
    }

    var detail: String {
        var parts: [String] = []
        if !vendor.isEmpty { parts.append(vendor) }
        if port > 0 { parts.append(T("端口 {0}", port)) }
        return parts.joined(separator: " · ")
    }
}

/// 用户设置，存在 UserDefaults。
final class AppSettings: ObservableObject {
    private let store: UserDefaults

    /// 界面语言：zh、en、ja，空 = 跟随系统
    @Published var language: String {
        // willSet 里就切换，界面因为这个属性变化而重画时文字已经是新的
        willSet { Lang.set(newValue) }
        didSet { store.set(language, forKey: "language") }
    }
    @Published var showRate: Bool { didSet { store.set(showRate, forKey: "showRate") } }
    @Published var showSpeed: Bool { didSet { store.set(showSpeed, forKey: "showSpeed") } }
    @Published var showBattery: Bool { didSet { store.set(showBattery, forKey: "showBattery") } }
    @Published var showStorage: Bool { didSet { store.set(showStorage, forKey: "showStorage") } }
    @Published var showGlow: Bool { didSet { store.set(showGlow, forKey: "showGlow") } }
    @Published var hideInTree: Bool { didSet { store.set(hideInTree, forKey: "hideInTree") } }
    @Published var locked: Bool { didSet { store.set(locked, forKey: "locked") } }
    /// 用户拖出来的侧边栏大小。高度 0 = 随内容变化
    @Published var sidebarWidth: Double { didSet { store.set(sidebarWidth, forKey: "sidebarWidth") } }
    @Published var sidebarHeight: Double { didSet { store.set(sidebarHeight, forKey: "sidebarHeight") } }
    /// 侧边栏当前贴在屏幕左边，由窗口更新
    @Published var sidebarOnLeft = false
    /// 设备标识 → 用户起的名字
    @Published var names: [String: String] { didSet { store.set(names, forKey: "names") } }
    /// 设备标识 → 用户选的图标
    @Published var icons: [String: String] { didSet { store.set(icons, forKey: "icons") } }
    /// 硬盘之间拷文件时自动显示传输面板
    @Published var showTransfer: Bool { didSet { store.set(showTransfer, forKey: "showTransfer") } }
    /// 没在拷文件时也显示
    @Published var transferPinned: Bool { didSet { store.set(transferPinned, forKey: "transferPinned") } }
    @Published var hidden: Set<String> { didSet { store.set(Array(hidden), forKey: "hidden") } }

    /// 用户拖出来的设备顺序，见 DeviceOrder
    @Published var order: [[String]] { didSet { store.set(order, forKey: "order") } }

    static let lowBatteryRange = 5...50
    /// 电量降到多少算低，百分比
    @Published var lowBattery: Int { didSet { store.set(lowBattery, forKey: "lowBattery") } }
    @Published var lowBatteryAlert: Bool { didSet { store.set(lowBatteryAlert, forKey: "lowBatteryAlert") } }
    /// 已经提醒过、还没充电的设备
    var lowBatteryAlerted: Set<String> { didSet { store.set(Array(lowBatteryAlerted), forKey: "lowBatteryAlerted") } }

    init(saved: UserDefaults = .standard) {
        store = saved
        saved.register(defaults: ["showRate": true, "showSpeed": false, "showBattery": true, "showGlow": true, "showStorage": true, "sidebarWidth": 246.0,
                                  "lowBattery": 20, "lowBatteryAlert": true, "showTransfer": true])
        let chosen = saved.string(forKey: "language") ?? ""
        language = chosen
        Lang.set(chosen)
        showRate = saved.bool(forKey: "showRate")
        showSpeed = saved.bool(forKey: "showSpeed")
        showBattery = saved.bool(forKey: "showBattery")
        showStorage = saved.bool(forKey: "showStorage")
        showGlow = saved.bool(forKey: "showGlow")
        hideInTree = saved.bool(forKey: "hideInTree")
        locked = saved.bool(forKey: "locked")
        sidebarWidth = saved.double(forKey: "sidebarWidth")
        sidebarHeight = saved.double(forKey: "sidebarHeight")
        names = (saved.dictionary(forKey: "names") as? [String: String]) ?? [:]
        icons = (saved.dictionary(forKey: "icons") as? [String: String]) ?? [:]
        showTransfer = saved.bool(forKey: "showTransfer")
        transferPinned = saved.bool(forKey: "transferPinned")
        hidden = Set(saved.stringArray(forKey: "hidden") ?? [])
        order = (saved.array(forKey: "order") as? [[String]]) ?? []
        lowBattery = min(max(saved.integer(forKey: "lowBattery"), AppSettings.lowBatteryRange.lowerBound), AppSettings.lowBatteryRange.upperBound)
        lowBatteryAlert = saved.bool(forKey: "lowBatteryAlert")
        lowBatteryAlerted = Set(saved.stringArray(forKey: "lowBatteryAlerted") ?? [])
    }

    func isLow(_ device: Device) -> Bool { device.battery?.isLow(at: lowBattery) == true }

    func isShown(_ device: Device) -> Bool { !hidden.contains(device.prefKey) }

    func shownBinding(_ device: Device) -> Binding<Bool> {
        Binding(
            get: { !self.hidden.contains(device.prefKey) },
            set: { show in
                if show { self.hidden.remove(device.prefKey) } else { self.hidden.insert(device.prefKey) }
            })
    }
}

extension Color {
    init(hex: UInt32) {
        self.init(.sRGB,
                  red: Double((hex >> 16) & 0xFF) / 255,
                  green: Double((hex >> 8) & 0xFF) / 255,
                  blue: Double(hex & 0xFF) / 255,
                  opacity: 1)
    }
}
