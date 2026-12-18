import Foundation
import IOKit
import IOKit.hid

/// 罗技以外的键鼠、耳机和手柄电量。和 Windows 版的 VendorBattery 一一对应，资料来源也写在那边。
/// 只对协议已公开的型号发「查询电量」命令，不改任何设置；应答核对不上就当没读到，不猜。
/// 报文都带开头的报文号，没有报文号的设备那一位是 0。要在后台线程上调用，因为它会同步等待应答。
enum VendorBattery {
    /// percent 为空 = 正在充电，但设备这时报不出电量
    struct Level: Equatable {
        var percent: Int?
        var charging: Bool
        var approximate = false
        /// 真无线耳机的左耳、右耳、充电盒，0 = 没读到
        var parts: [Int]? = nil
    }

    typealias Report = [UInt8]

    private struct Model {
        let vendor: Int
        /// 空 = 这个厂商的所有型号
        let products: Set<Int>
        /// 0 = 不限
        var usagePage = 0
        let read: (Channel, Int) -> Level?
    }

    static func readAll() -> [LogiReading] {
        let manager = IOHIDManagerCreate(kCFAllocatorDefault, IOOptionBits(kIOHIDOptionsTypeNone))
        let vendors = Set(models.map(\.vendor)).map { [kIOHIDVendorIDKey: $0] }
        IOHIDManagerSetDeviceMatchingMultiple(manager, vendors as CFArray)
        guard let devices = IOHIDManagerCopyDevices(manager) as? Set<IOHIDDevice> else { return [] }
        var result: [UInt32: LogiReading] = [:]
        for device in devices {
            func number(_ key: String) -> Int { (IOHIDDeviceGetProperty(device, key as CFString) as? NSNumber)?.intValue ?? 0 }
            guard IOHIDDeviceGetProperty(device, kIOHIDTransportKey as CFString) as? String == "USB" else { continue }
            let vendor = number(kIOHIDVendorIDKey), product = number(kIOHIDProductIDKey)
            let location = UInt32(truncatingIfNeeded: number(kIOHIDLocationIDKey))
            let pairs = IOHIDDeviceGetProperty(device, kIOHIDDeviceUsagePairsKey as CFString) as? [[String: Any]] ?? []
            let pages = Set(pairs.compactMap { ($0[kIOHIDDeviceUsagePageKey] as? NSNumber)?.intValue })
            if result[location]?.battery.online == true { continue }
            let model = models.first {
                $0.vendor == vendor && ($0.products.isEmpty || $0.products.contains(product)) && ($0.usagePage == 0 || pages.contains($0.usagePage))
            }
            guard let model = model, let channel = Channel(device) else { continue }
            let level = model.read(channel, product)
            channel.close()
            let battery = Battery(percent: level?.percent, charging: level?.charging ?? false, approximate: level?.approximate ?? false,
                                  online: level != nil, parts: level?.parts?.map { Optional($0) })
            result[location] = LogiReading(deviceKey: "usb:\(location)", index: 0, name: nil, battery: battery)
        }
        return Array(result.values)
    }

    // MARK: 型号

    /// 问一次、答一次就够的设备
    private static func simple(_ vendor: Int, _ page: Int, _ products: Set<Int>, _ request: Report?, _ parse: @escaping (Report) -> Level?) -> Model {
        Model(vendor: vendor, products: products, usagePage: page) { channel, _ in channel.ask(request, parse) }
    }

    private static let models: [Model] = razerModels + mouseModels + steelSeriesModels + headsetModels + padModels + moreModels

    private static let razerModels: [Model] = [
        Model(vendor: 0x1532, products: Set(razer.keys)) { channel, product in channel.featureSize == 90 ? readRazer(channel, razer[product] ?? 0) : nil },
    ]

    private static let mouseModels: [Model] = [
        Model(vendor: 0x258A, products: [0x2011, 0x2012, 0x2013, 0x2014, 0x2022, 0x2023, 0x2024, 0x2025]) { channel, _ in readFeature83(channel, parseGlorious) },
        Model(vendor: 0x3837, products: mchoseA7) { channel, _ in readMchoseA7(channel) },
        Model(vendor: 0x3837, products: mchoseV3) { channel, _ in
            channel.ask(pad([0x4D, 1, 1, 0, 0, 9, 0, 0, 8], 64), timeout: 1.5) { parseMchoseV3($0) }
        },
        Model(vendor: 0x5253, products: mchoseA7) { channel, _ in readMchoseA7(channel) },
        Model(vendor: 0x2023, products: [0xF013, 0xF015, 0xF017, 0xF019, 0xF022, 0xF024, 0xF026], usagePage: 0xFFFF) { channel, _ in readFeature83(channel, parseMchoseA5) },
        // Compx：键盘接收器，以及 ATK、VXE、VGN 等鼠标
        simple(0x3554, 0xFF02, [0xFA09], pad([0x13, 0x4A], 19) + [0x5D], parseCompxKeyboard),
        simple(0x3554, 0xFF02, [], compxMouse, parseCompxMouse),
        simple(0x373B, 0xFF02, [], compxMouse, parseCompxMouse),
    ]

