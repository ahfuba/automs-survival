namespace Automs.Core.World;

/// <summary>
/// A cell split into 3 × 3 × 3 pieces, each its own block (or air). Used for player detail
/// (posts, beams, thin walls, finer stairs) and for natural ground finer than a whole block
/// (steps, slabs and bumps that the smooth terrain follows).
/// </summary>
/// <remarks>
/// <para>Immutable: an edit makes a new one, so meshing threads can read it while the game edits.</para>
/// <para>Piece <c>i</c> is at <c>(i % 3, i / 3 % 3, i / 9)</c> within the cell, in thirds of a block.</para>
/// </remarks>
public sealed class SplitCell
{
    public const int Side = 3;
    public const int Count = Side * Side * Side;

    private readonly ushort[] _pieces;

    private SplitCell(ushort[] pieces, bool worked, ushort main, int fill)
    {
        _pieces = pieces;
        Worked = worked;
        Main = main;
        Fill = fill;
    }

    /// <summary>
    /// Makes a split cell from 27 piece IDs. <paramref name="solid"/> says which IDs are solid
    /// (<c>GameContent.SolidTable</c>).
    /// </summary>
    public static SplitCell Create(ReadOnlySpan<ushort> pieces, bool worked, ReadOnlySpan<bool> solid)
    {
        if (pieces.Length != Count)
            throw new ArgumentException($"A split cell has {Count} pieces.", nameof(pieces));
        var copy = pieces.ToArray();
        // Main block: the most common solid piece (ties go to the lowest piece's block, so a
        // grass-topped dirt step reads as its bottom material only when that's really the most).
        var counts = new Dictionary<ushort, int>();
        var fill = 0;
        foreach (var id in copy)
        {
            if (!solid[id])
                continue;
            fill++;
            counts[id] = counts.GetValueOrDefault(id) + 1;
        }
        ushort main = 0;
        var best = 0;
        foreach (var id in copy)
        {
            if (!solid[id] || counts[id] <= best)
                continue;
            best = counts[id];
            main = id;
        }
        return new SplitCell(copy, worked, main, fill);
    }

    /// <summary>A cell whose pieces are all <paramref name="id"/>: the starting point for splitting a whole block.</summary>
    public static ushort[] Uniform(ushort id)
    {
        var pieces = new ushort[Count];
        Array.Fill(pieces, id);
        return pieces;
    }

    public static int Index(int x, int y, int z) => x + Side * (y + Side * z);

    public static (int X, int Y, int Z) Position(int index) => (index % Side, index / Side % Side, index / (Side * Side));

    public ReadOnlySpan<ushort> Pieces => _pieces;

    public ushort this[int index] => _pieces[index];

    public ushort Get(int x, int y, int z) => _pieces[Index(x, y, z)];

    /// <summary>True when a player has changed it: drawn as crisp pieces. Natural ones shape the smooth ground instead.</summary>
    public bool Worked { get; }

    /// <summary>The most common solid piece's block: what the cell counts as for footsteps, sounds and the like. Air if empty.</summary>
    public ushort Main { get; }

    /// <summary>How many of the 27 pieces are solid.</summary>
    public int Fill { get; }

    /// <summary>
    /// The same cell with one piece changed (and marked worked if <paramref name="worked"/>).
    /// </summary>
    public SplitCell With(int index, ushort id, bool worked, ReadOnlySpan<bool> solid)
    {
        var pieces = _pieces.ToArray();
        pieces[index] = id;
        return Create(pieces, Worked || worked, solid);
    }

    /// <summary>
    /// What the cell really is, when it no longer needs splitting: a whole block if all 27 pieces
    /// are the same block (air if empty). Null while it still needs to stay split.
    /// </summary>
    public ushort? AsWhole()
    {
        var first = _pieces[0];
        foreach (var id in _pieces)
            if (id != first)
                return null;
        return first;
    }
}
