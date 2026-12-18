import AppKit
import SwiftUI

enum Theme {
    static let background = Color(hex: 0x0F1117)
    static let panel = Color(hex: 0x171A22)
    static let card = Color(hex: 0x1E222C)
    static let line = Color(hex: 0x282D39)
    static let text = Color(hex: 0xEEF0F5)
    static let muted = Color(hex: 0x929BB0)
    static let accent = Color(hex: 0x4DB8FF)
    static let danger = Color(hex: 0xFF7A70)

    static let sidebarWidth: CGFloat = 246
    static let lockSize: CGFloat = 28
}

/// 设备图标方块，有输入时变成亮蓝色
struct IconTile: View {
    @ObservedObject var device: Device
    @ObservedObject var settings: AppSettings
    var size: CGFloat = 32

    var body: some View {
        let glow: Double = settings.showGlow ? device.glow : 0
        ZStack {
            RoundedRectangle(cornerRadius: size * 0.28).fill(device.color.opacity(0.2))
            RoundedRectangle(cornerRadius: size * 0.28).fill(Theme.accent).opacity(glow)
            if let picture = device.picture {
                Image(nsImage: picture).resizable().interpolation(.high).scaledToFit().padding(size * 0.09)
            } else {
                Image(systemName: device.symbol).foregroundColor(device.color).opacity(1 - glow)
                Image(systemName: device.symbol).foregroundColor(Theme.background).opacity(glow)
            }
        }
        .font(.system(size: size * 0.46))
        .frame(width: size, height: size)
    }
}

struct BatteryView: View {
    let battery: Battery
    let low: Bool

    var body: some View {
        HStack(spacing: 5) {
            if let percent = battery.percent { shape(percent) }
            Text(battery.text).font(.system(size: 11)).foregroundColor(low ? Theme.danger : Theme.muted)
        }
        .fixedSize()
    }

    private func shape(_ percent: Int) -> some View {
        HStack(spacing: 1) {
            ZStack(alignment: .leading) {
                RoundedRectangle(cornerRadius: 3).stroke(Color(hex: 0x6F7990), lineWidth: 1)
                RoundedRectangle(cornerRadius: 1.5)
                    .fill(low ? Theme.danger : Color(hex: 0x5BD68A))
                    .frame(width: max(2, 17 * CGFloat(min(percent, 100)) / 100))
                    .padding(2)
            }
            .frame(width: 21, height: 11)
            Capsule().fill(Color(hex: 0x6F7990)).frame(width: 2, height: 5)
        }
    }
}

struct Chip<Content: View>: View {
    let background: Color
    let content: Content

    init(background: Color = Theme.card, @ViewBuilder content: () -> Content) {
        self.background = background
        self.content = content()
    }

    var body: some View {
        content
            .font(.system(size: 11))
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(RoundedRectangle(cornerRadius: 7).fill(background))
            .fixedSize()
    }
}

// MARK: 主窗口

struct MainView: View {
    @ObservedObject var store: Store
    @ObservedObject var settings: AppSettings
    let toSidebar: () -> Void
    @State private var selection: String?
    @State private var customizing = false
    @StateObject private var drag = RowDrag()

    var body: some View {
        VStack(spacing: 0) {
            header
            if !store.inputAllowed { permissionHint }
            HStack(spacing: 12) {
                VStack(spacing: 10) {
                    TransferPanel(transfer: store.transfer, settings: settings)
                    tree
                }
                .frame(minWidth: 420, maxWidth: .infinity)
                detail.frame(width: 380)
            }
            .padding(EdgeInsets(top: 0, leading: 12, bottom: 16, trailing: 16))
        }
        .frame(minWidth: 860, minHeight: 480)
        .id(settings.language)
        .background(Theme.background)
        .foregroundColor(Theme.text)
        .preferredColorScheme(.dark)
    }

    private var status: String {
        let count = store.devices.filter { !$0.isHub }.count
        let time = store.updatedAt.formatted(date: .omitted, time: .standard)
        return T("{0} 个 USB 设备 · 更新于 {1}", count, time)
    }