    private static let steelSeriesModels: [Model] = [
        simple(0x1038, 0xFFC0, [0x183A, 0x187A, 0x1854, 0x185E, 0x1862, 0x185A, 0x1876, 0x1842, 0x184A], pad([0, 0x92], 65)) { parseSteelMouse($0, 0x92) },
        simple(0x1038, 0xFFC0, [0x1838, 0x1878, 0x1852, 0x185C, 0x1860, 0x1858, 0x1874, 0x1840, 0x1848], pad([0, 0xD2], 65)) { parseSteelMouse($0, 0xD2) },
        simple(0x1038, 0xFF43, [0x12B3, 0x12B6, 0x12D7, 0x12D5], [6, 0x12], parseArctis1),
        simple(0x1038, 0xFF43, [0x1260, 0x12AD, 0x1252, 0x1280], [6, 0x18], parseArctis7),
        simple(0x1038, 0, [0x12C2, 0x12C4], [0, 0x20], parseArctis9),
        simple(0x1038, 0xFFC0, [0x220E, 0x2212, 0x2216, 0x2236], [0, 0xB0], parseArctis7Plus),
        simple(0x1038, 0xFFC0, [0x2232, 0x2253], [0, 0xB0], parseNova5),
        simple(0x1038, 0xFFC0, [0x2202, 0x2206, 0x223A, 0x227A, 0x22A4], [0, 0xB0]) { parseNova7($0, 25) }, // 只有 0 到 4 格
        simple(0x1038, 0xFFC0, [0x22A1, 0x227E, 0x2258, 0x229E, 0x22AD, 0x22A9, 0x22A5], [0, 0xB0]) { parseNova7($0, 1) },
        simple(0x1038, 0, [0x12E0, 0x12E5], pad([6, 0xB0], 31), parseNovaPro),
    ]

    private static let headsetModels: [Model] = [
        // 海盗船 Void 系列
        simple(0x1B1C, 0xFFC5, [0x1B1C, 0x1B27, 0x0A14, 0x0A16, 0x0A17, 0x0A1D, 0x0A1A, 0x1B2A, 0x1B23, 0x1B29, 0x0A55, 0x0A51, 0x0A52, 0x0A38, 0x0A4F, 0x0A2B, 0x0A75, 0x0A56],
               [0xC9, 0x64], parseCorsairVoid),
        // HyperX：Cloud II 无线（新旧两版）、Cloud Alpha 无线、Cloud III S 无线
        Model(vendor: 0x03F0, products: [0x0696, 0x018B], usagePage: 0xFF90) { channel, _ in readCloud2(channel) },
        Model(vendor: 0x0951, products: [0x1718]) { channel, _ in readCloud2Kingston(channel) },
        Model(vendor: 0x03F0, products: [0x098D]) { channel, _ in readCloudAlpha(channel) },
        Model(vendor: 0x03F0, products: [0x02CC]) { channel, _ in readCloud3S(channel) },
    ]

    /// 手柄平时上报的内容里就有电量，听一条就行，不用问
    private static let padModels: [Model] = [
        simple(0x054C, 0, [0x0CE6, 0x0DF2], nil, parseDualSense),
        simple(0x054C, 0, [0x05C4, 0x09CC], nil, parseDualShock4),
    ]

    static func pad(_ bytes: Report, _ length: Int) -> Report { bytes + Report(repeating: 0, count: max(0, length - bytes.count)) }

    /// 休眠时有的设备回 0%，不能当成没电了
    private static func valid(_ percent: Int, _ charging: Bool) -> Level? { (1...100).contains(percent) ? Level(percent: percent, charging: charging) : nil }

    // MARK: 雷蛇

    /// 型号 → 会话编号。编号不对设备不会回答。
    static let razer: [Int: UInt8] = {
        let groups: [(UInt8, [Int])] = [
            (0x3F, [0x0059, 0x005A, 0x0072, 0x0073, 0x007C, 0x007D, 0x025A]),
            (0xFF, [0x001F, 0x0024, 0x0025, 0x0032, 0x003E, 0x003F, 0x0044, 0x0045, 0x007A, 0x007B, 0x0083]),
            (0x9F, [0x025C, 0x0271, 0x02BA, 0x0290, 0x0296, 0x02D5, 0x02D2]), // 无线键盘
            (0x1F, [0x0258, 0x02B9, 0x02CD, 0x0292, 0x0298, 0x02D7, 0x02D4]), // 键盘插线
            (0x1F, [0x008F, 0x0090, 0x0088, 0x0086, 0x006F, 0x0070, 0x0062, 0x0094, 0x0095, 0x00E0, 0x0077, 0x0080, 0x009C, 0x00A6, 0x00A5, 0x009E, 0x009F, 0x00DB, 0x00DA,
                    0x00B0, 0x00AF, 0x00B7, 0x00B6, 0x00C3, 0x00C2, 0x00C4, 0x00C5, 0x00B3, 0x00AA, 0x00AB, 0x00CB, 0x00CC, 0x00CD, 0x00D6, 0x00D7, 0x009A, 0x00A7, 0x00A8,
                    0x00B4, 0x00B8, 0x00B9, 0x00D4, 0x00D3, 0x00BE, 0x00BF, 0x00E5, 0x00E6, 0x00C0, 0x00C1, 0x00DE, 0x00DF, 0x00C8, 0x00C7, 0x00D0, 0x00D1]),
        ]
        var result: [Int: UInt8] = [:]
        for (transaction, products) in groups { for product in products { result[product] = transaction } }
        return result
    }()

