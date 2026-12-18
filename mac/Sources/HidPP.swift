import Foundation
import IOKit
import IOKit.hid

struct LogiReading {
    /// 对应 Device.key："usb:<location>" 或 "hid:<product>"
    let deviceKey: String
    let index: UInt8
    /// 空 = 沿用设备原名
    var name: String?
    var battery: Battery
}

/// 罗技 HID++ 协议。只发查询命令，不改设备的任何设置。要在后台线程上调用，因为它会同步等待应答。
final class HidPP {
    private static let runMode = CFRunLoopMode.defaultMode!
    private let softwareId: UInt8 = 0x0B
    private let timeout: TimeInterval = 0.6

    private final class Channel {
        let device: IOHIDDevice
        let longOnly: Bool
        let buffer = UnsafeMutablePointer<UInt8>.allocate(capacity: 64)
        var inbox: [[UInt8]] = []
        init(_ device: IOHIDDevice, longOnly: Bool) {
            self.device = device
            self.longOnly = longOnly
        }
        deinit { buffer.deallocate() }
    }

    static func readAll() -> [LogiReading] {
        let manager = IOHIDManagerCreate(kCFAllocatorDefault, IOOptionBits(kIOHIDOptionsTypeNone))
        let matches: [[String: Any]] = [
            [kIOHIDVendorIDKey: 0x046D, kIOHIDDeviceUsagePageKey: 0xFF00],
            [kIOHIDVendorIDKey: 0x046D, kIOHIDDeviceUsagePageKey: 0xFF43],
        ]
        IOHIDManagerSetDeviceMatchingMultiple(manager, matches as CFArray)
        guard let devices = IOHIDManagerCopyDevices(manager) as? Set<IOHIDDevice> else { return [] }
        var result: [LogiReading] = []
        for device in devices {
            // 耳机另外读，见 VendorBattery
            if let product = IOHIDDeviceGetProperty(device, kIOHIDProductIDKey as CFString) as? NSNumber, VendorBattery.logitechHeadsets[product.intValue] != nil { continue }
            result += HidPP().read(device)
        }
        return result
    }

    private func read(_ device: IOHIDDevice) -> [LogiReading] {
        let transport = IOHIDDeviceGetProperty(device, kIOHIDTransportKey as CFString) as? String ?? ""
        let isBluetooth = transport.hasPrefix("Bluetooth")
        let deviceKey: String
        if isBluetooth {
            guard let product = IOHIDDeviceGetProperty(device, kIOHIDProductKey as CFString) as? String, !product.isEmpty else { return [] }
            deviceKey = "hid:\(product)"
        } else {
            guard let loc = IOHIDDeviceGetProperty(device, kIOHIDLocationIDKey as CFString) as? NSNumber else { return [] }
            deviceKey = "usb:\(loc.uint32Value)"
        }
        guard IOHIDDeviceOpen(device, IOOptionBits(kIOHIDOptionsTypeNone)) == kIOReturnSuccess else { return [] }
        let channel = Channel(device, longOnly: isBluetooth)
        let context = Unmanaged.passUnretained(channel).toOpaque()
        IOHIDDeviceRegisterInputReportCallback(device, channel.buffer, 64, { context, _, _, _, reportID, report, length in
            guard let context = context, length > 0 else { return }
            let raw = Array(UnsafeBufferPointer(start: report, count: Int(length)))
            guard let full = HidPP.normalizeReport(raw, reportID: reportID) else { return }
            let channel = Unmanaged<Channel>.fromOpaque(context).takeUnretainedValue()
            channel.inbox.append(full)
        }, context)
        IOHIDDeviceScheduleWithRunLoop(device, CFRunLoopGetCurrent(), HidPP.runMode.rawValue)
        defer {
            IOHIDDeviceUnscheduleFromRunLoop(device, CFRunLoopGetCurrent(), HidPP.runMode.rawValue)
            IOHIDDeviceClose(device, IOOptionBits(kIOHIDOptionsTypeNone))
        }

        // 0xFF = 直连设备（有线或 BLE）；1...6 = 接收器上的配对槽位
        // 有的新接收器自己也会回答 0xFF，但它身上没有电量也报不出名字，这时还要接着问配对槽位
        var direct: LogiReading?
        if call(channel, 0xFF, 0, 1, [0, 0, 0x5A]) != nil {
            let found = readDevice(channel, deviceKey, 0xFF, keepName: !isBluetooth)
            if isBluetooth || found.battery.percent != nil || found.battery.charging || found.name != T("罗技设备") { return [found] }
            direct = found
        }
        if isBluetooth {
            // 部分 BLE 设备使用 0x00 或 0x01 作为直连索引
            for dev: UInt8 in [0x00, 0x01] {
                if call(channel, dev, 0, 1, [0, 0, 0x5A]) != nil {
                    return [readDevice(channel, deviceKey, dev, keepName: false)]
                }
            }
            return [LogiReading(deviceKey: deviceKey, index: 0xFF, name: nil, battery: Battery(percent: nil, online: false))]
        }
        var result: [LogiReading] = []
        for index in UInt8(1)...6 {
            if call(channel, index, 0, 1, [0, 0, 0x5A]) != nil {
                result.append(readDevice(channel, deviceKey, index, keepName: true))
            } else if let name = pairedName(channel, index) {
                result.append(LogiReading(deviceKey: deviceKey, index: index, name: name, battery: Battery(percent: nil, online: false)))
            }
        }
        if result.isEmpty, let direct = direct { return [direct] }
        return result
    }

