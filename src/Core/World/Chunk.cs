using Automs.Core.Fluids;

namespace Automs.Core.World;

/// <summary>
/// A cube of terrain-grid cells. Cells hold block runtime IDs. A chunk that is one block all
/// through (sky, deep rock) stores just that ID and no array, so most of the world costs nothing.
/// </summary>
/// <remarks>
/// Saving converts runtime IDs to names through a per-chunk palette, so saves never depend on
/// registration order.
/// </remarks>
public sealed class Chunk
{
    private ushort[]? _cells;
    private ushort _uniform; // every cell's block while _cells is null
    private ulong[]? _worked; // a bit per cell, null while no cell was worked
    private byte[]? _rotations; // null while every cell has rotation 0
    private byte[]? _shapes; // null while every cell has shape 0 (a whole block; see Branches)
    private ushort[]? _fluids; // packed Fluid per cell; null while the chunk holds none

    public Chunk(ChunkPos pos, int size)
    {
        Pos = pos;
        Size = size;
    }

    public ChunkPos Pos { get; }
    public int Size { get; }
    public int Volume => Size * Size * Size;

    public bool IsAllAir => _cells is null && _uniform == 0;

    /// <summary>The block every cell holds, if the chunk is one block all through; else null.</summary>
    public ushort? Uniform => _cells is null ? _uniform : null;

    /// <summary>True once a player (not the generator) has changed it. Unmodified chunks can always be regenerated.</summary>
    public bool IsModified { get; private set; }

    /// <summary>True when it has changes not yet written to disk.</summary>
    public bool NeedsSave { get; private set; }

    /// <summary>Called after the chunk has been written to disk.</summary>
    public void MarkSaved() => NeedsSave = false;

    /// <summary>
    /// Rebuilds a chunk read from a save file. It counts as modified (it differs from the
    /// generator) but not unsaved. With <paramref name="cells"/> null, every cell is <paramref name="uniform"/>.
    /// </summary>
    public static Chunk FromSave(ChunkPos pos, int size, ushort[]? cells, bool[]? worked, byte[]? rotations = null, ushort uniform = 0, byte[]? shapes = null, ushort[]? fluids = null) =>
        new(pos, size) { _cells = cells, _uniform = cells is null ? uniform : (ushort)0, _worked = Pack(worked), _rotations = rotations, _shapes = shapes, _fluids = fluids, IsModified = true };

    private static ulong[]? Pack(bool[]? flags)
    {
        if (flags is null)
            return null;
        var bits = new ulong[(flags.Length + 63) / 64];
        for (var i = 0; i < flags.Length; i++)
            if (flags[i])
                bits[i >> 6] |= 1UL << i;
        return bits;
    }

    /// <summary>A generated chunk that is one block all through.</summary>
    public static Chunk Filled(ChunkPos pos, int size, ushort id) => new(pos, size) { _uniform = id };

    /// <summary>Direct read access to the rotations for saving. Null when every cell has rotation 0.</summary>
    public byte[]? Rotations => _rotations;

    /// <summary>How the block in a cell is turned (<see cref="Content.BlockRotations"/>); 0 for most.</summary>
    public byte GetRotation(int x, int y, int z) => _rotations is null ? (byte)0 : _rotations[Index(x, y, z)];

    /// <summary>Direct read access to the shapes for saving. Null when every cell has shape 0.</summary>
    public byte[]? Shapes => _shapes;

    /// <summary>A cell's shape: how thick a branch is (<see cref="Branches"/>); 0 for a whole block.</summary>
    public byte GetShape(int x, int y, int z) => _shapes is null ? (byte)0 : _shapes[Index(x, y, z)];

    /// <summary>The fluid in every cell (packed <see cref="Fluid"/>s), for saving and drawing. Null when there is none.</summary>
    public ushort[]? Fluids => _fluids;

    public Fluid GetFluid(int index) => _fluids is null ? Fluid.None : new Fluid(_fluids[index]);

    public Fluid GetFluid(int x, int y, int z) => GetFluid(Index(x, y, z));

    /// <summary>Changes the fluid in a cell (a flow, a bucket). Marks the chunk changed; returns false if nothing changed.</summary>
    public bool SetFluid(int index, Fluid fluid)
    {
        if (GetFluid(index) == fluid)
            return false;
        (_fluids ??= new ushort[Volume])[index] = fluid.Packed;
        IsModified = true;
        NeedsSave = true;
        return true;
    }