    private static func readRazer(_ channel: Channel, _ transaction: UInt8) -> Level? {
        guard let raw = askRazer(channel, transaction, 0x80) else { return nil }
        // 用干电池的型号不支持查充电状态，当成没在充
        return valid(Int((Double(raw) * 100 / 255).rounded()), askRazer(channel, transaction, 0x84) == 1)
    }

    private static func askRazer(_ channel: Channel, _ transaction: UInt8, _ command: UInt8) -> Int? {
        for _ in 0..<2 {
            guard channel.setFeature(razerRequest(transaction, command)) else { return nil }
            for i in 0..<8 { // 有的接收器要等 400 毫秒
                Thread.sleep(forTimeInterval: 0.06)
                guard let r = channel.getFeature(0, 91) else { break }
                if let value = parseRazer(r, command, acceptBusy: i == 7) { return value }
                if r[1] == 3 || r[1] == 5 { return nil } // 明确回答不支持
                if r[1] == 4 { break }                   // 鼠标没应答接收器，多半在休眠
            }
        }
        return nil
    }

    static func razerRequest(_ transaction: UInt8, _ command: UInt8) -> Report {
        var r = Report(repeating: 0, count: 91)
        r[2] = transaction
        r[6] = 2
        r[7] = 7
        r[8] = command
        r[89] = razerCheck(r)
        return r
    }

    private static func razerCheck(_ r: Report) -> UInt8 { r[3..<89].reduce(0, ^) }

    /// 状态 2 = 成功。有的设备一直回「忙」但数据是对的，最后一次才认。
    static func parseRazer(_ r: Report, _ command: UInt8, acceptBusy: Bool) -> Int? {
        guard r[1] == 2 || (acceptBusy && r[1] == 1), r[7] == 7, r[8] == command, r[89] == razerCheck(r) else { return nil }
        return Int(r[10])
    }

    // MARK: 迈从、Glorious、Compx

    private static let mchoseA7: Set<Int> = [0x1000, 0x1001, 0x1009, 0x100A, 0x100B, 0x100C, 0x1020, 0x1021,
                                             0x4010, 0x4011, 0x4015, 0x4016, 0x4018, 0x4019, 0x4021, 0x4023, 0x4110, 0x4150,
                                             0x0010, 0x0011, 0x0020, 0x0030, 0x0031, 0x0070, 0x00A1, 0x00B0, 0x00B1, 0x00C0, 0x1101]

    /// 请求和应答除了开头的报文号，每个字节都取反
    private static func readMchoseA7(_ channel: Channel) -> Level? {
        guard channel.featureSize >= 21 else { return nil }
        let request: Report = [0x11, 0xF9] + Report(repeating: 0xFF, count: 19)
        for _ in 0..<3 {
            guard channel.setFeature(pad(request, channel.featureSize)) else { return nil }
            Thread.sleep(forTimeInterval: 0.15)
            if let r = channel.getFeature(0x11, channel.featureSize), let found = parseMchoseA7(r) { return found }
        }
        return nil
    }

    /// 休眠时应答里没有厂商号
    static func parseMchoseA7(_ r: Report) -> Level? {
        func at(_ i: Int) -> Int { Int(r[i] ^ 0xFF) }
        guard r[0] == 0x11, at(1) == 0x06, [0x3837, 0x5253].contains(at(2) | at(3) << 8), at(10) & 8 != 0 else { return nil }
        return valid(at(11), at(12) == 1)
    }

    private static func readFeature83(_ channel: Channel, _ parse: (Report) -> Level?) -> Level? {
        guard channel.featureSize == 64 else { return nil }
        for _ in 0..<3 {
            guard channel.setFeature(pad([0, 0, 0, 2, 2, 0, 0x83], 65)) else { return nil }
            Thread.sleep(forTimeInterval: 0.06)
            if let r = channel.getFeature(0, 65), let found = parse(r) { return found }
        }
        return nil
    }

    /// 迈从新一代（V3 系列、K5、K7 V2、R7、V7、G3 V3）：插线时的型号号，加上接收器
    static let mchoseV3: Set<Int> = [0x4026, 0x4027, 0x4028, 0x4029, 0x402A, 0x4030, 0x4031, 0x4032, 0x4033, 0x4034, 0x4035, 0x4036, 0x4037, 0x4038,
                                     0x403A, 0x403B, 0x403C, 0x403D, 0x403E, 0x403F, 0x4040, 0x1014, 0x1016, 0x1018, 0x101C, 0x101D]

