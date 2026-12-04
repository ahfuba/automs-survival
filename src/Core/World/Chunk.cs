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
    private byte[]? _rotations; // null while every cell has rotation 0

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
    public static Chunk FromSave(ChunkPos pos, int size, ushort[]? cells, bool[]? worked, byte[]? rotations = null) =>
        new(pos, size) { _cells = cells, _worked = worked, _rotations = rotations, IsModified = true };

    /// <summary>Direct read access to the rotations for saving. Null when every cell has rotation 0.</summary>
    public byte[]? Rotations => _rotations;

    /// <summary>How the block in a cell is turned (<see cref="Content.BlockRotations"/>); 0 for most.</summary>
    public byte GetRotation(int x, int y, int z) => _rotations is null ? (byte)0 : _rotations[Index(x, y, z)];

    /// <summary>Direct read access to the worked flags for saving. Null when no cell was worked.</summary>
    public bool[]? WorkedFlags => _worked;

    public int Index(int x, int y, int z) => x + Size * (y + Size * z);

    public ushort Get(int x, int y, int z) => _cells is null ? (ushort)0 : _cells[Index(x, y, z)];

    /// <summary>
    /// Changes a cell after generation (a player edit). Marks the chunk modified and the cell
    /// "worked", so it is drawn as a crisp block instead of natural terrain. With
    /// <paramref name="worked"/> false the cell counts as natural instead (a tree grown by a tool).
    /// </summary>
    public void Set(int x, int y, int z, ushort id, bool worked = true, byte rotation = 0)
    {
        if (_cells is null)
        {
            if (id == 0)
                return;
            _cells = new ushort[Size * Size * Size];
        }
        var index = Index(x, y, z);
        _cells[index] = id;
        if (worked)
            (_worked ??= new bool[Size * Size * Size])[index] = true;
        else if (_worked is not null)
            _worked[index] = false;
        if (rotation != 0)
            (_rotations ??= new byte[Size * Size * Size])[index] = rotation;
        else if (_rotations is not null)
            _rotations[index] = 0;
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

    /// <summary>Used by the generator for turned blocks (a tree design's branches).</summary>
    public byte[] AllocateRotationsForGeneration() => _rotations ??= new byte[Size * Size * Size];
}
