using Automs.Core.Content;
using Automs.Core.Physics;

namespace Automs.Core.World;

/// <summary>
/// The second rule for builds, after the ground rule (<see cref="GroundSupport"/>): every joint
/// between placed blocks holds only so much. A beam reaching out sideways bends at its root under
/// its own weight and whatever sits on it; a block hanging under another pulls on it. Past what
/// the weaker of the two materials takes, the joint gives way and everything beyond it falls as
/// one piece.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Only placed (worked) blocks count as build. Natural ground, rock and trees are anchors:
/// they hold whatever is joined to them.</item>
/// <item>Each build is a tree of joints grown out from its anchors, standing on what's below
/// first (free: a post carries straight down), then sideways or hanging (each a step). So weight
/// goes down posts where it can, and a bridge built from both banks is two short reaches, not
/// one long one.</item>
/// <item>A sideways joint takes a bending load: the weight beyond it times how far out its centre
/// is, in kilogram-metres, against <see cref="PhysicsMaterial.Bending"/>. A joint under something
/// takes a pull: the weight hanging from it, against <see cref="PhysicsMaterial.Tension"/>.
/// Standing on something is never too much.</item>
/// <item>That one rule gives both limits: how far a material reaches out bare (a plank beam about
/// seven, stone about four, dirt two) and how much the end of one carries.</item>
/// <item>Bounded like the ground rule: a build of more than <see cref="MaxCells"/> blocks isn't checked.</item>
/// </list>
/// </remarks>
public sealed class StructureLimits
{
    /// <summary>Builds bigger than this many blocks aren't checked (it would cost too much); they stand.</summary>
    public const int MaxCells = 4096;

    private readonly GameContent _content;

    public StructureLimits(GameContent content) => _content = content;

    /// <summary>How a block is held: by the one it stands on, one beside it, or one above it.</summary>
    public enum Joint : byte { Standing, Side, Hanging }

    /// <summary>
    /// After <paramref name="changed"/> cells changed (placed or removed): the parts of builds
    /// next to them whose joints can't hold them, each to fall as one piece. Empty when all hold.
    /// </summary>
    public List<List<(BlockPos Pos, ushort Id)>> Overloaded(VoxelWorld world, IEnumerable<BlockPos> changed)
    {
        var reader = new CellReader(world);
        var seen = new HashSet<BlockPos>();
        var pieces = new List<List<(BlockPos, ushort)>>();
        foreach (var at in changed)
        {
            foreach (var start in AndNeighbors(at))
            {
                if (seen.Contains(start) || !IsBuild(reader, start))
                    continue;
                var build = Flood(reader, start, seen);
                if (build is not null)
                    pieces.AddRange(Check(reader, build));
            }
        }
        return pieces;
    }

    private bool IsBuild(CellReader reader, BlockPos pos)
    {
        var id = reader.Get(pos);
        return id != CellReader.Missing && _content.IsSolid(id) && reader.IsWorked(pos) && _content.Block(id).IsBreakable;
    }

    private bool IsAnchor(CellReader reader, BlockPos pos)
    {
        var id = reader.Get(pos);
        if (id == CellReader.Missing)
            return true; // not loaded: assume it holds
        // Natural ground holds, but not loose stuff like sand that has only come to rest on a build.
        var block = _content.Block(id);
        return _content.IsSolid(id) && !block.Falls && (!reader.IsWorked(pos) || !block.IsBreakable);
    }

    /// <summary>The placed blocks joined to <paramref name="start"/>, or null if there are too many to check.</summary>
    private List<BlockPos>? Flood(CellReader reader, BlockPos start, HashSet<BlockPos> seen)
    {
        var build = new List<BlockPos>();
        var queue = new Queue<BlockPos>();
        queue.Enqueue(start);
        seen.Add(start);
        while (queue.Count > 0)
        {
            var pos = queue.Dequeue();
            build.Add(pos);
            if (build.Count > MaxCells)
            {
                // Too big to check: count all of it as seen, so it isn't started on again.
                while (queue.Count > 0)
                    seen.Add(queue.Dequeue());
                return null;
            }
            foreach (var next in Neighbors(pos))
                if (!seen.Contains(next) && IsBuild(reader, next))
                {
                    seen.Add(next);
                    queue.Enqueue(next);
                }
        }
        return build;
    }