    /// 应答 4D 01 … 09：第 8 位起是厂商号、型号号，第 19 位充电状态，第 20 位电量
    static func parseMchoseV3(_ r: Report) -> Level? {
        guard r.count >= 22, r[0] == 0x4D, r[1] == 1, r[4] == 0, r[5] == 9, r[6] == 0, r[7] == 0 else { return nil }
        let length = Int(r[3])
        guard length >= 14, length <= r.count - 8 else { return nil }
        if r[2] & 1 != 0 {
            guard r.count > 8 + length, r[2..<(8 + length)].reduce(0, ^) == r[8 + length] else { return nil }
        }
        let vid = Int(r[8]) | Int(r[9]) << 8, model = Int(r[10]) | Int(r[11]) << 8
        guard vid == 0x3837 || vid == 0x5253, mchoseV3.contains(model), r[20] <= 100 else { return nil }
        if r[19] == 2 { return Level(percent: r[20] > 0 ? Int(r[20]) : 100, charging: true) }
        return valid(Int(r[20]), r[19] == 1) // 鼠标没连上时电量和状态都是 0
    }

    static func parseMchoseA5(_ r: Report) -> Level? { r[6] == 0x83 ? valid(Int(r[8]), r[7] == 1) : nil }
    /// 和迈从 A5 同一种格式，多了一位连接状态：A1 = 醒着
    static func parseGlorious(_ r: Report) -> Level? { r[1] == 0xA1 && r[6] == 0x83 ? valid(Int(r[8]), r[7] != 0) : nil }

    private static func sum(_ bytes: ArraySlice<UInt8>) -> UInt8 { bytes.reduce(0, &+) }

    static func parseCompxKeyboard(_ r: Report) -> Level? {
        r[0] == 0x13 && r[1] == 0x4A && sum(r[0..<19]) == r[19] ? valid(Int(r[5]), r[6] & 0x10 != 0) : nil
    }

    private static let compxMouse: Report = pad([0x08, 0x04], 16) + [0x49] // 所有字节加起来是 0x55
    static func parseCompxMouse(_ r: Report) -> Level? {
        r[0] == 0x08 && r[1] == 0x04 && sum(r[0..<17]) == 0x55 ? valid(Int(r[6]), r[7] == 1) : nil
    }

    // MARK: 赛睿、海盗船

    /// 电量是 1 到 21 格，一格 5%
    static func parseSteelMouse(_ r: Report, _ command: UInt8) -> Level? { r[1] == command ? valid((Int(r[2] & 0x7F) - 1) * 5, r[2] & 0x80 != 0) : nil }
    static func parseArctis1(_ r: Report) -> Level? { r[0] == 6 && r[1] == 0x12 && r[2] != 1 ? valid(Int(r[3]), r[2] == 0xFF) : nil }
    static func parseArctis7(_ r: Report) -> Level? { r[0] == 6 && r[1] == 0x18 ? valid(Int(r[2]), false) : nil }
    static func parseArctis9(_ r: Report) -> Level? {
        r[1] == 0xAA && r[2] == 1 && r[5] != 0xFF ? valid(min(100, (Int(r[4]) - 0x64) * 100 / (0x9A - 0x64)), r[5] == 1) : nil
    }
    static func parseArctis7Plus(_ r: Report) -> Level? { r[1] == 0xB0 && r[2] != 1 && r[3] <= 4 ? valid(Int(r[3]) * 25, r[4] == 1) : nil }
    static func parseNova5(_ r: Report) -> Level? { r[1] == 0xB0 && r[2] != 2 ? valid(Int(r[4]), r[5] == 1) : nil }
    static func parseNova7(_ r: Report, _ step: Int) -> Level? { r[1] == 0xB0 && r[4] != 0 ? valid(Int(r[3]) * step, r[4] == 1 || r[4] == 2) : nil }
    static func parseNovaPro(_ r: Report) -> Level? {
        r[0] == 6 && r[1] == 0xB0 && (r[15] == 2 || r[15] == 8) ? valid(Int(Double(r[6]) * 12.5), r[15] == 2) : nil
    }
    /// 最高位表示麦克风抬起，不是电量
    static func parseCorsairVoid(_ r: Report) -> Level? { r[0] == 0x64 && [1, 2, 4, 5].contains(r[4]) ? valid(Int(r[2] & 0x7F), r[4] >= 4) : nil }

    // MARK: HyperX

    private static func readCloud2(_ channel: Channel) -> Level? {
        func ask(_ command: UInt8, _ at: Int) -> Int? {
            channel.ask(pad([6, 0xFF, 0xBB, command], 52)) { r in r[0] == 6 && r[1] == 0xFF && r[2] == 0xBB && r[3] == command ? Int(r[at]) : nil }
        }
        guard let percent = ask(2, 7), let charging = ask(3, 4) else { return nil }
        return valid(percent, charging == 1)
    }

    private static func readCloud2Kingston(_ channel: Channel) -> Level? {
        func ask(_ command: UInt8, _ at: Int) -> Int? {
            let request: Report = [6, 0, 2, 0, 0x9A, 0, 0, 0x68, 0x4A, 0x8E, 0x0A, 0, 0, 0, 0xBB, command]
            return channel.ask(pad(request, 62)) { r in r[0] == 0x0B && r[2] == 0xBB && r[3] == command ? Int(r[at]) : nil }
        }
        guard let percent = ask(2, 7), let charging = ask(3, 4) else { return nil }
        return valid(percent, charging == 1)
    }

