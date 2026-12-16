using System.Collections.ObjectModel;

namespace UsbChecker;

/// <summary>排过序的一个设备。Key 精确到接口，换了接口后靠 PrefKey 认出同一种设备。</summary>
public sealed record OrderItem(string Key, string PrefKey);

/// <summary>用户拖出来的设备顺序，主窗口和侧边栏共用。没排过的设备（例如新插上的、集线器）留在原来的位置。</summary>
internal static class DeviceOrder
{
    static int Rank(List<OrderItem> order, DeviceNode n)
    {
        int i = order.FindIndex(o => o.Key.Equals(n.Key, StringComparison.OrdinalIgnoreCase));
        if (i < 0 && n.PrefKey.Length > 0) i = order.FindIndex(o => o.PrefKey == n.PrefKey);
        return i < 0 ? int.MaxValue : i;
    }

    public static List<DeviceNode> Sort(List<OrderItem> order, IEnumerable<DeviceNode> nodes)
    {
        var list = nodes.ToList();
        var known = list.Select((n, i) => (Node: n, Place: i, Rank: Rank(order, n))).Where(x => x.Rank < int.MaxValue).ToList();
        foreach (var (place, node) in known.Select(x => x.Place).Zip(known.OrderBy(x => x.Rank).Select(x => x.Node))) list[place] = node;
        return list;
    }

    /// <summary>记住这些设备的新顺序。它们只在自己原来占的位置之间互换，不影响和其他设备的先后。</summary>
    public static void Remember(List<OrderItem> order, IReadOnlyList<DeviceNode> nodes)
    {
        var places = nodes.Select(n => Rank(order, n)).Where(i => i < int.MaxValue).Distinct().Order().ToList();
        for (int i = 0; i < nodes.Count; i++)
        {
            var item = new OrderItem(nodes[i].Key, nodes[i].PrefKey);
            if (i < places.Count) order[places[i]] = item;
            else order.Add(item);
        }
    }

    /// <summary>把列表变成想要的样子，只动有变化的行。</summary>
    public static void Arrange(ObservableCollection<DeviceNode> list, IReadOnlyList<DeviceNode> wanted)
    {
        for (int i = 0; i < wanted.Count; i++)
        {
            int at = list.IndexOf(wanted[i]);
            if (at < 0) list.Insert(i, wanted[i]);
            else if (at != i) list.Move(at, i);
        }
        while (list.Count > wanted.Count) list.RemoveAt(list.Count - 1);
    }
}