    private var header: some View {
        HStack(spacing: 8) {
            VStack(alignment: .leading, spacing: 3) {
                Text(T("USB 设备")).font(.system(size: 21, weight: .semibold))
                HStack(spacing: 12) {
                    Text(status).foregroundColor(Theme.muted)
                    if settings.showRate && store.totalRate > 0 {
                        Text(T("输入 {0} 次/秒", store.totalRate)).foregroundColor(Theme.accent)
                    }
                }
                .font(.system(size: 12))
            }
            Spacer()
            Button { store.refresh() } label: { Image(systemName: "arrow.clockwise") }
                .help(T("重新扫描"))
            TransferButton(settings: settings)
            Menu {
                Picker("Language", selection: $settings.language) {
                    ForEach(Lang.choices, id: \.code) { choice in
                        Text(choice.code.isEmpty ? T(choice.name) : choice.name).tag(choice.code)
                    }
                }
                .pickerStyle(.inline)
                .labelsHidden()
            } label: {
                Image(systemName: "globe")
            }
            .fixedSize()
            .help("语言 / Language / 言語")
            Button { customizing.toggle() } label: { Label(T("自定义"), systemImage: "gearshape") }
                .popover(isPresented: $customizing, arrowEdge: .bottom) { CustomizeView(store: store, settings: settings) }
            Button(action: toSidebar) { Label(T("缩成侧边栏"), systemImage: "sidebar.right") }
                .buttonStyle(.borderedProminent)
        }
        .controlSize(.large)
        .padding(EdgeInsets(top: 16, leading: 20, bottom: 12, trailing: 20))
    }

    private var permissionHint: some View {
        HStack {
            Image(systemName: "hand.raised").foregroundColor(Color(hex: 0xFFB05C))
            Text(T("要让键盘鼠标输入时闪烁，请在「系统设置 → 隐私与安全性 → 输入监控」里允许本程序，然后重新打开。"))
                .font(.system(size: 12))
            Spacer()
            Button(T("打开设置")) {
                if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent") {
                    NSWorkspace.shared.open(url)
                }
            }
        }
        .padding(12)
        .background(RoundedRectangle(cornerRadius: 10).fill(Theme.card))
        .padding(EdgeInsets(top: 0, leading: 20, bottom: 12, trailing: 20))
    }

    private var tree: some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 2) {
                ForEach(store.treeDevices) { device in row(device) }
                if !store.treeOthers.isEmpty {
                    Text(T("其他输入设备（蓝牙 / 内置）"))
                        .font(.system(size: 12))
                        .foregroundColor(Theme.muted)
                        .padding(EdgeInsets(top: 16, leading: 10, bottom: 4, trailing: 0))
                    ForEach(store.treeOthers) { device in row(device) }
                }
            }
        }
    }

    private func row(_ device: Device) -> some View {
        DeviceRow(device: device, settings: settings, selected: selection == device.key)
            .onTapGesture { selection = device.key }
            .overlay {
                if !device.isHub {
                    DragHandle(drag: drag, key: device.key, group: store.treeGroup(device),
                               move: { store.move($0, to: $1, down: $2, inSidebar: false) }, tap: { selection = device.key })
                }
            }
            .opacity(drag.dragging == device.key ? 0.6 : 1)
            .padding(.leading, CGFloat(device.depth) * 24)
    }

    private var detail: some View {
        ZStack {
            RoundedRectangle(cornerRadius: 16).fill(Theme.panel)
            RoundedRectangle(cornerRadius: 16).stroke(Theme.line)
            if let device = store.all.first(where: { $0.key == selection }) {
                DetailView(device: device, settings: settings, rename: { name in store.rename(device, to: name) },
                           setIcon: { icon in store.setIcon(device, to: icon) }, splitItems: store.splitItems(of: device))
                    .id(device.key)
            } else {
                VStack(spacing: 8) {
                    Image(systemName: "cable.connector")
                        .font(.system(size: 34))
                        .foregroundColor(Color(hex: 0x3D4557))
                        .padding(.bottom, 8)
                    Text(T("选一个设备查看详情")).font(.system(size: 15, weight: .semibold))
                    Text(T("动一下鼠标或敲一下键盘，对应的设备会亮起来。"))
                        .foregroundColor(Theme.muted)
                        .multilineTextAlignment(.center)
                }
                .padding(36)
            }
        }
    }
}

struct DeviceRow: View {
    @ObservedObject var device: Device
    @ObservedObject var settings: AppSettings
    let selected: Bool
    @State private var hovering = false

