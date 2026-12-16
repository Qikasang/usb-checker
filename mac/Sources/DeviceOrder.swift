import Foundation

/// 用户拖出来的设备顺序，主窗口和侧边栏共用，做法和 Windows 版一样。没排过的设备（例如新插上的、集线器）留在原来的位置。
/// 每一项是 [key, prefKey]：key 精确到接口，换了接口后靠 prefKey 认出同一种设备。
enum DeviceOrder {
    private static func rank(_ order: [[String]], _ device: Device) -> Int? {
        order.firstIndex { $0.first == device.key } ?? order.firstIndex { $0.last == device.prefKey }
    }

    static func sort(_ order: [[String]], _ devices: [Device]) -> [Device] {
        let known = devices.enumerated().compactMap { place, device in rank(order, device).map { (place: place, rank: $0, device: device) } }
        var result = devices
        let sorted = known.sorted { ($0.rank, $0.place) < ($1.rank, $1.place) }
        for (slot, item) in zip(known, sorted) { result[slot.place] = item.device }
        return result
    }

    /// 先序排列的设备树：只在同一个集线器下面互换，子设备跟着上级走
    static func sortTree(_ order: [[String]], _ devices: [Device]) -> [Device] {
        let children = Dictionary(grouping: devices) { $0.parent?.key ?? "" }
        var result: [Device] = []
        func add(_ key: String) {
            for device in sort(order, children[key] ?? []) {
                result.append(device)
                add(device.key)
            }
        }
        add("")
        return result
    }

    /// 记住这些设备的新顺序。它们只在自己原来占的位置之间互换，不影响和其他设备的先后。
    static func remember(_ order: [[String]], _ devices: [Device]) -> [[String]] {
        let places = Set(devices.compactMap { rank(order, $0) }).sorted()
        var result = order
        for (index, device) in devices.enumerated() {
            let item = [device.key, device.prefKey]
            if index < places.count { result[places[index]] = item } else { result.append(item) }
        }
        return result
    }
}