    private static func readCloudAlpha(_ channel: Channel) -> Level? {
        func ask(_ command: UInt8) -> Int? {
            channel.ask(pad([0x21, 0xBB, command], 31)) { r in r[0] == 0x21 && r[1] == 0xBB && r[2] == command ? Int(r[3]) : nil }
        }
        guard let link = ask(3), link != 1, let charging = ask(0x0C) else { return nil } // 1 = 耳机没连上
        if charging == 1 { return Level(percent: nil, charging: true) } // 充电时报的电量不准
        return ask(0x0B).flatMap { valid($0, false) }
    }

    private static func readCloud3S(_ channel: Channel) -> Level? {
        func ask(_ command: UInt8) -> Int? {
            channel.ask(pad([0x0C, 2, 3, 1, 0, command], 64)) { r in r[0] == 0x0C && r[3] == 1 && r[5] == command ? Int(r[6]) : nil }
        }
        guard ask(2) == 2, let percent = ask(6), let charging = ask(0x48) else { return nil }
        return valid(percent, charging == 1)
    }

    // MARK: PlayStation 手柄（插线）

    static func parseDualSense(_ r: Report) -> Level? {
        guard r[0] == 1 else { return nil }
        let percent = min(Int(r[53] & 0xF) * 10 + 5, 100)
        switch r[53] >> 4 {
        case 0: return Level(percent: percent, charging: false)
        case 1: return Level(percent: percent, charging: true)
        case 2: return Level(percent: 100, charging: true)
        default: return nil // 温度或电压异常
        }
    }

    static func parseDualShock4(_ r: Report) -> Level? {
        let level = Int(r[30] & 0xF)
        return r[0] == 1 && level <= 11 ? Level(percent: min(level * 10 + 5, 100), charging: r[30] & 0x10 != 0) : nil
    }


    // MARK: 华硕、罗技耳机、罗技新接收器、HyperX（资料来源见 Windows 版 VendorBattery.More.cs）

    private static let moreModels: [Model] = [
        Model(vendor: 0x0B05, products: Set(asusMice.keys)) { channel, product in readAsusMouse(channel, product) },
        Model(vendor: 0x0B05, products: Set(asusKeyboards.keys)) { channel, product in
            let at = asusKeyboards[product]!
            return channel.ask(pad([0, 0x12, 0x01], 65)) { parseAsusKeyboard($0, at) }
        },
        // 飞智：Vader 5、Apex 6 的命令不带报文号，其他型号用 3 号报文
        Model(vendor: 0x37D7, products: [0x2401, 0x2501, 0x2502]) { channel, product in
            channel.ask([product == 0x2501 ? 3 : 0, 0x5A, 0xA5, 0x01, 0x02, 0x00]) { parseFlydigi($0, product == 0x2502 ? 10 : 20) }
        },
        Model(vendor: 0x0B05, products: [0x1AFA, 0x1D41, 0x1B84, 0x1AD3], usagePage: 0xFF00) { channel, product in readAsusHeadset(channel, buds: product == 0x1AD3) },
        Model(vendor: 0x046D, products: Set(logitechHeadsets.keys)) { channel, product in readLogitechHeadset(channel, logitechHeadsets[product]!) },
        Model(vendor: 0x046D, products: [], usagePage: 0xFFA0) { channel, product in readCenturion(channel, product) },
        Model(vendor: 0x03F0, products: [0x08BE], usagePage: 0xFF13) { channel, _ in readCloudAlpha2(channel) },
        simple(0x0951, 0, [0x16C4, 0x1723], [0x21, 0xFF, 0x05] + Report(repeating: 0, count: 17), parseCloudFlight),
    ]

    /// 带电池的华硕鼠标 → (电量在第几位, 乘几)。老型号报 0 到 4 格。
    static let asusMice: [Int: (Int, Int)] = {
        var result: [Int: (Int, Int)] = [:]
        for pid in [0x18E5, 0x18E3, 0x1906, 0x1908, 0x1960, 0x195E, 0x1A59, 0x1A57, 0x1949, 0x1947, 0x18A0] { result[pid] = (5, 25) }
        result[0x18B4] = (7, 25) // Strix Carry
        for pid in [0x1A1A, 0x1A18, 0x1A72, 0x1A70, 0x1B0C, 0x1B0A, 0x197F, 0x197D, 0x1A94, 0x1A92, 0x1B67, 0x1B63, 0x1C69, 0x1B16, 0x1C0C, 0x1D4C,
                    0x1A68, 0x1A66, 0x1979, 0x1977, 0x19F4, 0x1A8D, 0x1AF5, 0x1AF3, 0x1C57, 0x1C56, 0x1A24, 0x1CD3, 0x1CD5,
                    0x1ACE, 0x1AD0] { result[pid] = (5, 1) } // 最后两个是 Omni 接收器
        return result
    }()