    private func readDevice(_ ch: Channel, _ deviceKey: String, _ dev: UInt8, keepName: Bool) -> LogiReading {
        func feature(_ id: UInt16) -> UInt8 {
            call(ch, dev, 0, 0, [UInt8(id >> 8), UInt8(id & 0xFF)])?[0] ?? 0
        }

        var name: String?
        if keepName {
            var resolved = T("罗技设备")
            let nameFeature = feature(0x0005)
            if nameFeature != 0, let length = call(ch, dev, nameFeature, 0, [])?[0] {
                var bytes: [UInt8] = []
                while bytes.count < Int(length) {
                    guard let part = call(ch, dev, nameFeature, 1, [UInt8(bytes.count)]) else { break }
                    let chunk = part.prefix(Int(length) - bytes.count).prefix { $0 != 0 }
                    if chunk.isEmpty { break }
                    bytes += chunk
                }
                if let text = String(bytes: bytes, encoding: .utf8), !text.isEmpty { resolved = text }
            }
            name = resolved
        }

        var battery = Battery()
        let unified = feature(0x1004)
        if unified != 0, let r = call(ch, dev, unified, 1, []) {
            battery = HidPP.parseBattery(feature: 0x1004, reply: r)
        } else {
            let legacy = feature(0x1000)
            if legacy != 0, let r = call(ch, dev, legacy, 0, []) {
                battery = HidPP.parseBattery(feature: 0x1000, reply: r)
            } else {
                let voltage = feature(0x1001)
                if voltage != 0, let r = call(ch, dev, voltage, 0, []) {
                    battery = HidPP.parseBattery(feature: 0x1001, reply: r)
                }
            }
        }
        return LogiReading(deviceKey: deviceKey, index: dev, name: name, battery: battery)
    }

    static func parseBattery(feature: UInt16, reply r: [UInt8]) -> Battery {
        var battery = Battery()
        switch feature {
        case 0x1004:
            battery.percent = Int(r[0])
            if r[0] == 0 {
                battery.approximate = true
                battery.percent = r[1] & 8 != 0 ? 90 : r[1] & 4 != 0 ? 50 : r[1] & 2 != 0 ? 20 : r[1] & 1 != 0 ? 5 : nil
            }
            battery.charging = r[2] == 1 || r[2] == 2
        case 0x1000:
            battery.percent = r[0] > 0 ? Int(r[0]) : nil
            battery.charging = [1, 2, 4].contains(r[2])
        case 0x1001:
            battery.percent = percent(millivolts: Int(r[0]) << 8 | Int(r[1]))
            battery.approximate = true
            battery.charging = r[2] & 0x80 != 0
        default:
            break
        }
        return battery
    }

