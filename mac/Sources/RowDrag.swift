import AppKit
import SwiftUI

/// 一个列表里正在进行的拖动
final class RowDrag: ObservableObject {
    @Published fileprivate(set) var dragging: String?
    fileprivate let handles = NSHashTable<DragHandle.HandleView>.weakObjects()
}

/// 盖在设备那一行上，按住上下拖动可以换位置，单击算选中。
/// 用 AppKit 视图是因为侧边栏按住空白处会移动整个窗口，这里要拦下来。
struct DragHandle: NSViewRepresentable {
    let drag: RowDrag
    let key: String
    /// 只能在同一组里换位置
    let group: String
    /// 把 key 移到 target 的位置，down 表示往下
    let move: (_ key: String, _ target: String, _ down: Bool) -> Void
    var tap: () -> Void = {}

    func makeNSView(context: Context) -> HandleView {
        let view = HandleView(row: self)
        drag.handles.add(view)
        return view
    }
    func updateNSView(_ view: HandleView, context: Context) { view.row = self }

    final class HandleView: NSView {
        fileprivate(set) var row: DragHandle
        private var start: CGFloat = 0
        private var moved = false

        init(row: DragHandle) {
            self.row = row
            super.init(frame: .zero)
        }

        required init?(coder: NSCoder) { nil }

        override var mouseDownCanMoveWindow: Bool { false }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

        private var area: NSRect { convert(bounds, to: nil) }

        override func mouseDown(with event: NSEvent) {
            start = event.locationInWindow.y
            moved = false
        }

        override func mouseDragged(with event: NSEvent) {
            let y = event.locationInWindow.y
            if !moved {
                guard abs(y - start) > 4 else { return }
                moved = true
                row.drag.dragging = row.key
            }
            let own = area
            for other in row.drag.handles.allObjects where other !== self && other.window === window && other.row.group == row.group {
                let place = other.area
                guard place.minY <= y, y < place.maxY else { continue }
                let down = place.midY < own.midY
                // 各行高度不同：换过去以后鼠标仍在这一行上才换，不然会来回跳
                if down ? y <= place.minY + own.height : y >= place.maxY - own.height { row.move(row.key, other.row.key, down) }
                return
            }
        }

        override func mouseUp(with event: NSEvent) {
            if !moved { row.tap() }
            row.drag.dragging = nil
        }
    }
}
