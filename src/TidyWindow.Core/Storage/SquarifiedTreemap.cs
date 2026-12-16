namespace TidyWindow.Next.Core;

/// <summary>One thing inside a folder, shown as a small block inside the folder's own tile. A preview named <see cref="SquarifiedTreemap.OtherName"/> stands for everything else in the folder.</summary>
public readonly record struct TreemapPreview(string Name, long Bytes, FileCategory Category, bool IsFolder);

/// <summary>Something to draw as a tile: a folder or file and the bytes it takes. <paramref name="Preview"/> is what the biggest folders show of their own contents, biggest first.</summary>
public readonly record struct TreemapItem(int NodeId, string Name, long Bytes, FileCategory Category, bool IsFolder, IReadOnlyList<TreemapPreview>? Preview = null);

/// <summary>A placed tile. X, Y, Width and Height are in the units of the area given to the layout; <see cref="Share"/> is its part of everything drawn, 0 to 1.</summary>
public sealed record TreemapTile(int NodeId, string Name, string SizeText, double Share, FileCategory Category, bool IsFolder, bool IsOther, double X, double Y, double Width, double Height, IReadOnlyList<TreemapPreview>? Preview = null);

/// <summary>
/// Lays out a treemap with the squarified algorithm (Bruls, Huizing and van Wijk): tiles are added to a row along the shorter side of the space left for as long as that makes
/// their worst shape more square, then the row is closed and the next begins. Squarish tiles are the ones whose size the eye can compare and whose name fits. Free of any UI,
/// so the same numbers can be checked in a test and drawn by the control.
/// </summary>
public static class SquarifiedTreemap
{
    public const int DefaultMaxTiles = 48;
    /// <summary>A tile smaller than this part of the whole is too small to read, and joins the "Other items" tile instead.</summary>
    public const double DefaultMinShare = 0.006;
    public const string OtherName = "Other items";

    /// <param name="items">What to draw, in any order. Anything with no bytes is left out.</param>
    /// <param name="remainderBytes">Bytes that belong in the space but are not listed in <paramref name="items"/> (a folder's smaller files); they join the "Other items" tile.</param>
    /// <param name="maxTiles">The most tiles, the "Other items" tile included.</param>
    /// <param name="minShare">The smallest part of the whole that gets a tile of its own.</param>
    public static IReadOnlyList<TreemapTile> Layout(IEnumerable<TreemapItem> items, long remainderBytes, double width, double height, int maxTiles = DefaultMaxTiles, double minShare = DefaultMinShare)
    {
        // Lists that come biggest first (the page's do) are used as they are; anything else is sorted, keeping the order of equals.
        var given = items as IReadOnlyList<TreemapItem> ?? items.ToList();
        var sorted = IsBiggestFirst(given) ? given : given.Where(x => x.Bytes > 0).OrderByDescending(x => x.Bytes).ToList();
        var total = sorted.Sum(x => x.Bytes) + Math.Max(remainderBytes, 0);
        if (total <= 0 || width <= 0 || height <= 0) return [];

        // Whatever is too small to read, or does not fit in the tile budget, becomes one tile. A single leftover with nothing to join is just shown as it is.
        var shown = 0;
        while (shown < sorted.Count && shown < maxTiles - 1 && sorted[shown].Bytes >= minShare * total) shown++;
        if (shown == sorted.Count - 1 && remainderBytes <= 0) shown++;
        var otherBytes = sorted.Skip(shown).Sum(x => x.Bytes) + Math.Max(remainderBytes, 0);

        // "Other items" always goes last, so it is the tile in the far corner whatever its size, and the named folders keep their places by rank.
        var tiles = new List<(TreemapItem Item, bool Other)>(shown + 1);
        for (var i = 0; i < shown; i++) tiles.Add((sorted[i], false));
        if (otherBytes > 0) tiles.Add((new TreemapItem(-1, OtherName, otherBytes, FileCategory.Other, false), true));
        return Squarify(tiles, total, width, height);
    }

    private static bool IsBiggestFirst(IReadOnlyList<TreemapItem> items)
    {
        if (items.Count == 0 || items[0].Bytes <= 0) return items.Count == 0;
        for (var i = 1; i < items.Count; i++) if (items[i].Bytes > items[i - 1].Bytes || items[i].Bytes <= 0) return false;
        return true;
    }

    private static List<TreemapTile> Squarify(List<(TreemapItem Item, bool Other)> tiles, long total, double width, double height)
    {
        var placed = new List<TreemapTile>(tiles.Count);
        var scale = width * height / total;
        double x = 0, y = 0, w = width, h = height;
        var start = 0;
        while (start < tiles.Count)
        {
            var side = Math.Min(w, h);
            var end = start + 1;
            double sum = tiles[start].Item.Bytes * scale, largest = sum, smallest = sum;
            var worst = Worst(sum, largest, smallest, side);
            while (end < tiles.Count)
            {
                var area = tiles[end].Item.Bytes * scale;
                var next = Worst(sum + area, Math.Max(largest, area), Math.Min(smallest, area), side);
                if (next > worst) break;
                sum += area; largest = Math.Max(largest, area); smallest = Math.Min(smallest, area); worst = next;
                end++;
            }

            // The row fills the whole shorter side: a column down the left when the space is wider than tall, a strip along the top otherwise.
            var wide = w >= h;
            var thickness = sum / side;
            var at = wide ? y : x;
            for (var i = start; i < end; i++)
            {
                var length = tiles[i].Item.Bytes * scale / thickness;
                if (i == end - 1) length = (wide ? y + h : x + w) - at;
                var (item, other) = tiles[i];
                placed.Add(new TreemapTile(item.NodeId, item.Name, StorageText.Size(item.Bytes), item.Bytes / (double)total, item.Category, item.IsFolder, other,
                    wide ? x : at, wide ? at : y, wide ? thickness : length, wide ? length : thickness, item.Preview));
                at += length;
            }
            if (wide) { x += thickness; w -= thickness; } else { y += thickness; h -= thickness; }
            start = end;
        }
        return placed;
    }

    /// <summary>The worst (largest) aspect ratio in a row of the given total, largest and smallest area laid along <paramref name="side"/>.</summary>
    private static double Worst(double sum, double largest, double smallest, double side)
    {
        var square = side * side;
        return Math.Max(square * largest / (sum * sum), sum * sum / (square * smallest));
    }
}
