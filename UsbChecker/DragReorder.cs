using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace UsbChecker;

/// <summary>按住一行上下拖动来换顺序。设备树里只能在同一个集线器下面换，因为树反映的是实际插在哪里。</summary>
internal sealed class DragReorder
{
    readonly ItemsControl _root;
    readonly DispatcherTimer _scroll = new() { Interval = TimeSpan.FromMilliseconds(40) };
    ItemsControl? _list;       // 被拖的行所在的那一层
    DeviceNode? _node;
    Point _pressed;
    bool _dragging;

    /// <summary>松开鼠标后给出这一层的新顺序。</summary>
    public event Action<IReadOnlyList<DeviceNode>>? Reordered;

    public bool Dragging => _dragging;

    public DragReorder(ItemsControl root)
    {
        _root = root;
        root.PreviewMouseLeftButtonDown += (_, e) => Press(e);
        root.PreviewMouseMove += (_, e) =>
        {
            if (_node == null) return;
            if (e.LeftButton != MouseButtonState.Pressed) { Finish(); return; }
            if (!_dragging && Math.Abs(e.GetPosition(root).Y - _pressed.Y) > 6) Start();
            if (_dragging) Follow();
        };
        root.PreviewMouseLeftButtonUp += (_, e) => { if (_dragging) e.Handled = true; Finish(); };
        root.LostMouseCapture += (_, _) => { if (_dragging && Mouse.Captured != root) Finish(); };
        _scroll.Tick += (_, _) => { ScrollAtEdge(); Follow(); };
    }

    void Press(MouseButtonEventArgs e)
    {
        Finish();
        for (var d = e.OriginalSource as DependencyObject; d != null && d != _root; d = Parent(d))
        {
            if (d is ButtonBase or Thumb or ScrollBar) return;
            if (d is FrameworkElement { DataContext: DeviceNode n } row && ItemsControl.ItemsControlFromItemContainer(row) is { } list)
            {
                (_list, _node, _pressed) = (list, n, e.GetPosition(_root));
                return;
            }
        }
    }

    static DependencyObject? Parent(DependencyObject d) => d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);

    void Start()
    {
        _dragging = true;
        Mouse.Capture(_root, CaptureMode.SubTree);
        _root.Cursor = Cursors.SizeNS;
        _scroll.Start();
    }

    void Follow()
    {
        if (_list != null && _node != null && !MoveTo(_list, _node, Mouse.GetPosition(_list).Y)) Finish();
    }

    /// <summary>让这一行跟到指定高度（相对于列表）。行高不同时也不会来回跳。</summary>
    /// <returns>列表已经重建、这一行不在了时返回 false。</returns>
    internal static bool MoveTo(ItemsControl list, DeviceNode node, double y)
    {
        if (list.ItemsSource is not ObservableCollection<DeviceNode> items) return false;
        for (int step = 0; step < items.Count; step++)
        {
            int at = items.IndexOf(node);
            if (at < 0 || Row(list, at) is not { } me) return false;
            me.Opacity = 0.6;
            var (top, height) = Place(list, me);
            int down = y > top + height ? 1 : y < top ? -1 : 0;
            if (down == 0) return true;

            int next = at + down;
            while (next >= 0 && next < items.Count && Row(list, next) is not { IsVisible: true }) next += down; // 跳过隐藏的行
            if (next < 0 || next >= items.Count) return true;
            var (nextTop, nextHeight) = Place(list, Row(list, next)!);
            if (down > 0 ? y < top + nextHeight : y >= nextTop + height) return true; // 换过去后鼠标不在这一行上，先不换
            items.Move(at, next);
            list.UpdateLayout();
        }
        return true;
    }

    static FrameworkElement? Row(ItemsControl list, int i) => list.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement;
    static (double Top, double Height) Place(ItemsControl list, FrameworkElement row) => (row.TranslatePoint(default, list).Y, row.ActualHeight);

    void ScrollAtEdge()
    {
        if (FindScroll() is not { } view) return;
        double y = Mouse.GetPosition(view).Y;
        if (y < 18) view.ScrollToVerticalOffset(view.VerticalOffset - 10);
        else if (y > view.ActualHeight - 18) view.ScrollToVerticalOffset(view.VerticalOffset + 10);
    }

    /// <summary>侧边栏的滚动区在列表外面，设备树的在里面。</summary>
    ScrollViewer? FindScroll()
    {
        for (DependencyObject? d = _root; d != null; d = VisualTreeHelper.GetParent(d)) if (d is ScrollViewer outer) return outer;
        for (DependencyObject? d = _root; d != null; d = VisualTreeHelper.GetChildrenCount(d) > 0 ? VisualTreeHelper.GetChild(d, 0) : null) if (d is ScrollViewer inner) return inner;
        return null;
    }

    void Finish()
    {
        bool moved = _dragging;
        var (list, node) = (_list, _node);
        (_dragging, _list, _node) = (false, null, null);
        _scroll.Stop();
        if (!moved) return;
        _root.Cursor = null;
        if (Mouse.Captured == _root) Mouse.Capture(null);
        if (node == null || list?.ItemsSource is not ObservableCollection<DeviceNode> items) return;
        if (list.ItemContainerGenerator.ContainerFromItem(node) is FrameworkElement row) row.ClearValue(UIElement.OpacityProperty);
        if (items.Contains(node)) Reordered?.Invoke(items.ToList());
    }
}
