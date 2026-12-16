import SwiftUI

/// 一块盘一行
struct TransferRow: View {
    let line: TransferLine
    let color: Color

    var body: some View {
        VStack(alignment: .leading, spacing: 3) {
            HStack(spacing: 8) {
                Text(line.name).lineLimit(1).help(line.name)
                Spacer(minLength: 0)
                Text(line.rateText).foregroundColor(Theme.accent).fixedSize()
            }
            if let share = line.share { UsageBar(share: share, color: line.full ? Theme.danger : color, height: 4) }
            Text(line.totalText).font(.system(size: 11)).foregroundColor(Theme.muted).fixedSize(horizontal: false, vertical: true)
        }
    }
}

struct TransferList: View {
    let lines: [TransferLine]
    let color: Color

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            ForEach(lines) { line in TransferRow(line: line, color: color) }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// 主窗口里设备上面的面板
struct TransferPanel: View {
    @ObservedObject var transfer: DiskTransfer
    @ObservedObject var settings: AppSettings

    var body: some View {
        if settings.transferPinned || (transfer.state.copying && settings.showTransfer) {
            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Text(T("硬盘传输")).fontWeight(.semibold)
                    Spacer()
                    Text(transfer.state.summary).foregroundColor(Theme.accent)
                }
                if transfer.state.active { lists } else { idle }
            }
            .font(.system(size: 13))
            .padding(EdgeInsets(top: 12, leading: 16, bottom: 12, trailing: 16))
            .background(RoundedRectangle(cornerRadius: 14).fill(Theme.panel))
            .overlay(RoundedRectangle(cornerRadius: 14).stroke(Theme.line))
        }
    }

    @ViewBuilder private var lists: some View {
        HStack(spacing: 12) {
            TransferList(lines: transfer.state.sources, color: Theme.accent)
            Image(systemName: "arrow.right").foregroundColor(Theme.accent)
            TransferList(lines: transfer.state.destinations, color: Color(hex: 0x5BD68A))
        }
        Text(transfer.state.note).font(.system(size: 11)).foregroundColor(Theme.muted)
    }

    private var idle: some View {
        Text(T("现在没有盘在写入。开始拷文件后，这里会显示从哪几块盘写到哪块盘，各自多快。"))
            .foregroundColor(Theme.muted)
            .fixedSize(horizontal: false, vertical: true)
    }
}

/// 固定显示或取消固定。拷文件时自动出现的面板由「自定义」里的开关控制。
struct TransferButton: View {
    @ObservedObject var settings: AppSettings

    var body: some View {
        Button { settings.transferPinned.toggle() } label: {
            Image(systemName: "externaldrive").foregroundColor(settings.transferPinned ? Theme.accent : Theme.text)
        }
        .help(T("硬盘传输：看哪几块盘正在往哪块盘写"))
    }
}

/// 小窗最下面的一块
struct TransferCard: View {
    @ObservedObject var transfer: DiskTransfer
    @ObservedObject var settings: AppSettings

    var body: some View {
        if transfer.state.active && (settings.transferPinned || (transfer.state.copying && settings.showTransfer)) {
            VStack(alignment: .leading, spacing: 5) {
                Text(T("从")).font(.system(size: 11)).foregroundColor(Theme.muted)
                TransferList(lines: transfer.state.sources, color: Theme.accent)
                Text(T("写到")).font(.system(size: 11)).foregroundColor(Theme.muted).padding(.top, 3)
                TransferList(lines: transfer.state.destinations, color: Color(hex: 0x5BD68A))
            }
            .font(.system(size: 12.5))
            .padding(EdgeInsets(top: 7, leading: 10, bottom: 9, trailing: 10))
            .background(RoundedRectangle(cornerRadius: 11).fill(Theme.card))
            .padding(EdgeInsets(top: 6, leading: 2, bottom: 2, trailing: 2))
        }
    }
}