    /// <summary>One build's joints, grown from its anchors; the pieces whose joint gives way.</summary>
    private List<List<(BlockPos, ushort)>> Check(CellReader reader, List<BlockPos> build)
    {
        var inBuild = new HashSet<BlockPos>(build);
        // 0–1 search out from the anchors: standing costs nothing, sideways or hanging one step.
        var cost = new Dictionary<BlockPos, int>();
        var parent = new Dictionary<BlockPos, (BlockPos From, Joint Joint)>();
        var deque = new LinkedList<BlockPos>();
        void Offer(BlockPos cell, BlockPos from, Joint joint, int c)
        {
            if (cost.TryGetValue(cell, out var old) && old <= c)
                return;
            cost[cell] = c;
            parent[cell] = (from, joint);
            if (joint == Joint.Standing)
                deque.AddFirst(cell);
            else
                deque.AddLast(cell);
        }
        foreach (var cell in build)
            foreach (var (next, joint) in Joined(cell))
                if (!inBuild.Contains(next) && IsAnchor(reader, next))
                    Offer(cell, next, joint, joint == Joint.Standing ? 0 : 1);
        while (deque.Count > 0)
        {
            var cell = deque.First!.Value;
            deque.RemoveFirst();
            var here = cost[cell];
            foreach (var (next, jointFromNext) in Joined(cell))
            {
                if (!inBuild.Contains(next))
                    continue;
                // How next is held by cell: the opposite of how cell would be held by next.
                var joint = Flip(jointFromNext);
                Offer(next, cell, joint, here + (joint == Joint.Standing ? 0 : 1));
            }
        }
        if (parent.Count == 0)
            return []; // floating: the ground rule's to drop

        // Depth in the tree, so weight can be summed from the tips in.
        var depth = new Dictionary<BlockPos, int>(parent.Count);
        int DepthOf(BlockPos cell)
        {
            if (depth.TryGetValue(cell, out var d))
                return d;
            var chain = new List<BlockPos>();
            var at = cell;
            while (parent.TryGetValue(at, out var p) && !depth.ContainsKey(at) && chain.Count <= parent.Count)
            {
                chain.Add(at);
                at = p.From;
            }
            var baseDepth = depth.TryGetValue(at, out var known) ? known : 0;
            for (var i = chain.Count - 1; i >= 0; i--)
                depth[chain[i]] = ++baseDepth;
            return depth[cell];
        }
        foreach (var cell in parent.Keys)
            DepthOf(cell);

        // Weight beyond each joint, and where its middle is (horizontally), summed from the tips in.
        var order = parent.Keys.OrderByDescending(c => depth[c]).ToList();
        var mass = new Dictionary<BlockPos, double>(order.Count);
        var momentX = new Dictionary<BlockPos, double>(order.Count);
        var momentZ = new Dictionary<BlockPos, double>(order.Count);
        foreach (var cell in order)
        {
            var id = reader.Get(cell);
            var m = (double)_content.Block(id).Material.Density / Grid.CellsPerBlock * Brush.Share(_content, id, reader.GetShape(cell));
            mass[cell] = mass.GetValueOrDefault(cell) + m;
            momentX[cell] = momentX.GetValueOrDefault(cell) + m * (cell.X + 0.5);
            momentZ[cell] = momentZ.GetValueOrDefault(cell) + m * (cell.Z + 0.5);
            var up = parent[cell].From;
            if (inBuild.Contains(up))
            {
                mass[up] = mass.GetValueOrDefault(up) + mass[cell];
                momentX[up] = momentX.GetValueOrDefault(up) + momentX[cell];
                momentZ[up] = momentZ.GetValueOrDefault(up) + momentZ[cell];
            }
        }

        // The joints that give way; of those, the ones nearest the anchors drop everything beyond.
        var failing = new List<BlockPos>();
        foreach (var cell in order)
            if (Strain(reader, cell, parent[cell], mass[cell], momentX[cell], momentZ[cell]) > 1)
                failing.Add(cell);
        if (failing.Count == 0)
            return [];
        var children = new Dictionary<BlockPos, List<BlockPos>>();
        foreach (var (cell, (from, _)) in parent)
            if (inBuild.Contains(from))
                (children.TryGetValue(from, out var list) ? list : children[from] = []).Add(cell);
        var taken = new HashSet<BlockPos>();
        var pieces = new List<List<(BlockPos, ushort)>>();
        foreach (var root in failing.OrderBy(c => depth[c]))
        {
            if (taken.Contains(root))
                continue;
            var piece = new List<(BlockPos, ushort)>();
            var stack = new Stack<BlockPos>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cell = stack.Pop();
                if (!taken.Add(cell))
                    continue;
                piece.Add((cell, reader.Get(cell)));
                foreach (var child in children.GetValueOrDefault(cell) ?? [])
                    stack.Push(child);
            }
            pieces.Add(piece);
        }
        return pieces;
    }

    /// <summary>
    /// How hard a joint is worked, as a share of what it takes (over 1 gives way): bending for a
    /// sideways joint, pull for a hanging one, nothing for standing on something.
    /// </summary>
    private float Strain(CellReader reader, BlockPos cell, (BlockPos From, Joint Joint) held, double mass, double momentX, double momentZ)
    {
        if (held.Joint == Joint.Standing)
            return 0;
        var own = _content.Block(reader.Get(cell)).Material;
        var other = _content.Block(reader.Get(held.From)).Material;
        if (held.Joint == Joint.Hanging)
            return (float)(mass / Math.Min(own.Tension, other.Tension));
        // Bending: the weight beyond, times how far its middle is out past the joint's face.
        double dx = cell.X - held.From.X, dz = cell.Z - held.From.Z;
        var faceX = held.From.X + 0.5 + dx * 0.5;
        var faceZ = held.From.Z + 0.5 + dz * 0.5;
        var lever = Math.Max(0, (momentX / mass - faceX) * dx + (momentZ / mass - faceZ) * dz) * Grid.CellSize;
        return (float)(mass * lever / Math.Min(own.Bending, other.Bending));
    }

    private static Joint Flip(Joint joint) => joint switch
    {
        Joint.Standing => Joint.Hanging, // if A stands on B, B hangs from A
        Joint.Hanging => Joint.Standing,
        _ => Joint.Side,
    };

    /// <summary>A cell's neighbours, each with how the cell would be held by it.</summary>
    private static IEnumerable<(BlockPos Next, Joint Joint)> Joined(BlockPos p)
    {
        yield return (p with { Y = p.Y - 1 }, Joint.Standing);
        yield return (p with { Y = p.Y + 1 }, Joint.Hanging);
        yield return (p with { X = p.X + 1 }, Joint.Side);
        yield return (p with { X = p.X - 1 }, Joint.Side);
        yield return (p with { Z = p.Z + 1 }, Joint.Side);
        yield return (p with { Z = p.Z - 1 }, Joint.Side);
    }

    private static IEnumerable<BlockPos> Neighbors(BlockPos p)
    {
        foreach (var (next, _) in Joined(p))
            yield return next;
    }

    private static IEnumerable<BlockPos> AndNeighbors(BlockPos p)
    {
        yield return p;
        foreach (var next in Neighbors(p))
            yield return next;
    }
}
