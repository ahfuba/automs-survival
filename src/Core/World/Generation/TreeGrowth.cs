using System.Numerics;
using Automs.Core.Content;

namespace Automs.Core.World.Generation;

/// <summary>The kinds of tree the world grows.</summary>
public enum TreeSpecies { Oak, Pine }

/// <summary>One cell of a grown tree, from its root (the trunk's bottom cell is (0, 0, 0)).</summary>
public readonly record struct TreeCell(int X, int Y, int Z, ushort Id, byte Rotation, byte Shape);

/// <summary>
/// Grows one tree on the 1 m grid, branch by branch, the way the real tree grows:
/// <list type="bullet">
/// <item><b>Oak</b>: a short, thick trunk with surface roots; a few heavy limbs leaving it low
/// and spreading wide, crooked, each splitting near its end; a broad, lumpy dome of leaf clumps
/// at the twigs, wider than tall.</item>
/// <item><b>Pine</b>: the classic conifer: a tall, straight trunk with whorls of level branches
/// from near the ground to the tip, longest at the bottom, so the needles make a layered cone
/// with a pointed top.</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>Wood is grown as paths of cells, each cell knowing which neighbour it grew from. Then
/// every cell gets its thickness from what it carries: a branch is as thick as all the twigs
/// beyond it together (the pipe model, roughly √ of the twigs), so trunks taper into limbs and
/// twigs on their own. Thickness is the cell's shape (see <see cref="Branches"/>). Wood is bark
/// all round (<see cref="BlockRotations.Branch"/>): no cut rings at elbows and twig tips.</para>
/// <para>Deterministic: the same seed and ground always grow the same tree.</para>
/// </remarks>
public sealed class TreeGrowth
{
    /// <summary>How far any tree reaches sideways from its trunk, leaves included, in cells.</summary>
    public const int MaxRadius = 11;

    /// <summary>How far any tree reaches above its root cell, in cells.</summary>
    public const int MaxHeight = 22;

    private const int NoParent = 6; // the root: grows out of the ground

    private readonly Dictionary<(int X, int Y, int Z), int> _wood = []; // cell → side toward its parent
    private readonly List<(int X, int Y, int Z)> _order = [];             // wood in the order it grew
    private readonly HashSet<(int X, int Y, int Z)> _roots = [];
    private readonly HashSet<(int X, int Y, int Z)> _leaves = [];
    private ulong _random;

    private TreeGrowth() { }

    /// <summary>One per thread, its collections cleared and reused for each tree (growing a tree made a dozen of them).</summary>
    [ThreadStatic]
    private static TreeGrowth? _pooled;

    private void Reset(ulong seed)
    {
        _random = seed;
        _noiseSeed = 0;
        _wood.Clear();
        _order.Clear();
        _roots.Clear();
        _leaves.Clear();
        _carriedMap.Clear();
        _carriedDone = false;
    }

    /// <summary>
    /// Grows a tree. <paramref name="groundAt"/> gives the ground's top cell at a column, relative
    /// to the root cell's (so −1 under the trunk): roots only run where the ground is level.
    /// </summary>
    public static TreeCell[] Grow(GameContent content, TreeSpecies species, ulong seed, Func<int, int, int> groundAt)
    {
        var tree = _pooled ??= new TreeGrowth();
        tree.Reset(seed);
        if (species == TreeSpecies.Oak)
            tree.GrowOak(groundAt);
        else
            tree.GrowPine();
        var (log, leaves) = species == TreeSpecies.Oak
            ? (content.BlockId(BaseBlocks.OakLogId), content.BlockId(BaseBlocks.OakLeavesId))
            : (content.BlockId(BaseBlocks.PineLogId), content.BlockId(BaseBlocks.PineLeavesId));
        return tree.Cells(log, leaves, species);
    }

    // ---- Oak ----

