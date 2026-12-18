import Foundation
import IOKit
import IOKit.hid
import JavaScriptCore

/// 运行 Battery Hub（github.com/battery-hub/battery-hub，MIT 许可）的 HID 电量驱动，和 Windows 版的 BatteryHubJs 一样。
/// 驱动是 Battery Hub 原样的 JavaScript（vendor/battery-hub/bundle.js），用系统自带的 JavaScriptCore 运行；
/// runtime.js 代替它要的 Node 和 node-hid。收发照 hidapi 在 Mac 上的规矩：读到的报文没有报文号时不补；
/// 写的报文开头是 0 时去掉它再发。要在后台线程上调用，因为它会同步等待应答。
/// Battery Hub 驱动读写设备用的接口，出错时的说明和 node-hid 一样（驱动靠它判断）
protocol BatteryHubHost: AnyObject {
    func open(_ path: String) throws -> Int
    func read(_ handle: Int, _ ms: Int) throws -> [UInt8]
    func write(_ handle: Int, _ report: [UInt8]) throws
    func sendFeature(_ handle: Int, _ report: [UInt8]) throws
    func getFeature(_ handle: Int, _ id: Int, _ length: Int) throws -> [UInt8]
}

enum BatteryHub {
    typealias Report = [UInt8]

    struct Channel {
        let path: String
        let usagePage: Int
        let usage: Int
        let interface: Int?
    }

    struct Device {
        let vendorId: Int
        let productId: Int
        let product: String
        let channels: [Channel]

        var json: String {
            let list: [[String: Any]] = channels.map {
                var c: [String: Any] = ["path": $0.path, "usagePage": $0.usagePage, "usage": $0.usage]
                if let i = $0.interface { c["interface"] = i }
                return c
            }
            let object: [String: Any] = ["vendorId": vendorId, "productId": productId, "product": product, "channels": list]
            let data = (try? JSONSerialization.data(withJSONObject: object)) ?? Data("{}".utf8)
            return String(decoding: data, as: UTF8.self)
        }
    }

    typealias Host = BatteryHubHost

    struct HostError: Error { let message: String }

    private static let scripts: [(String, String)] = ["runtime", "bundle"].compactMap { name in
        guard let url = Bundle.main.url(forResource: name, withExtension: "js", subdirectory: "battery-hub"),
              let text = try? String(contentsOf: url, encoding: .utf8) else { return nil }
        return (text, name + ".js")
    }

    private static let detectLock = NSLock()
    private static var detector: JSContext?

    /// Battery Hub 有没有能读这个设备的驱动，有就返回驱动名。不碰设备。
    static func detect(_ device: Device) -> String? {
        detectLock.lock()
        defer { detectLock.unlock() }
        if detector == nil { detector = context(nil) }
        guard let ctx = detector else { return nil }
        ctx.exception = nil
        ctx.setObject(device.json, forKeyedSubscript: "__ld" as NSString)
        let id = ctx.evaluateScript("BatteryHub.detect(JSON.parse(__ld))")
        return id?.isString == true ? id?.toString() : nil
    }

    /// 用驱动读电量。设备休眠、关机或不回答时返回 nil。
    static func read(_ device: Device, _ driver: String, _ host: Host) -> VendorBattery.Level? {
        guard let ctx = context(host) else { return nil }
        ctx.setObject(device.json, forKeyedSubscript: "__ld" as NSString)
        ctx.setObject(driver, forKeyedSubscript: "__driver" as NSString)
        ctx.evaluateScript("BatteryHub.run(JSON.parse(__ld), __driver)")
        ctx.evaluateScript("0") // 万一还有没跑完的异步步骤
        guard let r = ctx.evaluateScript("BatteryHub.result"), r.isObject,
              let capacity = r.forProperty("capacity"), capacity.isNumber else { return nil }
        let percent = Int(capacity.toDouble().rounded())
        let charging = r.forProperty("charging")?.isBoolean == true && r.forProperty("charging")!.toBool()
        guard (0...100).contains(percent) else { return nil }
        if percent > 0 { return VendorBattery.Level(percent: percent, charging: charging) }
        return charging ? VendorBattery.Level(percent: nil, charging: true) : nil
    }

