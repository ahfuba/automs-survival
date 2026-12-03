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
    private bool[]? _worked;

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

    /// <summary>True when it has changes not yet written to disk.</summary>
    public bool NeedsSave { get; private set; }

    /// <summary>Called after the chunk has been written to disk.</summary>
    public void MarkSaved() => NeedsSave = false;

    /// <summary>Rebuilds a chunk read from a save file. It counts as modified (it differs from the generator) but not unsaved.</summary>
    public static Chunk FromSave(ChunkPos pos, int size, ushort[]? cells, bool[]? worked) =>
        new(pos, size) { _cells = cells, _worked = worked, IsModified = true };

    /// <summary>Direct read access to the worked flags for saving. Null when no cell was worked.</summary>
    public bool[]? WorkedFlags => _worked;

    public int Index(int x, int y, int z) => x + Size * (y + Size * z);

    public ushort Get(int x, int y, int z) => _cells is null ? (ushort)0 : _cells[Index(x, y, z)];

    /// <summary>
    /// Changes a cell after generation (a player edit). Marks the chunk modified and the cell
    /// "worked", so it is drawn as a crisp block instead of natural terrain.
    /// </summary>
    public void Set(int x, int y, int z, ushort id)
    {
        if (_cells is null)
        {
            if (id == 0)
                return;
            _cells = new ushort[Size * Size * Size];
        }
        var index = Index(x, y, z);
        _cells[index] = id;
        (_worked ??= new bool[Size * Size * Size])[index] = true;
        IsModified = true;
        NeedsSave = true;
    }

    /// <summary>Whether a player has dug or placed this cell. Only chunks with edits store this.</summary>
    public bool IsWorked(int x, int y, int z) => _worked is not null && _worked[Index(x, y, z)];

    public bool HasWorkedCells => _worked is not null;

    /// <summary>Direct access for the generator and mesher. Null when the chunk is all air.</summary>
    public ushort[]? Cells => _cells;

    /// <summary>Used by the generator to fill a new chunk.</summary>
    public ushort[] AllocateForGeneration() => _cells ??= new ushort[Size * Size * Size];
}
