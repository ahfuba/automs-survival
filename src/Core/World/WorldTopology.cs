using System.Numerics;

namespace Automs.Core.World;

/// <summary>
/// The single place that knows the world's shape. All position math (bounds, distances,
/// chunk lookups) goes through here, so turning on east–west wrapping later only changes
/// this class instead of every system in the game.
/// </summary>
public sealed class WorldTopology
{
    private readonly int _chunkShift;
    private readonly int _chunkMask;

    public WorldTopology(WorldSettings settings)
    {
        settings.Validate();
        Settings = settings;
        _chunkShift = BitOperations.Log2((uint)settings.ChunkSize);
        _chunkMask = settings.ChunkSize - 1;
    }

    public WorldSettings Settings { get; }

    /// <summary>
    /// Whether a block position exists in the world. With wrapping on, any X exists
    /// (it maps back into range); use <see cref="Canonicalize"/> before storing it.
    /// </summary>
    public bool Contains(BlockPos pos) =>
        pos.Y >= Settings.MinY && pos.Y < Settings.MaxY &&
        pos.Z >= Settings.MinZ && pos.Z < Settings.MinZ + Settings.DepthBlocks &&
        (Settings.WrapEastWest || (pos.X >= Settings.MinX && pos.X < Settings.MinX + Settings.WidthBlocks));

    /// <summary>Maps a position onto its one stored form (wraps X when wrapping is on).</summary>
    public BlockPos Canonicalize(BlockPos pos) =>
        Settings.WrapEastWest ? pos with { X = WrapX(pos.X) } : pos;

    /// <summary>The shortest offset from <paramref name="from"/> to <paramref name="to"/>, across the seam if shorter.</summary>
    public BlockDelta Delta(BlockPos from, BlockPos to)
    {
        long dx = (long)to.X - from.X;
        if (Settings.WrapEastWest)
        {
            long width = Settings.WidthBlocks;
            dx = ((dx % width) + width) % width;
            if (dx >= width / 2)
                dx -= width;
        }
        return new BlockDelta((int)dx, to.Y - from.Y, to.Z - from.Z);
    }

    public long DistanceSquared(BlockPos a, BlockPos b) => Delta(a, b).LengthSquared;

    public ChunkPos ChunkOf(BlockPos pos)
    {
        var p = Canonicalize(pos);
        return new ChunkPos(p.X >> _chunkShift, p.Y >> _chunkShift, p.Z >> _chunkShift);
    }

    /// <summary>The position of a block inside its chunk, each axis 0 to ChunkSize − 1.</summary>
    public (int X, int Y, int Z) LocalInChunk(BlockPos pos)
    {
        var p = Canonicalize(pos);
        return (p.X & _chunkMask, p.Y & _chunkMask, p.Z & _chunkMask);
    }

    /// <summary>The block containing a world-space point (meters), using floor so negatives round down.</summary>
    public BlockPos BlockAt(double x, double y, double z) =>
        new((int)Math.Floor(x), (int)Math.Floor(y), (int)Math.Floor(z));

    private int WrapX(int x)
    {
        long width = Settings.WidthBlocks;
        long offset = ((long)x - Settings.MinX) % width;
        if (offset < 0)
            offset += width;
        return (int)(Settings.MinX + offset);
    }
}