    /// 带电池的华硕键盘 → 电量在第几位。Falchion 第 6 位是 0 到 10 格，第 11 位才是百分比
    static let asusKeyboards: [Int: Int] = {
        var result: [Int: Int] = [:]
        for pid in [0x193C, 0x193E, 0x1B04] { result[pid] = 11 }
        for pid in [0x1A83, 0x1A85, 0x1B3F, 0x1CEF, 0x1C24, 0x1C25, 0x196B, 0x1AAE, 0x1B78, 0x1A07] { result[pid] = 6 }
        return result
    }()

    static func parseAsusKeyboard(_ r: Report, _ at: Int) -> Level? {
        r[1] == 0x12 && r[2] == 0x01 && r[at] <= 100 ? valid(Int(r[at]), r[9] == 1) : nil
    }

    /// 应答 5A A5 01 …，第 11 位高 4 位是状态（0 用电池、1 充电、2 充满），低 4 位是格数。前面可能多一位报文号
    static func parseFlydigi(_ r: Report, _ step: Int) -> Level? {
        let o = r[0] == 0x5A ? 0 : 1
        guard r.count >= o + 12, r[o] == 0x5A, r[o + 1] == 0xA5, r[o + 2] == 0x01 else { return nil }
        let level = Int(r[o + 11] & 0x0F)
        switch r[o + 11] >> 4 {
        case 0, 1: return valid(min(100, level * step), r[o + 11] >> 4 == 1)
        case 2: return Level(percent: 100, charging: true)
        default: return nil
        }
    }

    private static func readAsusMouse(_ channel: Channel, _ product: Int) -> Level? {
        guard let (at, scale) = asusMice[product] else { return nil }
        let report: UInt8 = product == 0x1ACE || product == 0x1AD0 ? 3 : 0
        return channel.ask(pad([report, 0x12, 0x07], report == 0 ? 65 : 64)) { parseAsusMouse($0, at, scale) }
    }

    static func parseAsusMouse(_ r: Report, _ at: Int, _ scale: Int) -> Level? {
        r[1] == 0x12 && r[2] == 0x07 ? valid(Int(r[at]) * scale, r[10] > 0) : nil
    }

    private static func readAsusHeadset(_ channel: Channel, buds: Bool) -> Level? {
        func echo(_ r: Report, _ command: UInt8) -> Bool { r[0] == 0xCC && r[1] == 0x12 && r[2] == command && !(r[5] == 0xFF && r[6] == 0xAA) }
        guard let status = channel.ask(pad([0xCC, 0x12, 0x07], 64), { echo($0, 0x07) ? $0 : nil }),
              let charging = channel.ask(pad([0xCC, 0x12, 0x08], 64), { echo($0, 0x08) ? Int($0[5]) : nil }) else { return nil }
        if buds { return asusBuds(Int(status[6]), Int(status[7]), Int(status[8]), charging) }
        return status[6] <= 100 ? valid(Int(status[6]), charging == 1) : nil
    }

    /// 两只耳机里电量低的那只当总电量；放回盒子里的那只报 0，不算
    static func asusBuds(_ left: Int, _ right: Int, _ box: Int, _ charging: Int) -> Level? {
        guard left <= 100, right <= 100, box <= 100 else { return nil }
        guard var level = valid([left, right].filter { $0 > 0 }.min() ?? 0, charging & 3 != 0) else { return nil }
        level.parts = [left, right, box]
        return level
    }

    struct LogiHeadset {
        let command: (UInt8, UInt8)
        let mv: [Int]
        let pct: [Int]
    }

    static let logitechHeadsets: [Int: LogiHeadset] = {
        let steps6 = [100, 50, 30, 20, 5, 0]
        var result: [Int: LogiHeadset] = [:]
        result[0x0A66] = LogiHeadset(command: (0x07, 0x01), mv: [4200, 3850, 3790, 3750, 3680, 3330], pct: steps6) // G533
        result[0x0AC4] = LogiHeadset(command: (0x05, 0x0D), mv: [4175, 3817, 3766, 3730, 3664, 3310], pct: steps6) // G535
        for pid in [0x0A5C, 0x0A89, 0x0A5B, 0x0A87, 0x0AB5, 0x0AFE, 0x0B1F] { // G633 G635 G933 G935 G733
            result[pid] = LogiHeadset(command: (0x08, 0x0A), mv: [4100, 3950, 3850, 3750, 3650, 3500, 3300, 3150], pct: [100, 80, 60, 40, 20, 10, 5, 0])
        }
        for pid in [0x0AA7, 0x0AAA, 0x0ABA, 0x0AFB, 0x0AFC] { // G PRO、G PRO X
            result[pid] = LogiHeadset(command: (0x06, 0x0D), mv: [4150, 3830, 3780, 3740, 3670, 3320], pct: steps6)
        }
        return result
    }()

    private static func readLogitechHeadset(_ channel: Channel, _ model: LogiHeadset) -> Level? {
        channel.ask(pad([0x11, 0xFF, model.command.0, model.command.1], 20)) { parseLogitechHeadset($0, model) }
    }

