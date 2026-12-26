namespace WirelessDeviceMonitor.Core;

/// <summary>The arithmetic of dragging items on the strip into another order.</summary>
public static class StripOrder
{
    /// <summary>Where each item sits (left edges, by its original index) once the dragged one has moved to another place in the row.</summary>
    public static double[] Lefts(IReadOnlyList<double> widths, int from, int to, double gap)
    {
        var lefts = new double[widths.Count];
        double x = 0;
        foreach (int i in Sequence(widths.Count, from, to)) { lefts[i] = x; x += widths[i] + gap; }
        return lefts;
    }

    /// <summary>The original indexes in their new sequence.</summary>
    public static List<int> Sequence(int count, int from, int to)
    {
        var order = Enumerable.Range(0, count).ToList();
        order.RemoveAt(from);
        order.Insert(to, from);
        return order;
    }

    /// <summary>
    /// The place whose centre is nearest to the dragged item's centre. Measured against where the item would
    /// come to rest, so items of different widths never swap back and forth under a still pointer.
    /// </summary>
    public static int Slot(IReadOnlyList<double> widths, int dragged, double centre, double gap)
    {
        int best = dragged;
        double nearest = double.MaxValue;
        for (int to = 0; to < widths.Count; to++)
        {
            double off = Math.Abs(Lefts(widths, dragged, to, gap)[dragged] + widths[dragged] / 2 - centre);
            if (off < nearest) { nearest = off; best = to; }
        }
        return best;
    }

    /// <summary>Applies a new order of the items on show to the full list; pinned devices that are out of sight keep their places.</summary>
    public static List<string> Merge(IReadOnlyList<string> all, IReadOnlyList<string> shown)
    {
        var set = shown.ToHashSet();
        var next = new Queue<string>(shown);
        return all.Select(id => set.Contains(id) ? next.Dequeue() : id).ToList();
    }
}