    private var isLow: Bool { settings.isLow(device) }
    private var fill: Color {
        if selected { return Theme.card }
        if isLow { return Theme.danger.opacity(0.22) }
        return hovering ? Theme.panel : Color.clear
    }

    var body: some View {
        HStack(spacing: 0) {
            IconTile(device: device, settings: settings)
            VStack(alignment: .leading, spacing: 1) {
                Text(device.title).font(.system(size: 13, weight: .semibold)).lineLimit(1)
                if !device.detail.isEmpty {
                    Text(device.detail).font(.system(size: 11)).foregroundColor(Theme.muted).lineLimit(1)
                }
            }
            .padding(.horizontal, 12)
            Spacer(minLength: 0)
            chips
        }
        .padding(EdgeInsets(top: 8, leading: 10, bottom: 8, trailing: 10))
        .background(RoundedRectangle(cornerRadius: 10).fill(fill))
        .overlay(RoundedRectangle(cornerRadius: 10).stroke(isLow ? Theme.danger.opacity(0.6) : selected ? Color(hex: 0x35506B) : Color.clear))
        .contentShape(Rectangle())
        .onHover { hovering = $0 }
    }

    private var chips: some View {
        HStack(spacing: 6) {
            if settings.showRate && device.rate > 0 {
                Chip(background: Color(hex: 0x1B3A54)) { Text(T("{0} 次/秒", device.rate)).foregroundColor(Theme.accent) }
            }
            if settings.showBattery, let battery = device.battery, !battery.text.isEmpty {
                Chip { BatteryView(battery: battery, low: isLow) }
            }
            if settings.showStorage, let total = device.storageTotal {
                Chip { Text(total.freeText).foregroundColor(Theme.muted) }
            }
            if !device.speedText.isEmpty {
                Chip { Text(device.speedText).foregroundColor(Theme.muted) }
            }
        }
    }
}

struct DetailView: View {
    @ObservedObject var device: Device
    @ObservedObject var settings: AppSettings
    let rename: (String) -> Void
    let setIcon: (String) -> Void
    let splitItems: [Device]
    @State private var choosingIcon = false

    private var batteryText: String {
        let text = device.battery?.text ?? ""
        return text.isEmpty ? "—" : text
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 0) {
                HStack(spacing: 14) {
                    IconTile(device: device, settings: settings, size: 43)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(device.title).font(.system(size: 18, weight: .semibold))
                        Text(device.detail).font(.system(size: 12)).foregroundColor(Theme.muted)
                    }
                }
                HStack(spacing: 8) {
                    stat(T("连接速度"), device.speedText.isEmpty ? "—" : device.speedText, Theme.text)
                    stat(T("电量"), batteryText, Theme.text)
                    stat(T("实时流量"), device.measurable ? Device.format(device.bytesPerSecond) : "—", Theme.accent)
                }
                .padding(.top, 18)
                Text(device.total == 0 ? T("还没有收到输入") : T("累计 {0} 次输入事件", device.total))
                    .font(.system(size: 11))
                    .foregroundColor(Theme.muted)
                    .padding(.top, 8)
                nameField
                if device.kind == .storage || !device.volumes.isEmpty { storage }
                if !splitItems.isEmpty { split }
                Text(T("属性"))
                    .font(.system(size: 13, weight: .semibold))
                    .padding(EdgeInsets(top: 20, leading: 0, bottom: 8, trailing: 0))
                ForEach(device.props) { prop in
                    HStack(alignment: .top, spacing: 0) {
                        Text(prop.key).foregroundColor(Theme.muted).frame(width: 100, alignment: .leading)
                        Text(prop.value).textSelection(.enabled)
                    }
                    .padding(.vertical, 4)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(22)
        }
    }

    private var storage: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(T("存储空间")).font(.system(size: 13, weight: .semibold))
            if device.volumes.isEmpty {
                Text(T("没有插卡，或没有能读取的分区。")).font(.system(size: 11)).foregroundColor(Theme.muted)
            }
            ForEach(device.volumes) { volume in
                VStack(alignment: .leading, spacing: 5) {
                    HStack {
                        Text(volume.name).lineLimit(1)
                        Spacer()
                        Text(volume.text).font(.system(size: 11)).foregroundColor(Theme.muted)
                    }
                    UsageBar(share: volume.usedShare, color: volume.isLow ? Theme.danger : Color(hex: 0x5BD68A), height: 6)
                }
            }
        }
        .padding(.top, 20)
    }

    private var split: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(T("分流比例")).font(.system(size: 13, weight: .semibold))
                Spacer()
                Text(device.splitSummary).font(.system(size: 11)).foregroundColor(Theme.muted).lineLimit(1)
            }
            ForEach(splitItems) { item in SplitRow(device: item) }
            Text(T("按键盘鼠标和 U 盘的数据量计算。声卡、摄像头、网卡、蓝牙的流量暂时测不到，不计入比例。"))
                .font(.system(size: 11))
                .foregroundColor(Theme.muted)
        }
        .padding(.top, 20)
    }

    private var nameField: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(T("自定义名称")).font(.system(size: 13, weight: .semibold))
            TextField(device.defaultTitle, text: Binding(get: { device.customName }, set: { rename($0) }))
                .textFieldStyle(.plain)
                .padding(EdgeInsets(top: 8, leading: 12, bottom: 8, trailing: 12))
                .background(RoundedRectangle(cornerRadius: 8).fill(Theme.card))
                .overlay(RoundedRectangle(cornerRadius: 8).stroke(Theme.line))
            Text(T("原名：{0}。清空就恢复原名。", device.defaultTitle)).font(.system(size: 11)).foregroundColor(Theme.muted)
            Button(T("换图标")) { choosingIcon.toggle() }
                .popover(isPresented: $choosingIcon, arrowEdge: .bottom) {
                    IconPicker(device: device) { icon in
                        setIcon(icon)
                        choosingIcon = false
                    }
                }
        }
        .padding(.top, 18)
    }

    private func stat(_ label: String, _ value: String, _ color: Color) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(label).font(.system(size: 11)).foregroundColor(Theme.muted)
            Text(value).font(.system(size: 15, weight: .semibold)).foregroundColor(color).lineLimit(1)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(EdgeInsets(top: 11, leading: 14, bottom: 11, trailing: 14))
        .background(RoundedRectangle(cornerRadius: 12).fill(Theme.card))
    }
}