    /// 应答：10/11 FF 命令 命令 电压高 电压低 状态（3 = 充电）。耳机关着时电压是 0。
    static func parseLogitechHeadset(_ r: Report, _ model: LogiHeadset) -> Level? {
        guard r[0] == 0x10 || r[0] == 0x11, r[1] == 0xFF, r[2] == model.command.0, r[3] == model.command.1 else { return nil }
        let v = Int(r[4]) << 8 | Int(r[5])
        guard v >= model.mv.last! else { return nil }
        var percent = 0
        if v >= model.mv[0] { percent = model.pct[0] } else {
            for i in 1..<model.mv.count where v >= model.mv[i] {
                percent = model.pct[i] + (v - model.mv[i]) * (model.pct[i - 1] - model.pct[i]) / (model.mv[i - 1] - model.mv[i])
                break
            }
        }
        guard var level = valid(max(1, percent), r[6] == 3) else { return nil }
        level.approximate = true
        return level
    }

    // 罗技新一代接收器（G PRO X 2 / X 3 耳机、G522 等）。格式见 Windows 版
    static func centurionFrame(_ prefix: Report, _ payload: Report, exact: Bool) -> Report {
        var frame = Report(repeating: 0, count: 64)
        frame.replaceSubrange(0..<prefix.count, with: prefix)
        frame[prefix.count] = UInt8((exact ? payload.count : 64) + 1)
        let body = payload.prefix(62 - prefix.count)
        frame.replaceSubrange((prefix.count + 2)..<(prefix.count + 2 + body.count), with: body)
        return frame
    }

    static func centurionPayload(_ r: Report, _ prefix: Report) -> Report? {
        let h = prefix.count
        guard r.count > h, Array(r[0..<h]) == prefix else { return nil }
        let length = Int(r[h])
        guard length > 1, length + h + 1 <= r.count else { return nil }
        return Array(r[(h + 2)..<(h + 1 + length)])
    }

    static func parseCenturionBattery(_ d: Report) -> Level? {
        guard let first = d.first, first <= 100 else { return nil }
        return valid(Int(first), d.count > 2 && (d[2] == 1 || d[2] == 2))
    }

    private static func readCenturion(_ channel: Channel, _ product: Int) -> Level? {
        let prefixes: [Report] = product == 0x0AF7 ? [[0x51]] : [[0x50, 0x23], [0x51]]
        for prefix in prefixes {
            if let found = readCenturion(channel, prefix, exact: prefix.count == 2) { return found.online ? found.level : nil }
            if prefix.count == 1, let legacy = readProX2Legacy(channel) { return legacy }
        }
        return nil
    }

    /// nil = 不是这种接收器；online = false：是，但设备关着
    private static func readCenturion(_ channel: Channel, _ prefix: Report, exact: Bool) -> (online: Bool, level: Level?)? {
        let sw: UInt8 = 0x01
        func direct(_ feature: UInt8, _ function: UInt8, _ args: Report = []) -> Report? {
            let fs = function & 0xF0 | sw
            return channel.ask(centurionFrame(prefix, [feature, fs] + args, exact: exact)) { r -> Report? in
                guard let p = centurionPayload(r, prefix), p.count >= 2, p[0] == feature, p[1] == fs else { return nil }
                return Array(p.dropFirst(2))
            }
        }
        guard let bridgeLookup = direct(0, 0, [0x00, 0x03]), let bridge = bridgeLookup.first else { return nil }
        if bridge == 0 {
            guard let own = direct(0, 0, [0x01, 0x04]), let index = own.first, index != 0 else { return nil }
            if let b = direct(index, 0) { return (true, parseCenturionBattery(b)) }
            return (false, nil)
        }
        func viaBridge(_ feature: UInt8, _ function: UInt8, _ args: Report = []) -> (offline: Bool, data: Report?) {
            let sub: Report = [0x00, feature, function & 0xF0 | sw] + args
            let payload: Report = [bridge, 0x10 | sw, UInt8(sub.count >> 8 & 0x0F), UInt8(sub.count & 0xFF)] + sub
            let answer: (Bool, Report?)? = channel.ask(centurionFrame(prefix, payload, exact: exact), timeout: 1.5) { r in
                guard let p = centurionPayload(r, prefix), p.count >= 2, p[0] == bridge else { return nil }
                if p[1] == 0x00, p.count >= 4, p[3] == 0 { return (true, nil) } // 设备断开了
                guard p[1] == 0x10, p.count >= 7, p[4] == 0, p[5] == feature || (p[5] == 0xFF && p[6] == feature) else { return nil }
                return (false, p[5] == 0xFF ? nil : Array(p.dropFirst(7)))
            }
            return answer.map { (offline: $0.0, data: $0.1) } ?? (offline: true, data: nil)
        }
        let lookup = viaBridge(0, 0, [0x01, 0x04])
        guard !lookup.offline, let index = lookup.data?.first else { return (false, nil) }
        if index == 0 { return nil }
        if let data = viaBridge(index, 0).data { return (true, parseCenturionBattery(data)) }
        return (false, nil)
    }

