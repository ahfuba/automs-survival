using System.Collections.Concurrent;
using System.IO.Compression;
using Automs.Core.Content;

namespace Automs.Core.World;

/// <summary>
/// How a changed chunk column looks from afar, for the long view (which otherwise draws the world
/// from the seed): the ground as it is now, at each metre, and the blocks standing on it that the
/// seed doesn't know about (builds) or that make trees. Made by the server from the real cells and
/// sent to every client; immutable.
/// </summary>
/// <remarks>
/// <para>The ground is the top of the highest solid cell that the seed would also have put there
/// and that isn't part of a tree, so a dug pit or a flattened hill shows, and a felled tree is gone.</para>
/// <para>The blocks are every cell that is wood or leaves, or that differs from what the seed made,
/// and that touches open air (inner cells never show): a house is its walls and roof.</para>
/// </remarks>
public sealed class FarColumn
{
    /// <summary>A column with no ground found in the heights looked at.</summary>
    public const short NoGround = short.MinValue;

    /// <summary>At most this many blocks are kept per column (the rest of a huge build is left out).</summary>
    public const int MaxBlocks = 32768;

    public FarColumn(int x, int z, int size, int low, int high, short[] surface, ushort[] top, FarBlock[] blocks)
    {
        X = x;
        Z = z;
        Size = size;
        Low = low;
        High = high;
        Surface = surface;
        Top = top;
        Blocks = blocks;
    }

    /// <summary>The chunk column (in chunks).</summary>
    public int X { get; }
    public int Z { get; }

    /// <summary>Cells along a side (the chunk size).</summary>
    public int Size { get; }

    /// <summary>The cell heights that changes have reached (lowest and highest), so the next summary looks at least there.</summary>
    public int Low { get; }
    public int High { get; }

    /// <summary>Per cell column (x + z × size): one past the top ground cell, in cells, or <see cref="NoGround"/>.</summary>
    public short[] Surface { get; }

    /// <summary>Per cell column: the ground's top block.</summary>
    public ushort[] Top { get; }

    /// <summary>Builds and trees: the blocks that show, in world cells.</summary>
    public FarBlock[] Blocks { get; }

    /// <summary>The ground at a world cell column inside this one, or null where none was found.</summary>
    public (int Surface, ushort Block)? GroundAt(int x, int z)
    {
        var i = (x - X * Size) + (z - Z * Size) * Size;
        return Surface[i] == NoGround ? null : (Surface[i], Top[i]);
    }

    /// <summary>
    /// Works out a column's summary from the world as it is now. <paramref name="low"/> and
    /// <paramref name="high"/> are cell heights that changed (the summary looks there and around
    /// the natural ground). Reads chunks not in memory from the save or the seed without keeping them.
    /// </summary>
    public static FarColumn Summarize(VoxelWorld world, int cx, int cz, int low, int high)
    {
        var settings = world.Topology.Settings;
        var size = settings.ChunkSize;
        var content = world.Content;
        var generator = world.Generator;
        int x0 = cx * size, z0 = cz * size;

        // Look from above the trees on the natural ground (or the highest change) down to below it.
        int naturalLow = int.MaxValue, naturalHigh = int.MinValue;
        foreach (var (dx, dz) in new[] { (0, 0), (size - 1, 0), (0, size - 1), (size - 1, size - 1), (size / 2, size / 2) })
        {
            var h = generator.SurfaceHeight(x0 + dx, z0 + dz);
            naturalLow = Math.Min(naturalLow, h);
            naturalHigh = Math.Max(naturalHigh, h);
        }
        var cellsPerMetre = Grid.CellsPerMeter;
        var top = Math.Min(settings.MaxY - 1, Math.Max(high, naturalHigh + 48 * cellsPerMetre));
        var bottom = Math.Max(settings.MinY, Math.Min(low, naturalLow - 24 * cellsPerMetre));
        int layerTop = FloorDiv(top, size), layerBottom = FloorDiv(bottom, size);

        var chunks = new Dictionary<int, (Chunk Now, Chunk? Seed)>();
        for (var layer = layerTop; layer >= layerBottom; layer--)
        {
            var pos = new ChunkPos(cx, layer, cz);
            var now = world.Peek(pos);
            chunks[layer] = (now, now.IsModified ? generator.Generate(pos) : null);
        }

        ushort At(int lx, int y, int lz)
        {
            if (lx < 0 || lz < 0 || lx >= size || lz >= size || !chunks.TryGetValue(FloorDiv(y, size), out var c))
                return GameContent.Air;
            return c.Now.Get(lx, y - FloorDiv(y, size) * size, lz);
        }

        var leaves = new bool[content.BranchTable.Length];
        for (var id = 0; id < leaves.Length; id++)
            leaves[id] = content.Block((ushort)id).Sound == BlockSound.Leaves;
        bool Tree(ushort id) => content.BranchTable[id] || leaves[id];

        var surface = new short[size * size];
        var tops = new ushort[size * size];
        Array.Fill(surface, NoGround);
        var blocks = new List<FarBlock>();
        for (var lz = 0; lz < size; lz++)
        for (var lx = 0; lx < size; lx++)
        {
            var column = lx + lz * size;
            for (var y = layerTop * size + size - 1; y >= layerBottom * size; y--)
            {
                var layer = FloorDiv(y, size);
                var (now, seed) = chunks[layer];
                var ly = y - layer * size;
                var id = now.Get(lx, ly, lz);
                if (!content.IsSolid(id))
                    continue;
                var built = seed is not null && seed.Get(lx, ly, lz) != id;
                if (built || Tree(id))
                {
                    if (blocks.Count < MaxBlocks && Exposed(lx, y, lz))
                        blocks.Add(new FarBlock(x0 + lx, y, z0 + lz, id));
                    continue;
                }
                surface[column] = (short)Math.Clamp(y + 1, short.MinValue + 1, short.MaxValue);
                tops[column] = id;
                break; // the ground: what lies under it doesn't show
            }
        }
        return new FarColumn(cx, cz, size, Math.Min(low, bottom), Math.Max(high, top), surface, tops, [.. blocks]);

        bool Exposed(int lx, int y, int lz) =>
            !content.IsSolid(At(lx + 1, y, lz)) || !content.IsSolid(At(lx - 1, y, lz)) ||
            !content.IsSolid(At(lx, y + 1, lz)) || !content.IsSolid(At(lx, y - 1, lz)) ||
            !content.IsSolid(At(lx, y, lz + 1)) || !content.IsSolid(At(lx, y, lz - 1));
    }