/// 横条，表示占比
struct UsageBar: View {
    let share: Double
    let color: Color
    let height: CGFloat

    var body: some View {
        GeometryReader { area in
            ZStack(alignment: .leading) {
                Capsule().fill(Color(hex: 0x2B313E))
                Capsule().fill(color).frame(width: area.size.width * CGFloat(min(1, max(0, share))))
            }
        }
        .frame(height: height)
    }
}

/// 集线器上一台设备占的流量比例
struct SplitRow: View {
    @ObservedObject var device: Device

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack {
                Text(device.shortName).lineLimit(1)
                Spacer()
                Text(device.shareText).font(.system(size: 11)).foregroundColor(Theme.muted)
            }
            UsageBar(share: device.share, color: device.color, height: 6)
        }
    }
}

struct CustomizeView: View {
    @ObservedObject var store: Store
    @ObservedObject var settings: AppSettings
    @State private var autoStart = AutoStart.isOn
    @State private var autoStartHint = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(T("显示内容")).font(.system(size: 12)).foregroundColor(Theme.muted)
            toggle(T("实时速率（流量和每秒输入次数）"), $settings.showRate)
            toggle(T("侧边栏显示连接速度"), $settings.showSpeed)
            toggle(T("电量和离线状态"), $settings.showBattery)
            toggle(T("硬盘和存储卡的剩余空间"), $settings.showStorage)
            toggle(T("硬盘之间拷文件时显示传输"), $settings.showTransfer)
            toggle(T("有输入时闪烁"), $settings.showGlow)
            Divider()
            lowBattery
            Divider()
            deviceList
            Divider()
            toggle(T("关掉的设备在主窗口里也隐藏"), $settings.hideInTree)
            toggle(T("登录后自动启动，只显示侧边栏"), Binding(get: { autoStart }, set: { setAutoStart($0) }))
            if !autoStartHint.isEmpty { hint(autoStartHint) }
        }
        .padding(18)
        .frame(width: 320)
    }

    private func hint(_ text: String) -> some View {
        Text(text).font(.system(size: 11)).foregroundColor(Theme.muted).fixedSize(horizontal: false, vertical: true)
    }

    private var lowBattery: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text(T("电量降到 {0}% 时高亮设备", settings.lowBattery)).lineLimit(2)
                Spacer()
                Stepper("", onIncrement: { store.setLowBattery(settings.lowBattery + 5) }, onDecrement: { store.setLowBattery(settings.lowBattery - 5) })
                    .labelsHidden()
            }
            toggle(T("同时弹一次通知"), $settings.lowBatteryAlert)
                .help(T("充过电以后再降到这个电量，会重新提醒"))
                .onChange(of: settings.lowBatteryAlert) { _ in store.remindLowBattery() }
        }
    }

    private func setAutoStart(_ on: Bool) {
        autoStartHint = ""
        if on && AutoStart.isInTemporaryPlace {
            autoStartHint = T("请先把 USB Checker 拖到「应用程序」文件夹，重新打开后再开启。")
            return
        }
        do { try AutoStart.set(on) } catch { autoStartHint = error.localizedDescription }
        autoStart = AutoStart.isOn
    }

    private var deviceList: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(T("侧边栏里显示的设备")).font(.system(size: 12)).foregroundColor(Theme.muted)
            hint(T("在主窗口或小窗里按住设备上下拖动，可以调整顺序。"))
            ScrollView {
                VStack(spacing: 12) {
                    ForEach(store.selectable) { device in
                        toggle(device.shortName, settings.shownBinding(device))
                    }
                }
            }
            .frame(height: min(240, CGFloat(store.selectable.count) * 34))
        }
    }

    private func toggle(_ label: String, _ value: Binding<Bool>) -> some View {
        HStack {
            Text(label).lineLimit(1)
            Spacer()
            Toggle(label, isOn: value).labelsHidden().toggleStyle(.switch).controlSize(.small)
        }
    }
}

