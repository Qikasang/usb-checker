import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// 用户给设备换的图标。存的是编号，和 Windows 版一致，不能改；自己的图片是 png: 加 Base64。
enum CustomIcon {
    struct Choice: Identifiable {
        let id: String
        let symbol: String
        let name: String
        let color: UInt32
        init(_ id: String, _ symbol: String, _ name: String, _ color: UInt32) {
            self.id = id
            self.symbol = symbol
            self.name = name
            self.color = color
        }
    }

    private static let blue: UInt32 = 0x5AB0FF, violet: UInt32 = 0xB18CFF, orange: UInt32 = 0xFFB05C, pink: UInt32 = 0xFF8FB8
    private static let green: UInt32 = 0x5BD68A, teal: UInt32 = 0x4FD1C5, gray: UInt32 = 0x9AA4B8, red: UInt32 = 0xFF7A70

    static let choices: [Choice] = [
        Choice("mouse", "computermouse", "鼠标", blue), Choice("keyboard", "keyboard", "键盘", violet), Choice("gamepad", "gamecontroller", "手柄", orange),
        Choice("headphones", "headphones", "耳机", pink), Choice("speaker", "hifispeaker", "音箱", pink), Choice("microphone", "mic", "麦克风", pink),
        Choice("drive", "externaldrive", "硬盘", green), Choice("sdcard", "sdcard", "存储卡", green), Choice("camera", "camera", "摄像头", orange),
        Choice("phone", "iphone", "手机", blue), Choice("tablet", "ipad", "平板", blue), Choice("pen", "pencil", "数位板", violet),
        Choice("display", "display", "显示器", blue), Choice("printer", "printer", "打印机", gray), Choice("music", "music.note", "音乐设备", teal),
        Choice("light", "lightbulb", "灯", orange), Choice("receiver", "antenna.radiowaves.left.and.right", "接收器", teal), Choice("network", "network", "网卡", teal),
        Choice("bluetooth", "dot.radiowaves.left.and.right", "蓝牙", blue), Choice("hub", "point.3.connected.trianglepath.dotted", "集线器", gray), Choice("chip", "cpu", "芯片", gray),
        Choice("usb", "cable.connector", "USB", gray), Choice("star", "star.fill", "星星", orange), Choice("heart", "heart.fill", "爱心", red),
    ]

    private static let prefix = "png:"

    /// 把用户选的图片缩小，变成可以存进设置的文字。打不开时返回 nil。
    static func encode(_ file: URL) -> String? {
        guard let source = CGImageSourceCreateWithURL(file as CFURL, nil) else { return nil }
        let options: [CFString: Any] = [kCGImageSourceCreateThumbnailFromImageAlways: true, kCGImageSourceThumbnailMaxPixelSize: 96, kCGImageSourceCreateThumbnailWithTransform: true]
        guard let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary),
              let png = NSBitmapImageRep(cgImage: image).representation(using: .png, properties: [:]) else { return nil }
        return prefix + png.base64EncodedString()
    }

    static func decode(_ icon: String) -> NSImage? {
        guard icon.hasPrefix(prefix), let data = Data(base64Encoded: String(icon.dropFirst(prefix.count))) else { return nil }
        return NSImage(data: data)
    }

    @MainActor static func choosePicture() -> URL? {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.image]
        return panel.runModal() == .OK ? panel.url : nil
    }
}

/// 图标选择面板
struct IconPicker: View {
    @ObservedObject var device: Device
    let choose: (String) -> Void
    @State private var failed = false

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            LazyVGrid(columns: Array(repeating: GridItem(.fixed(38), spacing: 6), count: 6), spacing: 6) {
                ForEach(CustomIcon.choices) { choice in button(choice) }
            }
            if failed { Text(T("这张图片打不开，请换一张 PNG 或 JPG。")).font(.system(size: 11)).foregroundColor(Theme.danger) }
            HStack {
                Button(T("用自己的图片…")) {
                    guard let file = CustomIcon.choosePicture() else { return }
                    if let icon = CustomIcon.encode(file) { choose(icon) } else { failed = true }
                }
                Button(T("恢复原图标")) { choose("") }.disabled(device.customIcon.isEmpty)
            }
        }
        .padding(14)
    }

    private func button(_ choice: CustomIcon.Choice) -> some View {
        Button { choose(choice.id) } label: {
            Image(systemName: choice.symbol)
                .font(.system(size: 16))
                .foregroundColor(Color(hex: choice.color))
                .frame(width: 38, height: 36)
                .background(RoundedRectangle(cornerRadius: 8).fill(device.customIcon == choice.id ? Color(hex: 0x1B3A54) : Theme.card))
        }
        .buttonStyle(.plain)
        .help(T(choice.name))
    }
}