    private void GrowOak(Func<int, int, int> groundAt)
    {
        var trunkHeight = 3 + Int(3);              // 3–5 m to where the limbs leave
        var trunk = Path((0, 0, 0), new Vector3(Signed() * 0.15f, 1, Signed() * 0.15f), trunkHeight, wander: 0.12f, rise: 0, first: true);
        var top = trunk[^1];

        // The main limbs: spread round the trunk, climbing at a slant, crooked.
        var limbs = 3 + Int(3);                    // 3–5
        var turn = Unit() * MathF.Tau;
        for (var i = 0; i < limbs; i++)
        {
            var angle = turn + i * MathF.Tau / limbs + Signed() * 0.5f;
            var rise = 0.45f + Unit() * 0.5f;      // roughly 25–50°
            var start = trunk[Math.Max(0, trunk.Count - 1 - Int(2))]; // some leave a little lower
            var limb = Path(start, Out(angle, rise), 4 + Int(3), wander: 0.35f, rise: 0.04f);
            // Splitting near the end into smaller branches.
            var forks = 1 + Int(2);
            for (var f = 0; f < forks && limb.Count > 3; f++)
            {
                var from = limb[limb.Count * (5 + Int(3)) / 10];
                var side = (f % 2 == 0 ? 1 : -1) * (0.6f + Unit() * 0.5f);
                Path(from, Out(angle + side, rise + 0.3f), 2 + Int(3), wander: 0.4f, rise: 0.05f);
            }
        }
        // A leader carrying on up the middle of the crown.
        Path(top, new Vector3(Signed() * 0.3f, 1, Signed() * 0.3f), 2 + Int(2), wander: 0.3f, rise: 0);

        // Surface roots where the ground is level beside the trunk.
        var roots = 2 + Int(3);
        var first = Int(4);
        for (var i = 0; i < roots; i++)
        {
            var (dx, dz) = ((first + i) % 4) switch { 0 => (1, 0), 1 => (0, 1), 2 => (-1, 0), _ => (0, -1) };
            var parent = (0, 0, 0);
            var length = 1 + Int(2);
            for (var step = 1; step <= length; step++)
            {
                var cell = (dx * step, 0, dz * step);
                if (groundAt(cell.Item1, cell.Item3) != -1 || _wood.ContainsKey(cell))
                    break;
                AddWood(cell, parent);
                _roots.Add(cell);
                parent = cell;
            }
        }

        // Leaves: a lumpy dome of clumps at the twigs, and smaller ones along the outer branches.
        foreach (var tip in Tips())
            Clump(tip, 2.3f, 1.6f);
        foreach (var cell in _order)
            if (cell.Y >= trunkHeight && !_roots.Contains(cell) && Carried(cell) <= 3)
                Clump(cell, 1.3f, 1.1f);
    }

    // ---- Pine ----

    private void GrowPine()
    {
        var height = 12 + Int(7);                  // 12–18 m
        var trunk = Path((0, 0, 0), new Vector3(Signed() * 0.03f, 1, Signed() * 0.03f), height, wander: 0.02f, rise: 0, first: true);
        var top = trunk.Count - 1;
        var crownStart = 2 + Int(2);               // a short bare foot, then branches all the way up
        var baseReach = 3.5f + Unit() * 1.5f;      // how far the lowest branches reach

        // Whorls of level branches, longest at the bottom, shortening steadily to the tip: a cone.
        for (var y = crownStart; y < top - 1; y += 1 + Int(2))
        {
            var toTop = (top - y) / (float)(top - crownStart);
            var count = 3 + Int(3);
            var turn = Unit() * MathF.Tau;
            for (var i = 0; i < count; i++)
            {
                var angle = turn + i * MathF.Tau / count + Signed() * 0.3f;
                var length = Math.Max(1, (int)MathF.Round(baseReach * toTop + Signed() * 0.5f));
                Path(trunk[y], Out(angle, 0.05f + Unit() * 0.15f), length, wander: 0.15f, rise: -0.04f);
            }
        }

        // Needles all along the branches and round the trunk, trimmed to the cone so it reads clean.
        foreach (var cell in _order)
        {
            if (cell.Y < crownStart)
                continue;
            if (cell.X == 0 && cell.Z == 0)
                Clump(cell, 1.4f, 0.6f, 0.2f);
            else
                Clump(cell, 1.3f, 0.7f, 0.3f);
        }
        Clump(trunk[top], 0.9f, 1.8f, 0.1f);       // the pointed tip
        _leaves.RemoveWhere(c =>
        {
            var toTop = (top + 1 - c.Y) / (float)(top + 1 - crownStart);
            var room = 1.2f + baseReach * toTop;
            return c.Y < crownStart || c.X * c.X + c.Z * c.Z > room * room;
        });
    }

