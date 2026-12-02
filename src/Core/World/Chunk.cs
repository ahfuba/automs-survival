namespace Automs.Core.World;

/// <summary>
/// A cube of terrain-grid cells. Cells hold block runtime IDs. A chunk that is entirely
/// air stores no array at all, so the tall sky costs no memory.
/// </summary>
/// <remarks>
/// Saving will convert runtime IDs to names through a per-chunk palette, so saves never
/// depend on registration order.
/// </remarks>
public sealed class Chunk
{
    private ushort[]? _cells;

    public Chunk(ChunkPos pos, int size)
    {
        Pos = pos;
        Size = size;
    }

    public ChunkPos Pos { get; }
    public int Size { get; }

    public bool IsAllAir => _cells is null;

    /// <summary>True once a player (not the generator) has changed it. Unmodified chunks can always be regenerated.</summary>
    public bool IsModified { get; private set; }

    public int Index(int x, int y, int z) => x + Size * (y + Size * z);

    public ushort Get(int x, int y, int z) => _cells is null ? (ushort)0 : _cells[Index(x, y, z)];

    /// <summary>Changes a cell after generation. Marks the chunk modified.</summary>
    public void Set(int x, int y, int z, ushort id)
    {
        if (_cells is null)
        {
            if (id == 0)
                return;
            _cells = new ushort[Size * Size * Size];
        }
        _cells[Index(x, y, z)] = id;
        IsModified = true;
    }

    /// <summary>Direct access for the generator and mesher. Null when the chunk is all air.</summary>
    public ushort[]? Cells => _cells;

    /// <summary>Used by the generator to fill a new chunk.</summary>
    public ushort[] AllocateForGeneration() => _cells ??= new ushort[Size * Size * Size];
}
