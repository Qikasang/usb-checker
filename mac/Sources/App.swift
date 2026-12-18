import AppKit
import Combine
import SwiftUI
import UserNotifications

/// 点最小化时不进程序坞，而是缩成侧边栏
final class MainWindow: NSWindow {
    var onMinimize: (() -> Void)?
    override func miniaturize(_ sender: Any?) { onMinimize?() }
}

/// 贴在屏幕边缘的置顶小条。锁定后鼠标会穿过它，只有锁图标能按。
final class SidebarPanel: NSPanel {
    private let settings: AppSettings
    private var hoverTimer: Timer?
    private var subscriptions: [AnyCancellable] = []

    init(store: Store, settings: AppSettings, openMain: @escaping () -> Void, hide: @escaping () -> Void) {
        self.settings = settings
        super.init(contentRect: NSRect(x: 0, y: 0, width: CGFloat(settings.sidebarWidth), height: 200),
                   styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        level = .floating
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        isOpaque = false
        backgroundColor = .clear
        hasShadow = true
        hidesOnDeactivate = false
        isReleasedWhenClosed = false
        let host = NSHostingController(rootView: SidebarView(store: store, settings: settings, openMain: openMain, hide: hide))
        host.sizingOptions = [.preferredContentSize]
        contentViewController = host
        settings.$locked.receive(on: RunLoop.main)
            .sink { [weak self] locked in self?.applyLock(locked) }
            .store(in: &subscriptions)
        NotificationCenter.default.publisher(for: NSWindow.didResizeNotification, object: self)
            .sink { [weak self] _ in self?.stickToEdge() }
            .store(in: &subscriptions)
    }

    /// 大小变化后仍然贴着原来那一边
    private func stickToEdge() {
        guard isVisible, let area = (screen ?? NSScreen.main)?.visibleFrame else { return }
        let x = settings.sidebarOnLeft ? area.minX + 8 : area.maxX - frame.width - 8
        let top = max(area.minY + frame.height, min(frame.maxY, area.maxY))
        setFrameTopLeftPoint(NSPoint(x: x, y: top))
    }

    override var canBecomeKey: Bool { true }

    func showDocked() {
        orderFrontRegardless()
        layoutIfNeeded()
        if let saved = UserDefaults.standard.string(forKey: "sidebarTopLeft") {
            setFrameTopLeftPoint(NSPointFromString(saved))
        } else if let area = NSScreen.main?.visibleFrame {
            setFrameTopLeftPoint(NSPoint(x: area.maxX - frame.width, y: area.maxY - area.height * 0.2))
        }
        dock()
        applyLock(settings.locked)
    }

    /// 吸附到较近的左/右边缘，并保证不超出屏幕
    private func dock() {
        guard let area = (screen ?? NSScreen.main)?.visibleFrame else { return }
        let onLeft = frame.midX < area.midX
        if settings.sidebarOnLeft != onLeft { settings.sidebarOnLeft = onLeft }
        stickToEdge()
    }

    override func sendEvent(_ event: NSEvent) {
        let before = frame.origin
        super.sendEvent(event)
        // 拖动结束后贴边并记住位置
        if event.type == .leftMouseUp || (event.type == .leftMouseDown && frame.origin != before) {
            dock()
            UserDefaults.standard.set(NSStringFromPoint(NSPoint(x: frame.minX, y: frame.maxY)), forKey: "sidebarTopLeft")
        }
    }

    private func applyLock(_ locked: Bool) {
        isMovableByWindowBackground = !locked
        ignoresMouseEvents = locked
        hoverTimer?.invalidate()
        hoverTimer = nil
        guard locked else { return }
        let timer = Timer(timeInterval: 0.05, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.updateClickThrough() }
        }
        RunLoop.main.add(timer, forMode: .common)
        hoverTimer = timer
    }

