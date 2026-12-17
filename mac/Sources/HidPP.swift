import Foundation
import IOKit
import IOKit.hid

struct LogiReading {
    let location: UInt32
    let index: UInt8
    /// 空 = 沿用 USB 设备名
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
        let buffer = UnsafeMutablePointer<UInt8>.allocate(capacity: 64)
        var inbox: [[UInt8]] = []
        init(_ device: IOHIDDevice) { self.device = device }
        deinit { buffer.deallocate() }
    }

    static func readAll() -> [LogiReading] {
        let manager = IOHIDManagerCreate(kCFAllocatorDefault, IOOptionBits(kIOHIDOptionsTypeNone))
        let match: [String: Any] = [kIOHIDVendorIDKey: 0x046D, kIOHIDDeviceUsagePageKey: 0xFF00]
        IOHIDManagerSetDeviceMatching(manager, match as CFDictionary)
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
        guard let loc = IOHIDDeviceGetProperty(device, kIOHIDLocationIDKey as CFString) as? NSNumber,
              IOHIDDeviceOpen(device, IOOptionBits(kIOHIDOptionsTypeNone)) == kIOReturnSuccess else { return [] }
        let location = loc.uint32Value
        let channel = Channel(device)
        let context = Unmanaged.passUnretained(channel).toOpaque()
        IOHIDDeviceRegisterInputReportCallback(device, channel.buffer, 64, { context, _, _, _, _, report, length in
            guard let context = context, length >= 7 else { return }
            let channel = Unmanaged<Channel>.fromOpaque(context).takeUnretainedValue()
            channel.inbox.append(Array(UnsafeBufferPointer(start: report, count: Int(length))))
        }, context)
        IOHIDDeviceScheduleWithRunLoop(device, CFRunLoopGetCurrent(), HidPP.runMode.rawValue)
        defer {
            IOHIDDeviceUnscheduleFromRunLoop(device, CFRunLoopGetCurrent(), HidPP.runMode.rawValue)
            IOHIDDeviceClose(device, IOOptionBits(kIOHIDOptionsTypeNone))
        }

        // 0xFF = 直接用线连着的设备；1...6 = 接收器上的配对槽位
        // 有的新接收器自己也会回答 0xFF，但它身上没有电量也报不出名字，这时还要接着问配对槽位
        var direct: LogiReading?
        if call(channel, 0xFF, 0, 1, [0, 0, 0x5A]) != nil {
            let found = readDevice(channel, location, 0xFF)
            if found.battery.percent != nil || found.battery.charging || found.name != T("罗技设备") { return [found] }
            direct = found
        }
        var result: [LogiReading] = []
        for index in UInt8(1)...6 {
            if call(channel, index, 0, 1, [0, 0, 0x5A]) != nil {
                result.append(readDevice(channel, location, index))
            } else if let name = pairedName(channel, index) {
                result.append(LogiReading(location: location, index: index, name: name, battery: Battery(percent: nil, online: false)))
            }
        }
        if result.isEmpty, let direct = direct { return [direct] }
        return result
    }

    private func readDevice(_ ch: Channel, _ location: UInt32, _ dev: UInt8) -> LogiReading {
        func feature(_ id: UInt16) -> UInt8 {
            call(ch, dev, 0, 0, [UInt8(id >> 8), UInt8(id & 0xFF)])?[0] ?? 0
        }

        var name = T("罗技设备")
        let nameFeature = feature(0x0005)
        if nameFeature != 0, let length = call(ch, dev, nameFeature, 0, [])?[0] {
            var bytes: [UInt8] = []
            while bytes.count < Int(length) {
                guard let part = call(ch, dev, nameFeature, 1, [UInt8(bytes.count)]) else { break }
                let chunk = part.prefix(Int(length) - bytes.count).prefix { $0 != 0 }
                if chunk.isEmpty { break }
                bytes += chunk
            }
            if let text = String(bytes: bytes, encoding: .utf8), !text.isEmpty { name = text }
        }

        var battery = Battery()
        let unified = feature(0x1004)
        if unified != 0, let r = call(ch, dev, unified, 1, []) {
            battery.percent = Int(r[0])
            if r[0] == 0 {
                battery.approximate = true
                battery.percent = r[1] & 8 != 0 ? 90 : r[1] & 4 != 0 ? 50 : r[1] & 2 != 0 ? 20 : r[1] & 1 != 0 ? 5 : nil
            }
            battery.charging = r[2] == 1 || r[2] == 2
            return LogiReading(location: location, index: dev, name: name, battery: battery)
        }
        let legacy = feature(0x1000)
        if legacy != 0, let r = call(ch, dev, legacy, 0, []) {
            battery.percent = r[0] > 0 ? Int(r[0]) : nil
            battery.charging = [1, 2, 4].contains(r[2])
            return LogiReading(location: location, index: dev, name: name, battery: battery)
        }
        let voltage = feature(0x1001)
        if voltage != 0, let r = call(ch, dev, voltage, 0, []) {
            battery.percent = HidPP.percent(millivolts: Int(r[0]) << 8 | Int(r[1]))
            battery.approximate = true
            battery.charging = r[2] & 0x80 != 0
        }
        return LogiReading(location: location, index: dev, name: name, battery: battery)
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
        let short = body.count <= 6
        var message = [UInt8](repeating: 0, count: short ? 7 : 20)
        message[0] = short ? 0x10 : 0x11
        message.replaceSubrange(1..<(1 + body.count), with: body)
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
