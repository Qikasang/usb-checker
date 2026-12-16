import Foundation

/// 登录后自动启动：在当前用户的 LaunchAgents 里放一个启动文件，关掉就删除。
enum AutoStart {
    /// 自动启动时带上这个参数，只显示侧边栏
    static let argument = "--background"
    static let label = "local.usbchecker.login"
    static var file: URL {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/LaunchAgents/\(label).plist")
    }

    static var isOn: Bool { FileManager.default.fileExists(atPath: file.path) }

    /// 刚下载、还没移动过的程序，系统会放到临时位置运行，记下来的路径下次就失效了
    static var isInTemporaryPlace: Bool { Bundle.main.bundlePath.contains("/AppTranslocation/") }

    static func set(_ on: Bool) throws {
        guard on else {
            if isOn { try FileManager.default.removeItem(at: file) }
            return
        }
        let content: [String: Any] = [
            "Label": label,
            "ProgramArguments": ["/usr/bin/open", "-g", Bundle.main.bundlePath, "--args", argument],
            "RunAtLoad": true,
        ]
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try PropertyListSerialization.data(fromPropertyList: content, format: .xml, options: 0).write(to: file, options: .atomic)
    }

    /// 程序换了位置以后，让启动文件跟着指向新位置
    static func follow() {
        guard isOn, !isInTemporaryPlace, let content = NSDictionary(contentsOf: file),
              (content["ProgramArguments"] as? [String])?.contains(Bundle.main.bundlePath) != true else { return }
        try? set(true)
    }
}