    private static func readProX2Legacy(_ channel: Channel) -> Level? {
        let request = pad([0x51, 0x08, 0, 0x03, 0x1A, 0, 0x03, 0, 0x04, 0x0A], 64)
        return channel.ask(request) { r -> Level?? in
            guard r[0] == 0x51 else { return nil }
            if r[1] == 0x05 && r[6] == 0 { return .some(nil) } // 关机了
            guard r[1] == 0x0B, r[8] == 0x04 else { return nil }
            return .some(r[10] <= 100 ? valid(Int(r[10]), r[12] == 2) : nil)
        } ?? nil
    }

    private static func readCloudAlpha2(_ channel: Channel) -> Level? {
        func ask(_ command: UInt8, _ sub: UInt8) -> Report? {
            channel.ask(pad([command, sub], 64)) { r in r[0] == command + 1 && r[1] == sub ? r : nil }
        }
        guard let link = ask(0x52, 0x01), link[2] != 0, let r = ask(0x50, 0x02), r[2] <= 100 else { return nil } // 耳机没连上底座
        return valid(Int(r[2]), r[3] == 1)
    }

    /// 只报电压；高于 4107 mV 说明在充电，这时算不出电量
    static func parseCloudFlight(_ r: Report) -> Level? {
        guard r[0] == 0x21 else { return nil }
        let mv = Int(r[3]) << 8 | Int(r[4])
        guard (3000...4500).contains(mv) else { return nil }
        if mv > 0x100B { return Level(percent: nil, charging: true) }
        let v = Double(mv)
        let p = 0.00000002547505 * pow(v, 4) - 0.0003900299 * pow(v, 3) + 2.238321 * v * v - 5706.256 * v + 5452299.0
        guard var level = valid(min(100, max(1, Int(p.rounded()))), false) else { return nil }
        level.approximate = true
        return level
    }

    // MARK: 收发

    private final class Channel {
        private static let mode = CFRunLoopMode.defaultMode!
        private static let capacity = 512
        private let device: IOHIDDevice
        private let buffer = UnsafeMutablePointer<UInt8>.allocate(capacity: Channel.capacity)
        private var inbox: [Report] = []
        private var listening = false
        /// 有报文号的设备包括报文号，没有的不包括
        let featureSize: Int

        init?(_ device: IOHIDDevice) {
            self.device = device
            featureSize = (IOHIDDeviceGetProperty(device, kIOHIDMaxFeatureReportSizeKey as CFString) as? NSNumber)?.intValue ?? 0
            guard IOHIDDeviceOpen(device, IOOptionBits(kIOHIDOptionsTypeNone)) == kIOReturnSuccess else { return nil }
        }

        deinit { buffer.deallocate() }

        func close() {
            if listening { IOHIDDeviceUnscheduleFromRunLoop(device, CFRunLoopGetCurrent(), Channel.mode.rawValue) }
            IOHIDDeviceClose(device, IOOptionBits(kIOHIDOptionsTypeNone))
        }

        private func listen() {
            guard !listening else { return }
            listening = true
            IOHIDDeviceRegisterInputReportCallback(device, buffer, Channel.capacity, { context, _, _, _, id, report, length in
                guard let context = context else { return }
                let bytes = Array(UnsafeBufferPointer(start: report, count: Int(length)))
                // 没有报文号时系统不给开头那一位，补上 0，和 Windows 一样
                let full: [UInt8] = id == 0 ? [0] + bytes : bytes
                Unmanaged<Channel>.fromOpaque(context).takeUnretainedValue().inbox.append(VendorBattery.pad(full, 65))
            }, Unmanaged.passUnretained(self).toOpaque())
            IOHIDDeviceScheduleWithRunLoop(device, CFRunLoopGetCurrent(), Channel.mode.rawValue)
        }

        private func set(_ type: IOHIDReportType, _ report: Report) -> Bool {
            let body = report[0] == 0 ? Array(report.dropFirst()) : report
            return IOHIDDeviceSetReport(device, type, CFIndex(report[0]), body, body.count) == kIOReturnSuccess
        }

        func setFeature(_ report: Report) -> Bool { set(kIOHIDReportTypeFeature, report) }

        func getFeature(_ id: UInt8, _ length: Int) -> Report? {
            var body = Report(repeating: 0, count: id == 0 ? length - 1 : length)
            var got = CFIndex(body.count)
            guard IOHIDDeviceGetReport(device, kIOHIDReportTypeFeature, CFIndex(id), &body, &got) == kIOReturnSuccess else { return nil }
            return id == 0 ? [0] + body : body
        }

        /// 发一条查询，在收到的报文里找应答。request 为空 = 只听。
        func ask<Answer>(_ request: Report?, timeout: TimeInterval = 0.6, _ parse: (Report) -> Answer?) -> Answer? {
            listen()
            inbox.removeAll()
            if let request = request, !set(kIOHIDReportTypeOutput, request) { return nil }
            let deadline = Date().addingTimeInterval(timeout)
            while Date() < deadline {
                CFRunLoopRunInMode(Channel.mode, 0.02, true)
                while !inbox.isEmpty {
                    if let answer = parse(inbox.removeFirst()) { return answer }
                }
            }
            return nil
        }
    }
}
