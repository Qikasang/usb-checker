import DiskArbitration
import Foundation
import IOKit
import IOKit.hid

/// 从 IORegistry 读取 USB 设备。只读，不需要任何权限。
enum Scanner {
    static let vendors: [Int: String] = [
        0x046D: "Logitech 罗技", 0x045E: "Microsoft", 0x05AC: "Apple", 0x1532: "Razer 雷蛇", 0x1038: "SteelSeries 赛睿",
        0x0951: "Kingston 金士顿", 0x0781: "SanDisk 闪迪", 0x8087: "Intel", 0x0BDA: "Realtek 瑞昱", 0x1B1C: "Corsair 海盗船",
        0x3434: "Keychron", 0x05E3: "Genesys Logic", 0x2109: "VIA Labs", 0x054C: "Sony", 0x057E: "Nintendo",
        0x0909: "Audio-Technica 铁三角", 0x3837: "MCHOSE 迈从", 0x3554: "Compx", 0x04E8: "Samsung 三星",
    ]

    static func properties(_ entry: io_registry_entry_t) -> [String: Any] {
        var ref: Unmanaged<CFMutableDictionary>?
        guard IORegistryEntryCreateCFProperties(entry, &ref, kCFAllocatorDefault, 0) == KERN_SUCCESS,
              let dict = ref?.takeRetainedValue() as? [String: Any] else { return [:] }
        return dict
    }

    static func services(_ className: String) -> [[String: Any]] {
        var iterator: io_iterator_t = 0
        guard IOServiceGetMatchingServices(kIOMainPortDefault, IOServiceMatching(className), &iterator) == KERN_SUCCESS else { return [] }
        defer { IOObjectRelease(iterator) }
        var result: [[String: Any]] = []
        while true {
            let entry = IOIteratorNext(iterator)
            if entry == 0 { break }
            result.append(properties(entry))
            IOObjectRelease(entry)
        }
        return result
    }

    static func int(_ dict: [String: Any], _ key: String) -> Int? { (dict[key] as? NSNumber)?.intValue }

    /// locationID 的最高字节是总线，后面每 4 位是一层端口号。去掉最后一个非零位就是上级 Hub。
    static func lastPortShift(_ location: UInt32) -> UInt32? {
        var shift: UInt32 = 0
        while shift < 24 {
            if (location >> shift) & 0xF != 0 { return shift }
            shift += 4
        }
        return nil
    }

    static func speed(_ code: Int?) -> String {
        switch code {
        case 0: return "1.5 Mbps"
        case 1: return "12 Mbps"
        case 2: return "480 Mbps"
        case 3: return "5 Gbps"
        case 4: return "10 Gbps"
        case 5: return "20 Gbps"
        default: return ""
        }
    }

    static func scan() -> [Device] {
        // 0 号接口的类型决定设备图标
        var interfaceClass: [UInt32: (number: Int, cls: Int)] = [:]
        for itf in services("IOUSBHostInterface") {
            guard let loc = int(itf, "locationID"), let cls = int(itf, "bInterfaceClass") else { continue }
            let number = int(itf, "bInterfaceNumber") ?? 0
            let location = UInt32(truncatingIfNeeded: loc)
            if let old = interfaceClass[location], old.number <= number { continue }
            interfaceClass[location] = (number, cls)
        }

        var raw: [UInt32: [String: Any]] = [:]
        for dev in services("IOUSBHostDevice") {
            if let loc = int(dev, "locationID") { raw[UInt32(truncatingIfNeeded: loc)] = dev }
        }

        var built: [UInt32: Device] = [:]
        var ordered: [Device] = []
        // 父设备的 locationID 总比子设备小，从小到大就是树的先序遍历
        for location in raw.keys.sorted() {
            guard let p = raw[location] else { continue }
            var parent: Device?
            var port = 0
            if let shift = lastPortShift(location) {
                port = Int((location >> shift) & 0xF)
                parent = built[location & ~(UInt32(0xF) << shift)]
            }
            let vid = int(p, "idVendor") ?? 0
            let pid = int(p, "idProduct") ?? 0
            let ids = String(format: "%04X:%04X", vid, pid)
            let productName = (p["USB Product Name"] as? String) ?? (p["kUSBProductString"] as? String)
            let name = productName ?? T("USB 设备 {0}", ids)
            let vendorString = (p["USB Vendor Name"] as? String) ?? (p["kUSBVendorString"] as? String) ?? ""
            let vendor = vendors[vid].map(Lang.vendor) ?? vendorString
            let isHub = int(p, "bDeviceClass") == 9
            let speedText = speed(int(p, "Device Speed") ?? int(p, "USBSpeed").flatMap { [1: 1, 2: 0, 3: 2, 4: 3, 5: 4, 6: 5][$0] })

            var kind: DeviceKind = .other
            if isHub {
                kind = .hub
            } else {
                switch interfaceClass[location]?.cls {
                case 1: kind = .audio
                case 7: kind = .printer
                case 8: kind = .storage
                case 14: kind = .camera
                case 0xE0: kind = .bluetooth
                default: break
                }
            }

            var props = [Prop(key: T("名称"), value: name)]
            if !vendor.isEmpty { props.append(Prop(key: T("厂商"), value: vendor)) }
            props.append(Prop(key: "VID:PID", value: ids))
            if !speedText.isEmpty { props.append(Prop(key: T("连接速度"), value: speedText)) }
            if port > 0 { props.append(Prop(key: T("端口"), value: "\(port)")) }
            if let bcd = int(p, "bcdUSB") {
                props.append(Prop(key: T("设备 USB 版本"), value: "USB \(bcd >> 8).\((bcd >> 4) & 0xF)"))
            }
            props.append(Prop(key: T("位置编号"), value: String(format: "0x%08X", location)))

            let device = Device(key: "usb:\(location)", name: name, vendor: vendor, prefKey: "USB|\(ids)|\(productName ?? "")",
                                port: port, speedText: speedText, isHub: isHub,
                                depth: parent.map { $0.depth + 1 } ?? 0, kind: kind, props: props)
            device.parent = parent
            built[location] = device
            ordered.append(device)
        }
        return ordered
    }