// MARK: 侧边栏

struct SidebarView: View {
    @ObservedObject var store: Store
    @ObservedObject var settings: AppSettings
    let openMain: () -> Void
    let hide: () -> Void
    @StateObject private var drag = RowDrag()

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
            if settings.sidebarHeight > 0 {
                ScrollView { rows }.frame(maxHeight: .infinity)
            } else {
                rows
            }
            TransferCard(transfer: store.transfer, settings: settings)
        }
        .id(settings.language)
        .padding(6)
        .frame(width: CGFloat(settings.sidebarWidth), height: settings.sidebarHeight > 0 ? CGFloat(settings.sidebarHeight) : nil)
        .fixedSize(horizontal: false, vertical: true)
        .background(RoundedRectangle(cornerRadius: 16).fill(Theme.panel.opacity(0.95)))
        .overlay(RoundedRectangle(cornerRadius: 16).stroke(Color(hex: 0x2E3442)))
        .overlay { if !settings.locked { grips } }
        .foregroundColor(Theme.text)
        .preferredColorScheme(.dark)
    }

    private var rows: some View {
        VStack(alignment: .leading, spacing: 0) {
            if store.sidebarDevices.isEmpty {
                Text(T("没有要显示的设备，到主窗口的「自定义」里打开"))
                    .font(.system(size: 12))
                    .foregroundColor(Theme.muted)
                    .padding(8)
            }
            ForEach(store.sidebarDevices) { device in
                SidebarRow(device: device, settings: settings)
                    .overlay {
                        DragHandle(drag: drag, key: device.key, group: "sidebar", move: { store.move($0, to: $1, down: $2, inSidebar: true) })
                    }
                    .opacity(drag.dragging == device.key ? 0.6 : 1)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    /// 靠屏幕内侧的边、底边和内侧下角可以拖动改大小，双击恢复默认
    private var grips: some View {
        let onLeft = settings.sidebarOnLeft
        return ZStack {
            ResizeGrip(settings: settings, horizontal: true, vertical: false)
                .frame(width: 8)
                .padding(.vertical, 36)
                .frame(maxWidth: .infinity, alignment: onLeft ? .trailing : .leading)
            ResizeGrip(settings: settings, horizontal: false, vertical: true)
                .frame(height: 7)
                .padding(.horizontal, 22)
                .frame(maxHeight: .infinity, alignment: .bottom)
            ResizeGrip(settings: settings, horizontal: true, vertical: true)
                .frame(width: 20, height: 18)
                .background(
                    Path { path in
                        path.move(to: CGPoint(x: 6, y: 13))
                        path.addLine(to: CGPoint(x: 14, y: 5))
                        path.move(to: CGPoint(x: 10, y: 13))
                        path.addLine(to: CGPoint(x: 14, y: 9))
                    }
                    .stroke(Color(hex: 0x7A849A), lineWidth: 1.2)
                    .scaleEffect(x: onLeft ? 1 : -1, y: 1))
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: onLeft ? .bottomTrailing : .bottomLeading)
        }
    }

    private var header: some View {
        HStack(spacing: 6) {
            Text(settings.locked ? T("已锁定，按住锁图标解锁") : T("拖这里移动"))
                .font(.system(size: 11))
                .foregroundColor(Theme.muted)
            Spacer()
            if !settings.locked {
                Button(action: openMain) { headerIcon("arrow.up.left.and.arrow.down.right", Theme.text) }
                    .buttonStyle(.plain)
                    .help(T("打开主窗口"))
                Button(action: hide) { headerIcon("minus", Theme.text) }
                    .buttonStyle(.plain)
                    .help(T("隐藏到后台，点菜单栏图标里的「显示小窗」恢复"))
            }
            headerIcon(settings.locked ? "lock.fill" : "lock.open", settings.locked ? Theme.accent : Theme.text)
                .onTapGesture { if !settings.locked { settings.locked = true } }
                .onLongPressGesture(minimumDuration: 0.6) { if settings.locked { settings.locked = false } }
        }
        .padding(EdgeInsets(top: 3, leading: 8, bottom: 5, trailing: 3))
    }

    private func headerIcon(_ name: String, _ color: Color) -> some View {
        Image(systemName: name)
            .font(.system(size: 12))
            .foregroundColor(color)
            .frame(width: Theme.lockSize, height: Theme.lockSize)
            .background(RoundedRectangle(cornerRadius: 9).fill(Color(hex: 0x232834)))
            .contentShape(Rectangle())
    }
}

struct SidebarRow: View {
    @ObservedObject var device: Device
    @ObservedObject var settings: AppSettings

    var body: some View {
        HStack(spacing: 10) {
            IconTile(device: device, settings: settings)
            VStack(alignment: .leading, spacing: 1) {
                Text(device.shortName).font(.system(size: 12.5)).lineLimit(1)
                if settings.showRate && !device.liveText.isEmpty {
                    Text(device.liveText)
                        .font(.system(size: 11))
                        .foregroundColor(device.isLive ? Theme.accent : Theme.muted)
                        .lineLimit(1)
                }
                if settings.showStorage, let total = device.storageTotal {
                    Text(total.text).font(.system(size: 11)).foregroundColor(Theme.muted).lineLimit(1)
                    UsageBar(share: total.usedShare, color: total.isLow ? Theme.danger : Color(hex: 0x5BD68A), height: 4)
                }
                if settings.showSpeed && !device.speedText.isEmpty {
                    Text(device.speedText).font(.system(size: 11)).foregroundColor(Theme.muted)
                }
            }
            Spacer(minLength: 0)
            if settings.showBattery, let battery = device.battery, !battery.text.isEmpty {
                BatteryView(battery: battery, low: settings.isLow(device))
            }
        }
        .padding(EdgeInsets(top: 5, leading: 6, bottom: 5, trailing: 6))
        .background(RoundedRectangle(cornerRadius: 10).fill(settings.isLow(device) ? Theme.danger.opacity(0.22) : Color.clear))
        .overlay(RoundedRectangle(cornerRadius: 10).stroke(settings.isLow(device) ? Theme.danger.opacity(0.6) : Color.clear))
    }
}

// MARK: 菜单栏弹窗

/// 点击右上角状态栏图标弹出的设备与电量面板
struct StatusPopoverView: View {
    @ObservedObject var store: Store
    @ObservedObject var settings: AppSettings
    let openMain: () -> Void
    let openSidebar: () -> Void
    let toggleLock: () -> Void
    let quit: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
            Divider()
            if store.sidebarDevices.count > 8 {
                ScrollView { rows }.frame(height: 360)
            } else {
                rows
            }
            TransferCard(transfer: store.transfer, settings: settings)
            Divider().padding(.top, 4)
            footer
        }
        .id(settings.language)
        .padding(8)
        .frame(width: 290)
        .foregroundColor(Theme.text)
        .preferredColorScheme(.dark)
    }

    private var header: some View {
        HStack(spacing: 8) {
            VStack(alignment: .leading, spacing: 1) {
                Text("USB Checker").font(.system(size: 13, weight: .semibold))
                if settings.showRate && store.totalRate > 0 {
                    Text(T("输入 {0} 次/秒", store.totalRate)).font(.system(size: 11)).foregroundColor(Theme.accent)
                }
            }
            Spacer()
            Button { store.refresh() } label: {
                Image(systemName: "arrow.clockwise")
                    .font(.system(size: 12))
                    .foregroundColor(Theme.muted)
                    .frame(width: 26, height: 26)
                    .background(RoundedRectangle(cornerRadius: 7).fill(Theme.card))
            }
            .buttonStyle(.plain)
            .help(T("重新扫描"))
        }
        .padding(EdgeInsets(top: 2, leading: 6, bottom: 8, trailing: 4))
    }

    private var rows: some View {
        VStack(alignment: .leading, spacing: 2) {
            if store.sidebarDevices.isEmpty {
                Text(T("没有要显示的设备，到主窗口的「自定义」里打开"))
                    .font(.system(size: 12))
                    .foregroundColor(Theme.muted)
                    .padding(8)
            }
            ForEach(store.sidebarDevices) { device in
                SidebarRow(device: device, settings: settings)
            }
        }
        .padding(.vertical, 4)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private var footer: some View {
        VStack(spacing: 2) {
            StatusActionRow(title: T("打开主窗口"), symbol: "macwindow", action: openMain)
            StatusActionRow(title: T("显示小窗"), symbol: "sidebar.right", action: openSidebar)
            StatusActionRow(title: T(settings.locked ? "解锁侧边栏" : "锁定侧边栏"), symbol: settings.locked ? "lock.open" : "lock.fill", action: toggleLock)
            Divider().padding(.vertical, 3)
            StatusActionRow(title: T("退出"), symbol: "power", action: quit)
        }
        .padding(.top, 4)
    }
}