    private func updateClickThrough() {
        guard isVisible else { return }
        let size = Theme.lockSize + 12
        let corner = NSRect(x: frame.maxX - size, y: frame.maxY - size, width: size, height: size)
        ignoresMouseEvents = !corner.contains(NSEvent.mouseLocation)
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate, NSMenuDelegate, UNUserNotificationCenterDelegate {
    private let settings: AppSettings
    private let store: Store
    private var window: MainWindow?
    private var sidebar: SidebarPanel?
    private var statusItem: NSStatusItem?
    private var statusMenu: NSMenu?
    private var statusPopover: NSPopover?
    private var languageWatch: AnyCancellable?

    override init() {
        let settings = AppSettings()
        self.settings = settings
        store = Store(settings: settings)
        super.init()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        buildMainMenu()
        buildWindows()
        buildStatusItem()
        UNUserNotificationCenter.current().delegate = self
        store.onLowBattery = { [weak self] text in self?.notifyLowBattery(text) }
        store.start()
        AutoStart.follow()
        if CommandLine.arguments.contains(AutoStart.argument) { showSidebar() } else { showMain() }
        languageWatch = settings.$language.dropFirst().removeDuplicates().receive(on: RunLoop.main).sink { [weak self] _ in
            self?.buildMainMenu()
            self?.store.refresh() // 设备属性里的文字在扫描时生成
        }
    }

    /// 用系统通知提醒。第一次会请求通知权限；不能发通知时，改为在菜单栏图标下面弹一个小框。
    private func notifyLowBattery(_ text: String) {
        let center = UNUserNotificationCenter.current()
        center.requestAuthorization(options: [.alert, .sound]) { [weak self] allowed, _ in
            func fallBack() { DispatchQueue.main.async { self?.popLowBattery(text) } }
            guard allowed else { return fallBack() }
            let content = UNMutableNotificationContent()
            content.title = T("设备电量低")
            content.body = text
            content.sound = .default
            center.add(UNNotificationRequest(identifier: UUID().uuidString, content: content, trigger: nil)) { error in
                if error != nil { fallBack() }
            }
        }
    }

    private func popLowBattery(_ text: String) {
        guard let button = statusItem?.button else { return }
        statusPopover?.performClose(nil)
        let popover = NSPopover()
        popover.behavior = .transient
        popover.contentViewController = NSHostingController(rootView: VStack(alignment: .leading, spacing: 4) {
            Text(T("设备电量低")).font(.headline)
            Text(text)
        }.padding(14))
        popover.show(relativeTo: button.bounds, of: button, preferredEdge: .minY)
    }

    /// 程序在最前面时也显示通知
    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void) {
        completionHandler([.banner, .sound])
    }

    private func buildMainMenu() {
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: T("退出 USB Checker"), action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        let appItem = NSMenuItem()
        appItem.submenu = appMenu
        let windowMenu = NSMenu(title: T("窗口"))
        windowMenu.addItem(withTitle: T("缩成侧边栏"), action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        let windowItem = NSMenuItem()
        windowItem.submenu = windowMenu
        let mainMenu = NSMenu()
        mainMenu.addItem(appItem)
        mainMenu.addItem(windowItem)
        NSApp.mainMenu = mainMenu
    }

    private func buildWindows() {
        let window = MainWindow(contentRect: NSRect(x: 0, y: 0, width: 1120, height: 740),
                                styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        window.title = "USB Checker"
        window.titlebarAppearsTransparent = true
        window.appearance = NSAppearance(named: .darkAqua)
        window.backgroundColor = NSColor(Theme.background)
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.onMinimize = { [weak self] in self?.showSidebar() }
        let root = MainView(store: store, settings: settings, toSidebar: { [weak self] in self?.showSidebar() })
        window.contentView = NSHostingView(rootView: root)
        window.center()
        self.window = window
        sidebar = SidebarPanel(store: store, settings: settings, openMain: { [weak self] in self?.showMain() },
                               hide: { [weak self] in self?.sidebar?.orderOut(nil) })
    }

    private func buildStatusItem() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let button = item.button {
            button.image = NSImage(systemSymbolName: "cable.connector", accessibilityDescription: "USB Checker")
            button.target = self
            button.action = #selector(handleStatusClick)
            button.sendAction(on: [.leftMouseUp, .rightMouseUp])
        }
        let menu = NSMenu()
        menu.delegate = self
        statusMenu = menu
        statusItem = item
    }

    @objc private func handleStatusClick() {
        guard let button = statusItem?.button else { return }
        if NSApp.currentEvent?.type == .rightMouseUp, let menu = statusMenu {
            statusPopover?.performClose(nil)
            menu.popUp(positioning: nil, at: NSPoint(x: 0, y: button.bounds.height + 5), in: button)
            return
        }
        toggleStatusPopover()
    }

    private func toggleStatusPopover() {
        guard let button = statusItem?.button else { return }
        if let popover = statusPopover, popover.isShown {
            popover.performClose(nil)
            return
        }
        let popover = statusPopover ?? makeStatusPopover()
        statusPopover = popover
        popover.show(relativeTo: button.bounds, of: button, preferredEdge: .minY)
        popover.contentViewController?.view.window?.makeKey()
    }

    private func makeStatusPopover() -> NSPopover {
        let popover = NSPopover()
        popover.behavior = .transient
        popover.appearance = NSAppearance(named: .darkAqua)
        let view = StatusPopoverView(
            store: store,
            settings: settings,
            openMain: { [weak self] in
                self?.statusPopover?.performClose(nil)
                self?.showMain()
            },
            openSidebar: { [weak self] in
                self?.statusPopover?.performClose(nil)
                self?.showSidebar()
            },
            toggleLock: { [weak self] in self?.toggleLock() },
            quit: { NSApp.terminate(nil) }
        )
        let host = NSHostingController(rootView: view)
        host.sizingOptions = [.preferredContentSize]
        popover.contentViewController = host
        return popover
    }

    /// 每次打开菜单时重写，锁定状态和语言都是最新的
    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        menu.addItem(withTitle: T("打开主窗口"), action: #selector(showMain), keyEquivalent: "").target = self
        menu.addItem(withTitle: T("显示小窗"), action: #selector(showSidebar), keyEquivalent: "").target = self
        menu.addItem(withTitle: T(settings.locked ? "解锁侧边栏" : "锁定侧边栏"), action: #selector(toggleLock), keyEquivalent: "").target = self
        menu.addItem(.separator())
        menu.addItem(withTitle: T("退出"), action: #selector(NSApplication.terminate(_:)), keyEquivalent: "")
    }

    @objc private func toggleLock() { settings.locked.toggle() }

    @objc private func showMain() {
        statusPopover?.performClose(nil)
        sidebar?.orderOut(nil)
        window?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func showSidebar() {
        statusPopover?.performClose(nil)
        window?.orderOut(nil)
        sidebar?.showDocked()
    }

    /// 点程序坞图标时回到主窗口
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showMain()
        return false
    }

    /// 点关闭按钮时只隐藏主窗口并留在右上角状态栏，点「退出」或 ⌘Q 才真正退出
    func windowShouldClose(_ sender: NSWindow) -> Bool {
        sender.orderOut(nil)
        return false
    }
}

@main
enum Main {
    @MainActor static func main() {
        let app = NSApplication.shared
        if let index = CommandLine.arguments.firstIndex(of: "--selftest"), index + 1 < CommandLine.arguments.count {
            SelfTest.run(saveTo: URL(fileURLWithPath: CommandLine.arguments[index + 1]))
        }
        let delegate = AppDelegate()
        app.delegate = delegate
        app.setActivationPolicy(.regular)
        withExtendedLifetime(delegate) { app.run() }
    }
}