    static func buildMessage(_ body: [UInt8], longOnly: Bool) -> [UInt8] {
        let short = !longOnly && body.count <= 6
        var message = [UInt8](repeating: 0, count: short ? 7 : 20)
        message[0] = short ? 0x10 : 0x11
        let count = min(body.count, message.count - 1)
        message.replaceSubrange(1..<(1 + count), with: body.prefix(count))
        return message
    }

    /// 过滤复合设备上的普通键鼠报文，并在系统剥离报文号时补回 reportID。
    static func normalizeReport(_ raw: [UInt8], reportID: UInt32) -> [UInt8]? {
        let id = UInt8(truncatingIfNeeded: reportID)
        let full = (id == 0x10 || id == 0x11) && raw.first != id ? [id] + raw : raw
        guard full.count >= 7, full[0] == 0x10 || full[0] == 0x11 else { return nil }
        return full
    }

    private static func percent(millivolts mv: Int) -> Int {
        let curve = [(4180, 100), (4060, 90), (3970, 80), (3900, 70), (3840, 60), (3800, 50), (3770, 40), (3740, 30), (3700, 20), (3650, 10), (3500, 2), (3300, 0)]
        if mv >= curve[0].0 { return 100 }
        for i in 1..<curve.count where mv >= curve[i].0 {
            return curve[i].1 + (mv - curve[i].0) * (curve[i - 1].1 - curve[i].1) / (curve[i - 1].0 - curve[i].0)
        }
        return 0
    }

    // MARK: 收发

    private func send(_ ch: Channel, _ body: [UInt8]) -> Bool {
        let message = HidPP.buildMessage(body, longOnly: ch.longOnly)
        ch.inbox.removeAll()
        return IOHIDDeviceSetReport(ch.device, kIOHIDReportTypeOutput, CFIndex(message[0]), message, message.count) == kIOReturnSuccess
    }

    private func wait(_ ch: Channel, ok: ([UInt8]) -> Bool, error: ([UInt8]) -> Bool) -> [UInt8]? {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            CFRunLoopRunInMode(HidPP.runMode, 0.02, true)
            while !ch.inbox.isEmpty {
                let m = ch.inbox.removeFirst()
                if error(m) { return nil }
                if ok(m) { return m }
            }
        }
        return nil
    }

    /// HID++ 2.0 调用，返回 16 字节参数；设备不在线或不支持时返回 nil。
    private func call(_ ch: Channel, _ dev: UInt8, _ feature: UInt8, _ function: UInt8, _ args: [UInt8]) -> [UInt8]? {
        let fs = function << 4 | softwareId
        guard send(ch, [dev, feature, fs] + args) else { return nil }
        guard let m = wait(ch,
                           ok: { $0[1] == dev && $0[2] == feature && $0[3] == fs },
                           error: { $0[1] == dev && ($0[2] == 0x8F || $0[2] == 0xFF) && $0[3] == feature && $0[4] == fs })
        else { return nil }
        let params = Array(m.dropFirst(4).prefix(16))
        return params + [UInt8](repeating: 0, count: 16 - params.count)
    }

    /// 接收器里保存的配对设备名（只读寄存器 0xB5），设备关机时也能读到。
    private func pairedName(_ ch: Channel, _ index: UInt8) -> String? {
        let sub = 0x40 + index - 1
        guard send(ch, [0xFF, 0x83, 0xB5, sub, 0, 0]),
              let m = wait(ch,
                           ok: { $0.count >= 20 && $0[0] == 0x11 && $0[1] == 0xFF && $0[2] == 0x83 && $0[3] == 0xB5 && $0[4] == sub },
                           error: { $0[1] == 0xFF && $0[2] == 0x8F && $0[3] == 0x83 && $0[4] == 0xB5 })
        else { return nil }
        let name = String(bytes: m[6..<(6 + min(Int(m[5]), 14))], encoding: .utf8)?
            .trimmingCharacters(in: CharacterSet(charactersIn: "\0 "))
        return (name ?? "").isEmpty ? nil : name
    }
}