    // ---- Growing ----

    /// <summary>
    /// Grows a branch from <paramref name="from"/>: <paramref name="length"/> metres in a
    /// direction that wanders and bends upward by <paramref name="rise"/> a step, as cells joined
    /// face to face. Returns its cells, <paramref name="from"/> first. Stops where it would leave
    /// the tree's bounds or go below the trunk's foot.
    /// </summary>
    private List<(int X, int Y, int Z)> Path((int X, int Y, int Z) from, Vector3 direction, int length, float wander, float rise, bool first = false)
    {
        var cells = new List<(int X, int Y, int Z)> { from };
        if (first)
            AddWood(from, null);
        var cell = from;
        var at = new Vector3(from.X, from.Y, from.Z) + new Vector3(0.5f);
        direction = Vector3.Normalize(direction);
        var heading = direction;
        for (var step = 0; step < length; step++)
        {
            // Crooked, but always heading on outward (no doubling back into loops).
            direction = Vector3.Normalize(direction + new Vector3(Signed(), Signed() * 0.5f, Signed()) * wander + new Vector3(0, rise, 0));
            direction = Vector3.Normalize(direction * 0.6f + heading * 0.4f);
            heading = Vector3.Normalize(heading + new Vector3(0, rise, 0));
            at += direction;
            var target = ((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y), (int)MathF.Floor(at.Z));
            // Face to face: one axis at a time, the furthest first.
            while (cell != target)
            {
                int dx = target.Item1 - cell.X, dy = target.Item2 - cell.Y, dz = target.Item3 - cell.Z;
                var next = Math.Abs(dy) >= Math.Abs(dx) && Math.Abs(dy) >= Math.Abs(dz) ? (cell.X, cell.Y + Math.Sign(dy), cell.Z)
                    : Math.Abs(dx) >= Math.Abs(dz) ? (cell.X + Math.Sign(dx), cell.Y, cell.Z)
                    : (cell.X, cell.Y, cell.Z + Math.Sign(dz));
                if (!Inside(next) || (next.Item2 < 1 && !first))
                    return cells;
                AddWood(next, cell);
                cell = next;
                cells.Add(cell);
            }
        }
        return cells;
    }

    private static bool Inside((int X, int Y, int Z) cell) =>
        cell.Y >= 0 && cell.Y < MaxHeight - 2 && Math.Abs(cell.X) <= MaxRadius - 3 && Math.Abs(cell.Z) <= MaxRadius - 3;

    private void AddWood((int X, int Y, int Z) cell, (int X, int Y, int Z)? parent)
    {
        if (_wood.ContainsKey(cell))
            return; // joins wood already there
        var side = NoParent;
        if (parent is { } p)
            side = BlockRotations.Direction(p.X - cell.X, p.Y - cell.Y, p.Z - cell.Z);
        _wood[cell] = side;
        _order.Add(cell);
    }

    /// <summary>A direction out from the trunk at a compass angle, climbing by <paramref name="rise"/>.</summary>
    private static Vector3 Out(float angle, float rise) => Vector3.Normalize(new Vector3(MathF.Cos(angle), rise, MathF.Sin(angle)));

    /// <summary>A leaf clump: a rough ellipsoid, ragged at its edge, in the air around a cell.</summary>
    private void Clump((int X, int Y, int Z) center, float across, float up, float ragged = 0.55f)
    {
        var r = (int)MathF.Ceiling(across);
        var ry = (int)MathF.Ceiling(up);
        for (var dy = -ry; dy <= ry; dy++)
        for (var dz = -r; dz <= r; dz++)
        for (var dx = -r; dx <= r; dx++)
        {
            var cell = (center.X + dx, center.Y + dy, center.Z + dz);
            if (cell.Item2 < 1 || Math.Abs(cell.Item1) > MaxRadius || Math.Abs(cell.Item3) > MaxRadius || cell.Item2 >= MaxHeight)
                continue;
            var d = (dx * dx + dz * dz) / (across * across) + dy * dy / (up * up);
            if (d <= 1 - ragged * Noise(cell))
                _leaves.Add(cell);
        }
    }

    /// <summary>A fixed 0–1 value per cell, so clumps are ragged the same way every time.</summary>
    private ulong _noiseSeed;

