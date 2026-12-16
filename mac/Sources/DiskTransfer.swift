import Foundation

/// 一块硬盘开机以来读写了多少
struct DiskCounter {
    let id: UInt64
    let model: String
    /// 所在 USB 设备的位置编号，内置硬盘没有
    let location: UInt32?
    let bytes: DiskBytes
}

/// 一块硬盘在这一秒读写了多少
struct DiskSample {
    let id: UInt64
    let model: String
    let read: Int
    let written: Int
    let volumes: [VolumeInfo]
}

struct TransferLine: Identifiable {
    let id: UInt64
    let name: String
    let rate: Double
    let rateText: String
    let totalText: String
    /// 横条，空 = 不画
    let share: Double?
    /// 快满了，横条变红
    var full = false
}

/// 看哪几块盘正在读、哪几块盘正在写，拼成「从哪里拷到哪里」。和 Windows 版的 DiskTransfer 用同样的规则。
/// 系统只按盘记总数，不说哪个字节去了哪里，所以是按同一时间的读写速度对应的估算。
final class DiskTransfer: ObservableObject {
    struct State {
        var sources: [TransferLine] = []
        var destinations: [TransferLine] = []
        /// 有一块盘在读、另一块盘在写，看起来是在拷文件
        var copying = false
        var summary = ""
        var note = ""
        var active: Bool { !destinations.isEmpty }
    }

    @Published private(set) var state = State()

    private static let floor = 2.0 * 1_048_576      // 慢于 2 MB/s 的当成系统的日常读写
    private static let autoFloor = 5.0 * 1_048_576  // 写得比这快才自动弹出来
    private static let window = 4                   // 系统攒一批再写，取几秒的平均才不会忽快忽慢
    private static let hold = 6.0                   // 停了以后多留几秒，文件之间的间隙不会闪

    private struct Disk {
        var recent: [(read: Int, written: Int, seconds: Double)] = []
        var read = 0.0, written = 0.0
        var totalRead = 0, totalWritten = 0
        /// 离上次算作来源或去向过了几秒
        var sourceAge = Double.infinity, destinationAge = Double.infinity

        mutating func add(_ sample: DiskSample, _ seconds: Double) {
            recent.append((sample.read, sample.written, seconds))
            if recent.count > DiskTransfer.window { recent.removeFirst() }
            let time = recent.reduce(0.0) { $0 + $1.seconds }
            read = Double(recent.reduce(0) { $0 + $1.read }) / time
            written = Double(recent.reduce(0) { $0 + $1.written }) / time
            sourceAge += seconds
            destinationAge += seconds
        }
    }
    private var disks: [UInt64: Disk] = [:]

    func update(_ samples: [DiskSample], seconds: Double) {
        let seconds = max(0.1, seconds)
        let present = Set(samples.map(\.id))
        disks = disks.filter { present.contains($0.key) }
        for s in samples { disks[s.id, default: Disk()].add(s, seconds) }

        // 比最忙的那块盘慢二十倍以上的，多半是系统自己的读写
        let busiest = disks.values.map { max($0.read, $0.written) }.max() ?? 0
        let floor = max(DiskTransfer.floor, busiest * 0.05)
        let fresh = !disks.values.contains { $0.destinationAge <= DiskTransfer.hold }
        for id in Array(disks.keys) {
            if fresh { // 新的一次，重新累计
                disks[id]!.totalRead = 0
                disks[id]!.totalWritten = 0
                disks[id]!.sourceAge = .infinity
            }
            if disks[id]!.written >= floor { disks[id]!.destinationAge = 0 }
        }
        let writing = Set(disks.filter { $0.value.destinationAge <= DiskTransfer.hold }.keys)
        var reading = Set<UInt64>()
        if !writing.isEmpty {
            for id in Array(disks.keys) {
                let d = disks[id]!
                // 一边写一边读的盘，读得不多就只算去向
                if d.read >= floor && (!writing.contains(id) || d.read >= d.written * 0.5) { disks[id]!.sourceAge = 0 }
                if disks[id]!.sourceAge <= DiskTransfer.hold { reading.insert(id) }
            }
        }
        for s in samples {
            disks[s.id]!.totalRead += s.read
            disks[s.id]!.totalWritten += s.written
        }
        if writing.isEmpty && !state.active { return } // 大多数时候都是这样，不用刷新界面
        state = describe(samples, reading, writing, floor)
    }

    private func describe(_ samples: [DiskSample], _ reading: Set<UInt64>, _ writing: Set<UInt64>, _ floor: Double) -> State {
        var read = 0.0, written = 0.0
        for id in reading { read += disks[id]!.read }
        for id in writing { written += disks[id]!.written }
        var next = State()
        let another = reading.contains { source in writing.contains { $0 != source } }
        next.copying = (another && written >= DiskTransfer.autoFloor) || (state.copying && !writing.isEmpty && !reading.isEmpty)
        for s in samples {
            let d = disks[s.id]!
            let name = s.volumes.isEmpty ? s.model : s.volumes.map(\.name).joined(separator: "  ")
            if reading.contains(s.id) {
                let share: Double? = reading.count > 1 ? (read > 0 ? d.read / read : 0) : nil
                next.sources.append(TransferLine(id: s.id, name: name, rate: d.read, rateText: T("读 {0}", Device.format(d.read)),
                                                 totalText: T("已读 {0}", VolumeInfo.size(d.totalRead)), share: share))
            }
            guard writing.contains(s.id) else { continue }
            let space = DiskTransfer.space(s.volumes)
            var total = [T("已写 {0}", VolumeInfo.size(d.totalWritten))]
            if space.total > 0 {
                total.append(T("剩 {0}", VolumeInfo.size(space.free)))
                if d.written >= floor { total.append(DiskTransfer.timeToFull(Double(space.free) / d.written)) }
            }
            next.destinations.append(TransferLine(id: s.id, name: name, rate: d.written, rateText: T("写 {0}", Device.format(d.written)),
                                                  totalText: total.joined(separator: " · "), share: space.total > 0 ? space.usedShare : nil, full: space.isLow))
        }
        next.sources.sort { $0.rate > $1.rate }
        next.destinations.sort { $0.rate > $1.rate }
        if !writing.isEmpty && written >= floor && read < written * 0.5 {
            next.sources.append(TransferLine(id: 0, name: T("其他来源"), rate: written - read, rateText: Device.format(written - read),
                                             totalText: T("网络、手机，或软件自己生成的内容"), share: nil))
        }
        if !writing.isEmpty { next.summary = T("合计写入 {0}", Device.format(written)) }
        next.note = writing.count > 1 ? T("同时有几块盘在写，系统不区分哪块写到哪块。") : T("按同一时间的读写速度对应，是估算。")
        return next
    }

    /// 同一个 APFS 容器里的几个宗卷共用空间，大小和剩余都一样，只算一次
    private static func space(_ volumes: [VolumeInfo]) -> VolumeInfo {
        var pools: [VolumeInfo] = []
        for v in volumes where !pools.contains(where: { $0.total == v.total && $0.free == v.free }) { pools.append(v) }
        return VolumeInfo(name: "", total: pools.reduce(0) { $0 + $1.total }, free: pools.reduce(0) { $0 + $1.free })
    }

    private static func timeToFull(_ seconds: Double) -> String {
        if seconds < 60 { return T("不到 1 分钟写满") }
        return seconds < 7200 ? T("约 {0} 分钟写满", Int(seconds / 60)) : T("约 {0} 小时写满", Int(seconds / 3600))
    }
}