private struct StatusActionRow: View {
    let title: String
    let symbol: String
    let action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 8) {
                Image(systemName: symbol).font(.system(size: 12)).foregroundColor(Theme.muted).frame(width: 16)
                Text(title).font(.system(size: 12.5))
                Spacer()
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 5)
            .background(RoundedRectangle(cornerRadius: 7).fill(hovering ? Theme.card : Color.clear))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
    }
}

/// 拖拽改大小的区域。用 AppKit 视图是因为窗口会在拖动时移动，要按屏幕坐标计算。
struct ResizeGrip: NSViewRepresentable {
    let settings: AppSettings
    let horizontal: Bool
    let vertical: Bool

    func makeNSView(context: Context) -> GripView { GripView(settings: settings, horizontal: horizontal, vertical: vertical) }
    func updateNSView(_ nsView: GripView, context: Context) {}

    final class GripView: NSView {
        private let settings: AppSettings
        private let horizontal: Bool
        private let vertical: Bool
        private var startPoint = NSPoint.zero
        private var startSize = NSSize.zero

        init(settings: AppSettings, horizontal: Bool, vertical: Bool) {
            self.settings = settings
            self.horizontal = horizontal
            self.vertical = vertical
            super.init(frame: .zero)
            toolTip = T("拖动改大小，双击恢复默认")
        }

        required init?(coder: NSCoder) { nil }

        override var mouseDownCanMoveWindow: Bool { false }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

        override func resetCursorRects() {
            addCursorRect(bounds, cursor: horizontal && vertical ? .crosshair : horizontal ? .resizeLeftRight : .resizeUpDown)
        }

        override func mouseDown(with event: NSEvent) {
            if event.clickCount == 2 {
                settings.sidebarWidth = Double(Theme.sidebarWidth)
                settings.sidebarHeight = 0
                return
            }
            startPoint = NSEvent.mouseLocation
            startSize = window?.frame.size ?? .zero
        }

        override func mouseDragged(with event: NSEvent) {
            guard startSize.width > 0 else { return }
            let now = NSEvent.mouseLocation
            if horizontal {
                let dx = settings.sidebarOnLeft ? now.x - startPoint.x : startPoint.x - now.x
                settings.sidebarWidth = Double(min(600, max(190, startSize.width + dx)))
            }
            if vertical {
                let limit = max(100, window?.screen?.visibleFrame.height ?? 2000)
                settings.sidebarHeight = Double(min(limit, max(100, startSize.height + startPoint.y - now.y)))
            }
        }

        override func mouseUp(with event: NSEvent) { startSize = .zero }
    }
}