    private float Noise((int X, int Y, int Z) cell)
    {
        if (_noiseSeed == 0)
            _noiseSeed = Hashing.SplitMix64(ref _random) | 1;
        var state = _noiseSeed ^ (ulong)(uint)cell.X * 0x9E3779B97F4A7C15UL ^ (ulong)(uint)cell.Y * 0xC2B2AE3D27D4EB4FUL ^ (ulong)(uint)cell.Z * 0x165667B19E3779F9UL;
        return (Hashing.SplitMix64(ref state) & 0xFFFF) / 65536f;
    }

    // ---- Thickness ----

    private readonly Dictionary<(int X, int Y, int Z), int> _carriedMap = [];
    private bool _carriedDone;
    private readonly HashSet<(int X, int Y, int Z)> _tips = [];
    private readonly HashSet<(int, int, int)> _parents = [];

    /// <summary>How many twigs a cell carries (itself, if it is one, and all beyond it).</summary>
    private int Carried((int X, int Y, int Z) cell)
    {
        if (!_carriedDone)
        {
            CountCarried();
            _carriedDone = true;
        }
        return _carriedMap[cell];
    }

    private void CountCarried()
    {
        var carried = _carriedMap;
        var tips = _tips;
        tips.Clear();
        foreach (var tip in Tips())
            tips.Add(tip);
        // Children always grew after their parent, so going backwards adds each cell into its parent once it's complete.
        for (var i = _order.Count - 1; i >= 0; i--)
        {
            var cell = _order[i];
            var load = carried.GetValueOrDefault(cell) + (tips.Contains(cell) ? 1 : 0);
            carried[cell] = load;
            var side = _wood[cell];
            if (side == NoParent || _roots.Contains(cell))
                continue;
            var (dx, dy, dz) = BlockRotations.Vector(side);
            var parent = (cell.X + dx, cell.Y + dy, cell.Z + dz);
            carried[parent] = carried.GetValueOrDefault(parent) + load;
        }
    }

    /// <summary>Wood that nothing grew out of: the twigs.</summary>
    private IEnumerable<(int X, int Y, int Z)> Tips()
    {
        var parents = _parents;
        parents.Clear();
        foreach (var (cell, side) in _wood)
        {
            if (side == NoParent)
                continue;
            var (dx, dy, dz) = BlockRotations.Vector(side);
            parents.Add((cell.X + dx, cell.Y + dy, cell.Z + dz));
        }
        foreach (var cell in _order)
            if (!parents.Contains(cell) && !_roots.Contains(cell))
                yield return cell;
    }

    private readonly List<TreeCell> _cells = [];

    private TreeCell[] Cells(ushort log, ushort leaves, TreeSpecies species)
    {
        var cells = _cells;
        cells.Clear();
        // Twigs 2/8 m thick, thickening with √ of what they carry; trunks reach a whole block.
        var (twig, gain) = species == TreeSpecies.Oak ? (2f, 2.2f) : (1.5f, 1.9f);
        foreach (var cell in _order)
        {
            int width;
            if (_roots.Contains(cell))
                width = cell.X * cell.X + cell.Z * cell.Z <= 1 ? 5 : 3;
            else
                width = (int)MathF.Round(twig + gain * (MathF.Sqrt(Carried(cell)) - 1));
            if (cell == (0, 0, 0))
                width = Branches.FullWidth; // the trunk's foot is always a whole block
            width = Math.Clamp(width, 1, Branches.FullWidth);
            // Bark all round: growing wood has no cut ends (the arms still run their bark along themselves).
            cells.Add(new TreeCell(cell.X, cell.Y, cell.Z, log, BlockRotations.Branch, width >= Branches.FullWidth ? (byte)0 : (byte)width));
        }
        foreach (var cell in _leaves)
            if (!_wood.ContainsKey(cell))
                cells.Add(new TreeCell(cell.X, cell.Y, cell.Z, leaves, 0, 0));
        return cells.ToArray();
    }

    // ---- Randomness ----

    private float Unit() => (Hashing.SplitMix64(ref _random) & 0xFFFFFF) / (float)0x1000000;
    private float Signed() => Unit() * 2 - 1;
    private int Int(int below) => (int)(Hashing.SplitMix64(ref _random) % (ulong)below);
}