    /// <summary>Used by the generator: the fluid array (seas, lava), made if needed.</summary>
    public ushort[] AllocateFluidsForGeneration() => _fluids ??= new ushort[Volume];

    /// <summary>The worked flags for saving, one per cell (made on request). Null when no cell was worked.</summary>
    public bool[]? WorkedFlags
    {
        get
        {
            if (_worked is null)
                return null;
            var flags = new bool[Volume];
            for (var i = 0; i < flags.Length; i++)
                flags[i] = (_worked[i >> 6] & (1UL << i)) != 0;
            return flags;
        }
    }

    public int Index(int x, int y, int z) => x + Size * (y + Size * z);

    public ushort Get(int x, int y, int z) => _cells is null ? _uniform : _cells[Index(x, y, z)];

    public ushort Get(int index) => _cells is null ? _uniform : _cells[index];

    /// <summary>
    /// Changes a cell after generation (a player edit). Marks the chunk modified and the cell
    /// "worked" (a player's, never felled as a tree). With <paramref name="worked"/> false the
    /// cell counts as natural instead (a tree grown by a tool).
    /// </summary>
    public void Set(int x, int y, int z, ushort id, bool worked = true, byte rotation = 0, byte shape = 0)
    {
        if (_cells is null)
        {
            if (id == _uniform && rotation == 0 && shape == 0 && !worked)
                return;
            _cells = new ushort[Volume];
            if (_uniform != 0)
                Array.Fill(_cells, _uniform);
        }
        var index = Index(x, y, z);
        _cells[index] = id;
        if (worked)
            (_worked ??= new ulong[(Volume + 63) / 64])[index >> 6] |= 1UL << index;
        else if (_worked is not null)
            _worked[index >> 6] &= ~(1UL << index);
        if (rotation != 0)
            (_rotations ??= new byte[Volume])[index] = rotation;
        else if (_rotations is not null)
            _rotations[index] = 0;
        if (shape != 0)
            (_shapes ??= new byte[Volume])[index] = shape;
        else if (_shapes is not null)
            _shapes[index] = 0;
        IsModified = true;
        NeedsSave = true;
        _skyTops = null;
    }

    private byte[]? _skyTops;

    /// <summary>
    /// Per column (x + size·z): one above the highest cell that stops light (cost table: sky
    /// channel 15), or 0 if none does; the sky reaches every cell above it. Cached until a cell changes.
    /// </summary>
    public byte[] SkyTops(ReadOnlySpan<ushort> lightCost)
    {
        if (_skyTops is { } known)
            return known;
        var tops = new byte[Size * Size];
        for (var z = 0; z < Size; z++)
        for (var x = 0; x < Size; x++)
            for (var y = Size - 1; y >= 0; y--)
                if (lightCost[Get(x, y, z)] >> 12 == 15)
                {
                    tops[x + Size * z] = (byte)(y + 1);
                    break;
                }
        return _skyTops = tops;
    }

    /// <summary>Whether a player has dug or placed this cell. Only chunks with edits store this.</summary>
    public bool IsWorked(int x, int y, int z)
    {
        if (_worked is null)
            return false;
        var index = Index(x, y, z);
        return (_worked[index >> 6] & (1UL << index)) != 0;
    }

    public bool HasWorkedCells => _worked is not null;

    /// <summary>Direct access for the generator, mesher and codec. Null when the chunk is uniform (see <see cref="Uniform"/>).</summary>
    public ushort[]? Cells => _cells;

    /// <summary>Used by the generator to fill a new chunk.</summary>
    public ushort[] AllocateForGeneration() => _cells ??= new ushort[Volume];

    /// <summary>Used by the generator for branch shapes (see <see cref="Branches"/>).</summary>
    public byte[] AllocateRotationsForGeneration() => _rotations ??= new byte[Volume];

    /// <summary>Used by the generator: the shape array (branch thickness), made if needed.</summary>
    public byte[] AllocateShapesForGeneration() => _shapes ??= new byte[Volume];

    /// <summary>Used by the generator: a chunk whose cells turned out all the same drops its array.</summary>
    public void CompactAfterGeneration()
    {
        if (_cells is null || _rotations is not null || _worked is not null || _shapes is not null)
            return;
        var first = _cells[0];
        foreach (var id in _cells)
            if (id != first)
                return;
        _uniform = first;
        _cells = null;
        _skyTops = null;
    }
}
