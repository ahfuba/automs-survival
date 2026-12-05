namespace Automs.Core.Physics;

/// <summary>A box of whole blocks: <see cref="Min"/> is its lowest corner block, <see cref="Size"/> its extent in blocks.</summary>
public readonly record struct BlockBox((int X, int Y, int Z) Min, (int X, int Y, int Z) Size, int Kind)
{
    public int Volume => Size.X * Size.Y * Size.Z;
}

/// <summary>
/// Covers a set of blocks with as few boxes as it greedily can. A wall of blocks becomes one box
/// instead of hundreds, so the physics engine has far fewer contacts and none of the internal
/// edges between neighboring boxes that make resting bodies jitter.
/// </summary>
public static class BoxMerger
{
    /// <summary>
    /// Merges blocks into boxes. Blocks only merge with blocks of the same <paramref name="kind"/>
    /// (for example, leaves get smaller boxes than logs). Every block ends up in exactly one box.
    /// </summary>
    public static List<BlockBox> Merge(IEnumerable<(int X, int Y, int Z)> blocks, Func<(int X, int Y, int Z), int>? kind = null)
    {
        kind ??= _ => 0;
        var open = new Dictionary<(int, int, int), int>();
        foreach (var b in blocks)
            open[b] = kind(b);
        var boxes = new List<BlockBox>();
        // Go in a fixed order so the result doesn't depend on how the blocks were listed.
        foreach (var start in open.Keys.OrderBy(p => p.Item3).ThenBy(p => p.Item2).ThenBy(p => p.Item1).ToList())
        {
            if (!open.TryGetValue(start, out var k))
                continue;
            var (x0, y0, z0) = start;
            bool Free(int x, int y, int z) => open.TryGetValue((x, y, z), out var other) && other == k;

            // Grow along X, then the whole row along Y, then the whole slab along Z.
            var sx = 1;
            while (Free(x0 + sx, y0, z0))
                sx++;
            var sy = 1;
            while (Row(x0, y0 + sy, z0))
                sy++;
            var sz = 1;
            while (Slab(z0 + sz))
                sz++;

            for (var z = z0; z < z0 + sz; z++)
            for (var y = y0; y < y0 + sy; y++)
            for (var x = x0; x < x0 + sx; x++)
                open.Remove((x, y, z));
            boxes.Add(new BlockBox(start, (sx, sy, sz), k));

            bool Row(int x, int y, int z)
            {
                for (var i = 0; i < sx; i++)
                    if (!Free(x + i, y, z))
                        return false;
                return true;
            }

            bool Slab(int z)
            {
                for (var j = 0; j < sy; j++)
                    if (!Row(x0, y0 + j, z))
                        return false;
                return true;
            }
        }
        return boxes;
    }

    /// <summary>
    /// Merges the filled cells of a dense box (index <c>x + sizeX * (y + sizeY * z)</c>) into
    /// boxes, the same way as <see cref="Merge"/> but without hashing: fast enough for whole
    /// chunks of terrain.
    /// </summary>
    public static List<BlockBox> MergeGrid(ReadOnlySpan<bool> filled, int sizeX, int sizeY, int sizeZ)
    {
        var open = filled.ToArray();
        var boxes = new List<BlockBox>();
        int At(int x, int y, int z) => x + sizeX * (y + sizeY * z);
        for (var z0 = 0; z0 < sizeZ; z0++)
        for (var y0 = 0; y0 < sizeY; y0++)
        for (var x0 = 0; x0 < sizeX; x0++)
        {
            if (!open[At(x0, y0, z0)])
                continue;
            var sx = 1;
            while (x0 + sx < sizeX && open[At(x0 + sx, y0, z0)])
                sx++;
            var sy = 1;
            while (y0 + sy < sizeY && RowOpen(open, x0, sx, y0 + sy, z0))
                sy++;
            var sz = 1;
            while (z0 + sz < sizeZ && SlabOpen(open, x0, sx, y0, sy, z0 + sz))
                sz++;
            for (var z = z0; z < z0 + sz; z++)
            for (var y = y0; y < y0 + sy; y++)
                Array.Fill(open, false, At(x0, y, z), sx);
            boxes.Add(new BlockBox((x0, y0, z0), (sx, sy, sz), 0));
        }
        return boxes;

        bool RowOpen(bool[] o, int x, int sx, int y, int z)
        {
            var start = At(x, y, z);
            return Array.IndexOf(o, false, start, sx) < 0;
        }

        bool SlabOpen(bool[] o, int x, int sx, int y, int sy, int z)
        {
            for (var yy = y; yy < y + sy; yy++)
                if (!RowOpen(o, x, sx, yy, z))
                    return false;
            return true;
        }
    }
}