    private static func context(_ host: Host?) -> JSContext? {
        guard scripts.count == 2 else { return nil }
        let ctx: JSContext = JSContext()
        let api = JSValue(newObjectIn: ctx)!
        func fail(_ message: String) -> Any {
            if let c = JSContext.current() { c.exception = JSValue(newErrorFromMessage: message, in: c) }
            return NSNull()
        }
        func bytes(_ v: JSValue) -> Report { (v.toArray() ?? []).map { UInt8(truncatingIfNeeded: ($0 as? NSNumber)?.intValue ?? 0) } }
        func array(_ r: Report) -> Any { r.map { NSNumber(value: $0) } }
        func run(_ body: (Host) throws -> Any) -> Any {
            guard let host = host else { return fail("cannot open device") }
            do { return try body(host) } catch let e as HostError { return fail(e.message) } catch { return fail("\(error)") }
        }
        let open: @convention(block) (JSValue) -> Any = { p in run { try $0.open(p.toString()) } }
        let read: @convention(block) (JSValue, JSValue) -> Any = { h, ms in run { array(try $0.read(Int(h.toInt32()), max(0, Int(ms.toInt32())))) } }
        let write: @convention(block) (JSValue, JSValue) -> Any = { h, b in run { let r = bytes(b); try $0.write(Int(h.toInt32()), r); return r.count } }
        let send: @convention(block) (JSValue, JSValue) -> Any = { h, b in run { let r = bytes(b); try $0.sendFeature(Int(h.toInt32()), r); return r.count } }
        let get: @convention(block) (JSValue, JSValue, JSValue) -> Any = { h, id, n in
            run { array(try $0.getFeature(Int(h.toInt32()), Int(id.toInt32()), Int(n.toInt32()))) }
        }
        let sleep: @convention(block) (JSValue) -> Void = { ms in Thread.sleep(forTimeInterval: min(10, max(0, ms.toDouble()) / 1000)) }
        api.setObject(open, forKeyedSubscript: "open" as NSString)
        api.setObject(read, forKeyedSubscript: "read" as NSString)
        api.setObject(write, forKeyedSubscript: "write" as NSString)
        api.setObject(send, forKeyedSubscript: "sendFeature" as NSString)
        api.setObject(get, forKeyedSubscript: "getFeature" as NSString)
        api.setObject(sleep, forKeyedSubscript: "sleep" as NSString)
        ctx.setObject(api, forKeyedSubscript: "__host" as NSString)
        for (text, name) in scripts { ctx.evaluateScript(text, withSourceURL: URL(fileURLWithPath: name)) }
        return ctx.exception == nil ? ctx : nil
    }

    // MARK: 本机设备

