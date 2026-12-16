import Foundation

/// 一台已连接的蓝牙设备。数据来自系统自带的 system_profiler，不需要蓝牙权限。
struct BluetoothDevice: Equatable {
    let name: String
    let address: String
    let kind: DeviceKind
    let percent: Int?

    var key: String { "bt:" + (address.isEmpty ? name : address) }

    /// 先比地址，再比名字：用户给键盘改过名时，系统两处的名字可能不同
    func matches(address other: String?, name product: String) -> Bool {
        if let other = other, !other.isEmpty, !address.isEmpty { return other == address }
        return product == name
    }

    static func normalize(_ address: String) -> String { address.uppercased().filter(\.isHexDigit) }

    static func readConnected() -> [BluetoothDevice] {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/sbin/system_profiler")
        process.arguments = ["SPBluetoothDataType", "-json"]
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = FileHandle.nullDevice
        guard (try? process.run()) != nil else { return [] }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        return parse(data)
    }

    static func parse(_ data: Data) -> [BluetoothDevice] {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let sections = root["SPBluetoothDataType"] as? [[String: Any]] else { return [] }
        let entries = sections.flatMap { $0["device_connected"] as? [[String: Any]] ?? [] }.flatMap { $0 }
        return entries.compactMap { name, value in
            guard let info = value as? [String: Any] else { return nil }
            func percent(_ key: String) -> Int? {
                (info["device_batteryLevel" + key] as? String).flatMap { Int($0.filter(\.isNumber)) }
            }
            // 左右耳分开报电量的耳机，显示较低的那只
            let level = percent("Main") ?? [percent("Left"), percent("Right")].compactMap { $0 }.min()
            return BluetoothDevice(name: name, address: normalize(info["device_address"] as? String ?? ""),
                                   kind: kind(info["device_minorType"] as? String ?? ""), percent: level)
        }.sorted { $0.key < $1.key }
    }

    private static func kind(_ type: String) -> DeviceKind {
        let type = type.lowercased()
        func has(_ words: String...) -> Bool { words.contains { type.contains($0) } }
        if has("head", "speaker", "audio", "handsfree", "hands-free") { return .audio }
        if has("keyboard") { return .keyboard }
        if has("mouse", "trackpad", "pointing") { return .mouse }
        if has("gamepad", "joystick", "controller") { return .game }
        return .bluetooth
    }
}
