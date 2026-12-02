namespace Automs.Core.World;

/// <summary>A block (cell) position in the terrain grid, in whole blocks (1 block = 1 m).</summary>
public readonly record struct BlockPos(int X, int Y, int Z)
{
    public BlockPos Offset(int dx, int dy, int dz) => new(X + dx, Y + dy, Z + dz);

    public override string ToString() => $"({X}, {Y}, {Z})";
}

/// <summary>A chunk position: which chunk-sized cube of the terrain grid.</summary>
public readonly record struct ChunkPos(int X, int Y, int Z)
{
    public override string ToString() => $"[{X}, {Y}, {Z}]";
}

/// <summary>
/// The shortest offset between two positions. With east–west wrapping on, this may cross the
/// world seam, so always use it instead of subtracting positions yourself.
/// </summary>
public readonly record struct BlockDelta(int X, int Y, int Z)
{
    public long LengthSquared => (long)X * X + (long)Y * Y + (long)Z * Z;
}