    // ---------------------------------------------------------------- sending

    public byte[] Encode()
    {
        using var output = new MemoryStream();
        using (var zip = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new BinaryWriter(zip))
        {
            w.Write(X); w.Write(Z); w.Write(Size); w.Write(Low); w.Write(High);
            foreach (var h in Surface)
                w.Write(h);
            foreach (var t in Top)
                w.Write(t);
            w.Write(Blocks.Length);
            foreach (var b in Blocks)
            {
                w.Write((byte)(b.X - X * Size));
                w.Write((byte)(b.Z - Z * Size));
                w.Write(b.Y);
                w.Write(b.Id);
            }
        }
        return output.ToArray();
    }

    public static FarColumn Decode(byte[] data)
    {
        using var zip = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
        using var r = new BinaryReader(zip);
        int x = r.ReadInt32(), z = r.ReadInt32(), size = r.ReadInt32(), low = r.ReadInt32(), high = r.ReadInt32();
        if (size is < 1 or > 255)
            throw new InvalidDataException($"bad far column size {size}");
        var surface = new short[size * size];
        var top = new ushort[size * size];
        for (var i = 0; i < surface.Length; i++)
            surface[i] = r.ReadInt16();
        for (var i = 0; i < top.Length; i++)
            top[i] = r.ReadUInt16();
        var count = r.ReadInt32();
        if (count is < 0 or > MaxBlocks)
            throw new InvalidDataException($"bad far block count {count}");
        var blocks = new FarBlock[count];
        for (var i = 0; i < count; i++)
        {
            int bx = r.ReadByte(), bz = r.ReadByte(), by = r.ReadInt32();
            blocks[i] = new FarBlock(x * size + bx, by, z * size + bz, r.ReadUInt16());
        }
        return new FarColumn(x, z, size, low, high, surface, top, blocks);
    }

    public bool SameAs(FarColumn other) =>
        X == other.X && Z == other.Z && Size == other.Size &&
        Surface.AsSpan().SequenceEqual(other.Surface) && Top.AsSpan().SequenceEqual(other.Top) && Blocks.AsSpan().SequenceEqual(other.Blocks);

    public static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
}

/// <summary>A block standing on the ground of a changed column (a build, or part of a tree), in world cells.</summary>
public readonly record struct FarBlock(int X, int Y, int Z, ushort Id);

/// <summary>
/// The changed columns a client knows of, for the long view: from the server, as they change.
/// Thread-safe (the long view's builders read it).
/// </summary>
public sealed class FarEdits
{
    private readonly ConcurrentDictionary<(int X, int Z), FarColumn> _columns = new();

    /// <summary>Raised (on the thread that set it) when a column's summary changes.</summary>
    public event Action<FarColumn>? Changed;

    public int Count => _columns.Count;

    public IEnumerable<FarColumn> All => _columns.Values;

    public FarColumn? Get(int chunkX, int chunkZ) => _columns.GetValueOrDefault((chunkX, chunkZ));

    public void Set(FarColumn column)
    {
        _columns[(column.X, column.Z)] = column;
        Changed?.Invoke(column);
    }

    public void Clear() => _columns.Clear();

    /// <summary>The changed column holding a world cell column, if any.</summary>
    public FarColumn? At(int x, int z, int chunkSize) =>
        _columns.IsEmpty ? null : _columns.GetValueOrDefault((FarColumn.FloorDiv(x, chunkSize), FarColumn.FloorDiv(z, chunkSize)));
}