    /// skip：别的代码已经在读的 USB 设备（位置号）
    static func readAll(skipping skip: Set<UInt32>) -> [LogiReading] {
        let manager = IOHIDManagerCreate(kCFAllocatorDefault, IOOptionBits(kIOHIDOptionsTypeNone))
        IOHIDManagerSetDeviceMatching(manager, nil)
        guard let devices = IOHIDManagerCopyDevices(manager) as? Set<IOHIDDevice> else { return [] }
        var groups: [UInt32: [IOHIDDevice]] = [:]
        for device in devices {
            guard IOHIDDeviceGetProperty(device, kIOHIDTransportKey as CFString) as? String == "USB" else { continue }
            let location = UInt32(truncatingIfNeeded: number(device, kIOHIDLocationIDKey))
            if location == 0 || skip.contains(location) { continue }
            groups[location, default: []].append(device)
        }
        var jobs: [(UInt32, Device, String, [String: IOHIDDevice])] = []
        for (location, list) in groups {
            var channels: [Channel] = [], byPath: [String: IOHIDDevice] = [:]
            for (i, device) in list.enumerated() {
                let pairs = IOHIDDeviceGetProperty(device, kIOHIDDeviceUsagePairsKey as CFString) as? [[String: Any]] ?? []
                for (j, pair) in pairs.enumerated() {
                    let path = "\(location)/\(i)/\(j)"
                    byPath[path] = device
                    channels.append(Channel(path: path, usagePage: (pair[kIOHIDDeviceUsagePageKey] as? NSNumber)?.intValue ?? 0,
                                            usage: (pair[kIOHIDDeviceUsageKey] as? NSNumber)?.intValue ?? 0, interface: interfaceNumber(device)))
                }
            }
            let first = list[0]
            let device = Device(vendorId: number(first, kIOHIDVendorIDKey), productId: number(first, kIOHIDProductIDKey),
                                product: list.compactMap { IOHIDDeviceGetProperty($0, kIOHIDProductKey as CFString) as? String }.first ?? "", channels: channels)
            if let driver = detect(device) { jobs.append((location, device, driver, byPath)) }
        }
        var results = [LogiReading?](repeating: nil, count: jobs.count)
        let lock = NSLock()
        DispatchQueue.concurrentPerform(iterations: jobs.count) { i in
            let (location, device, driver, byPath) = jobs[i]
            let host = MacHost(byPath)
            let level = read(device, driver, host)
            host.close()
            let battery = Battery(percent: level?.percent, charging: level?.charging ?? false, approximate: false, online: level != nil)
            lock.lock()
            results[i] = LogiReading(location: location, index: 0, name: nil, battery: battery)
            lock.unlock()
        }
        return results.compactMap { $0 }
    }

    private static func number(_ device: IOHIDDevice, _ key: String) -> Int {
        (IOHIDDeviceGetProperty(device, key as CFString) as? NSNumber)?.intValue ?? 0
    }

    private static func interfaceNumber(_ device: IOHIDDevice) -> Int? {
        let service = IOHIDDeviceGetService(device)
        guard service != 0 else { return nil }
        let value = IORegistryEntrySearchCFProperty(service, kIOServicePlane, "bInterfaceNumber" as CFString, kCFAllocatorDefault,
                                                    IOOptionBits(kIORegistryIterateRecursively | kIORegistryIterateParents))
        return (value as? NSNumber)?.intValue
    }

    /// 一个 USB 设备的 HID 接口。同一个接口的几个用途共用一个句柄。
    final class MacHost: Host {
        private static let mode = CFRunLoopMode.defaultMode!
        private static let capacity = 1024

        private final class Handle {
            let device: IOHIDDevice
            let buffer = UnsafeMutablePointer<UInt8>.allocate(capacity: MacHost.capacity)
            var inbox: [Report] = []
            init(_ device: IOHIDDevice) { self.device = device }
            deinit { buffer.deallocate() }
        }

        private let byPath: [String: IOHIDDevice]
        private var handles: [Handle] = []

        init(_ byPath: [String: IOHIDDevice]) { self.byPath = byPath }

        func open(_ path: String) throws -> Int {
            guard let device = byPath[path] else { throw HostError(message: "cannot open device") }
            if let i = handles.firstIndex(where: { $0.device === device }) { return i }
            guard IOHIDDeviceOpen(device, IOOptionBits(kIOHIDOptionsTypeNone)) == kIOReturnSuccess else { throw HostError(message: "cannot open device") }
            let handle = Handle(device)
            IOHIDDeviceRegisterInputReportCallback(device, handle.buffer, MacHost.capacity, { context, _, _, _, _, report, length in
                guard let context = context else { return }
                let bytes = Array(UnsafeBufferPointer(start: report, count: Int(length)))
                let h = Unmanaged<Handle>.fromOpaque(context).takeUnretainedValue()
                if h.inbox.count >= 256 { h.inbox.removeFirst() }
                h.inbox.append(bytes)
            }, Unmanaged.passUnretained(handle).toOpaque())
            IOHIDDeviceScheduleWithRunLoop(device, CFRunLoopGetCurrent(), MacHost.mode.rawValue)
            handles.append(handle)
            return handles.count - 1
        }

