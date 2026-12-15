import AppKit
import Combine
import SwiftUI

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

final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate, NSMenuDelegate {
    private let settings: AppSettings
    private let store: Store
    private var window: MainWindow?
    private var sidebar: SidebarPanel?
    private var statusItem: NSStatusItem?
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
        store.start()
        showMain()
        languageWatch = settings.$language.dropFirst().removeDuplicates().receive(on: RunLoop.main).sink { [weak self] _ in
            self?.buildMainMenu()
            self?.store.refresh() // 设备属性里的文字在扫描时生成
        }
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
        item.button?.image = NSImage(systemSymbolName: "cable.connector", accessibilityDescription: "USB Checker")
        let menu = NSMenu()
        menu.delegate = self
        item.menu = menu
        statusItem = item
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
        sidebar?.orderOut(nil)
        window?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func showSidebar() {
        window?.orderOut(nil)
        sidebar?.showDocked()
    }

    /// 点程序坞图标时回到主窗口
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showMain()
        return false
    }

    func windowWillClose(_ notification: Notification) { NSApp.terminate(nil) }
}

@main
enum Main {
    @MainActor static func main() {
        let app = NSApplication.shared
        let delegate = AppDelegate()
        app.delegate = delegate
        app.setActivationPolicy(.regular)
        withExtendedLifetime(delegate) { app.run() }
    }
}
