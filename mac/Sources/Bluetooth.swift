import Foundation

/// 一台已连接的蓝牙设备。数据来自系统自带的 system_profiler，不需要蓝牙权限。
struct BluetoothDevice: Equatable {
    let name: String
    let address: String
    let kind: DeviceKind
    let percent: Int?
    /// 左耳、右耳、充电盒分开报电量的耳机（比如 AirPods），三项分别是多少；其他设备为空
    var parts: [Int?]? = nil

    var key: String { "bt:" + (address.isEmpty ? name : address) }

    /// 先比地址，再比名字：用户给键盘改过名时，系统两处的名字可能不同
    func matches(address other: String?, name product: String) -> Bool {
        if let other = other, !other.isEmpty, !address.isEmpty { return other == address }
        return product == name
    }

    static func normalize(_ address: String) -> String { address.uppercased().filter(\.isHexDigit) }

    /// BLE 设备把 MAC 放在 DeviceAddress，SerialNumber 是硬件序列号；经典蓝牙可能只放在 SerialNumber。
    static func hidAddress(deviceAddress: String?, serialNumber: String?) -> String? {
        [deviceAddress, serialNumber].compactMap { $0 }.map(normalize).first { !$0.isEmpty }
    }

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
            // 左右耳分开报电量的耳机：总电量取较低的那只，左、右、盒子也分别显示
            let buds = [percent("Left"), percent("Right"), percent("Case")]
            let level = percent("Main") ?? buds[0...1].compactMap { $0 }.min()
            return BluetoothDevice(name: name, address: normalize(info["device_address"] as? String ?? ""),
                                   kind: kind(info["device_minorType"] as? String ?? ""), percent: level,
                                   parts: buds[0...1].contains { $0 != nil } ? buds : nil)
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