        private func get(_ i: Int) throws -> Handle {
            guard handles.indices.contains(i) else { throw HostError(message: "device not open") }
            return handles[i]
        }

        func read(_ i: Int, _ ms: Int) throws -> Report {
            let h = try get(i)
            let deadline = Date().addingTimeInterval(Double(ms) / 1000)
            repeat {
                CFRunLoopRunInMode(MacHost.mode, h.inbox.isEmpty ? min(0.01, max(0, deadline.timeIntervalSinceNow)) : 0, true)
                if !h.inbox.isEmpty { return h.inbox.removeFirst() }
            } while Date() < deadline
            return []
        }

        private func set(_ h: Handle, _ type: IOHIDReportType, _ report: Report) -> Bool {
            guard let id = report.first else { return false }
            let body = id == 0 ? Array(report.dropFirst()) : report
            return IOHIDDeviceSetReport(h.device, type, CFIndex(id), body, body.count) == kIOReturnSuccess
        }

        func write(_ i: Int, _ report: Report) throws {
            guard set(try get(i), kIOHIDReportTypeOutput, report) else { throw HostError(message: "Cannot write to hid device") }
        }

        func sendFeature(_ i: Int, _ report: Report) throws {
            guard set(try get(i), kIOHIDReportTypeFeature, report) else { throw HostError(message: "could not send feature report to device") }
        }

        func getFeature(_ i: Int, _ id: Int, _ length: Int) throws -> Report {
            let h = try get(i)
            var body = Report(repeating: 0, count: max(1, id == 0 ? length - 1 : length))
            var got = CFIndex(body.count)
            guard IOHIDDeviceGetReport(h.device, kIOHIDReportTypeFeature, CFIndex(id), &body, &got) == kIOReturnSuccess else {
                throw HostError(message: "could not get feature report from device")
            }
            let data = Array(body.prefix(max(0, got)))
            return id == 0 ? [0] + data : data
        }

        func close() {
            for h in handles {
                IOHIDDeviceUnscheduleFromRunLoop(h.device, CFRunLoopGetCurrent(), MacHost.mode.rawValue)
                IOHIDDeviceClose(h.device, IOOptionBits(kIOHIDOptionsTypeNone))
            }
            handles.removeAll()
        }
    }

    // MARK: 自检

    /// 模拟一个 Cooler Master MM712 接收器，看驱动能不能读出来
    static func selfCheck() -> String {
        let device = Device(vendorId: 0x2516, productId: 0x01B7, product: "MM712", channels: [Channel(path: "fake", usagePage: 0xFF0A, usage: 1, interface: 3)])
        guard let driver = detect(device) else { return "no driver" }
        let level = read(device, driver, FakeHost())
        return "\(driver) \(level?.percent.map(String.init) ?? "-")% \(level?.charging == true ? "charging" : "")".trimmingCharacters(in: .whitespaces)
    }

    private final class FakeHost: Host {
        var inbox: [Report] = []
        func open(_ path: String) throws -> Int { 0 }
        func read(_ handle: Int, _ ms: Int) throws -> Report {
            if !inbox.isEmpty { return inbox.removeFirst() }
            Thread.sleep(forTimeInterval: Double(min(ms, 10)) / 1000)
            return []
        }
        func write(_ handle: Int, _ report: Report) throws {
            guard report.count >= 3, report[1] == 0x46, report[2] == 0x81 else { return }
            var r = Report(repeating: 0, count: 64)
            r[0] = 0x47; r[1] = 0x81; r[10] = 77; r[11] = 1
            inbox.append(r)
        }
        func sendFeature(_ handle: Int, _ report: Report) throws {}
        func getFeature(_ handle: Int, _ id: Int, _ length: Int) throws -> Report { Report(repeating: 0, count: length) }
    }
}