    /// U 盘和移动硬盘开机以来读写的总字节数，按所在 USB 设备的位置编号返回。
    static func diskBytes() -> [UInt32: DiskBytes] {
        var iterator: io_iterator_t = 0
        guard IOServiceGetMatchingServices(kIOMainPortDefault, IOServiceMatching("IOBlockStorageDriver"), &iterator) == KERN_SUCCESS else { return [:] }
        defer { IOObjectRelease(iterator) }
        var result: [UInt32: DiskBytes] = [:]
        while true {
            let entry = IOIteratorNext(iterator)
            if entry == 0 { break }
            defer { IOObjectRelease(entry) }
            let options = IOOptionBits(kIORegistryIterateRecursively | kIORegistryIterateParents)
            guard let location = IORegistryEntrySearchCFProperty(entry, kIOServicePlane, "locationID" as CFString, kCFAllocatorDefault, options) as? NSNumber,
                  let statistics = properties(entry)["Statistics"] as? [String: Any] else { continue }
            var bytes = result[location.uint32Value] ?? DiskBytes()
            bytes.read += int(statistics, "Bytes (Read)") ?? 0
            bytes.written += int(statistics, "Bytes (Write)") ?? 0
            result[location.uint32Value] = bytes
        }
        return result
    }

    /// USB 硬盘和存储卡上已挂载的分区，按所在 USB 设备的位置编号返回。
    static func volumes() -> [UInt32: [VolumeInfo]] {
        guard let session = DASessionCreate(kCFAllocatorDefault) else { return [:] }
        let keys: [URLResourceKey] = [.volumeNameKey, .volumeTotalCapacityKey, .volumeAvailableCapacityKey, .volumeIsLocalKey]
        let urls = FileManager.default.mountedVolumeURLs(includingResourceValuesForKeys: keys, options: [.skipHiddenVolumes]) ?? []
        let options = IOOptionBits(kIORegistryIterateRecursively | kIORegistryIterateParents)
        var result: [UInt32: [VolumeInfo]] = [:]
        for url in urls {
            guard let values = try? url.resourceValues(forKeys: Set(keys)), values.volumeIsLocal == true,
                  let total = values.volumeTotalCapacity, total > 0, let free = values.volumeAvailableCapacity,
                  let disk = DADiskCreateFromVolumePath(kCFAllocatorDefault, session, url as CFURL) else { continue }
            let media = DADiskCopyIOMedia(disk)
            guard media != 0 else { continue }
            defer { IOObjectRelease(media) }
            guard let location = IORegistryEntrySearchCFProperty(media, kIOServicePlane, "locationID" as CFString, kCFAllocatorDefault, options) as? NSNumber
            else { continue }
            result[location.uint32Value, default: []].append(VolumeInfo(name: values.volumeName ?? url.lastPathComponent, total: total, free: free))
        }
        return result
    }

    /// 苹果自家蓝牙键鼠等设备的电量，按产品名返回。
    static func systemBatteries() -> [String: Int] {
        var result: [String: Int] = [:]
        for p in services("AppleDeviceManagementHIDEventService") {
            if let name = p["Product"] as? String, let percent = int(p, "BatteryPercent") { result[name] = percent }
        }
        return result
    }
}
