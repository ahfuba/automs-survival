using System.Numerics;
using Automs.Core.World;

namespace Automs.Core.Physics;

/// <summary>An axis-aligned box in metres.</summary>
public readonly record struct Box(Vector3 Min, Vector3 Max)
{
    public Vector3 Size => Max - Min;
    public Box Offset(Vector3 by) => new(Min + by, Max + by);

    /// <summary>A box standing on <paramref name="feet"/> (the middle of its bottom face).</summary>
    public static Box Standing(Vector3 feet, float halfWidth, float height) =>
        new(feet - new Vector3(halfWidth, 0, halfWidth), feet + new Vector3(halfWidth, height, halfWidth));

    /// <summary>A box around <paramref name="center"/>.</summary>
    public static Box Around(Vector3 center, Vector3 halfSize) => new(center - halfSize, center + halfSize);
}

/// <summary>What <see cref="GridCollision.Move"/> did.</summary>
public readonly record struct GridMove(Vector3 Moved, bool HitX, bool HitY, bool HitZ, bool Landed, float Stepped)
{
    /// <summary>Whether it was stopped going sideways.</summary>
    public bool HitWall => HitX || HitZ;
}

/// <summary>
/// Collision of boxes (players, items) with the terrain grid, without a physics engine: a move is
/// clipped one axis at a time against the solid cells in its way, the way Minecraft does it.
/// Branches collide as their beams (<see cref="Branches"/>), so you can walk along a thick limb
/// and slip past twigs.
/// Nothing is built or kept, so it costs microseconds and edits are free.
/// </summary>
/// <remarks>
/// Every solid block collides, leaves included. Cells of chunks not in memory count as solid, so
/// nothing falls through ground that hasn't loaded. Make one per tick (or after chunks change):
/// it reads through a <see cref="CellReader"/>.
/// </remarks>
public sealed class GridCollision
{
    /// <summary>How close (in metres) counts as touching: keeps float error from sinking boxes into cells.</summary>
    private const float Eps = 1e-3f;

    private readonly CellReader _reader;
    private readonly Content.GameContent _content;
    private readonly Box[] _parts = new Box[Branches.MaxBoxes];

    public GridCollision(CellReader reader)
    {
        _reader = reader;
        _content = reader.World.Content;
    }

    public GridCollision(VoxelWorld world) : this(new CellReader(world, generate: false)) { }

    /// <summary>
    /// The boxes a cell blocks movement with, in metres, into <see cref="_parts"/>: the whole cell
    /// for a solid block, a branch's beams (<see cref="Branches"/>), or none.
    /// </summary>
    private int Parts(int x, int y, int z)
    {
        var id = _reader.Get(x, y, z);
        if (id != CellReader.Missing && !_content.IsSolid(id))
            return 0;
        var pos = new BlockPos(x, y, z);
        if (id != CellReader.Missing && _content.BranchTable[id])
        {
            var count = Branches.BoxesAt(_reader, pos, _parts);
            if (count > 0)
                return count;
        }
        var corner = new Vector3(x, y, z) * Grid.CellSize;
        _parts[0] = new Box(corner, corner + new Vector3(Grid.CellSize));
        return 1;
    }

    /// <summary>Whether the box overlaps anything solid (touching doesn't count).</summary>
    public bool Overlaps(Box box)
    {
        var (lo, hi) = Cells(box);
        for (var y = lo.Y; y <= hi.Y; y++)
        for (var z = lo.Z; z <= hi.Z; z++)
        for (var x = lo.X; x <= hi.X; x++)
        {
            var count = Parts(x, y, z);
            for (var i = 0; i < count; i++)
                if (Across(box, _parts[i], 0) && Across(box, _parts[i], 1) && Across(box, _parts[i], 2))
                    return true;
        }
        return false;
    }

    /// <summary>Whether two boxes overlap along one axis by more than touching.</summary>
    private static bool Across(Box a, Box b, int axis) =>
        Get(b.Max, axis) > Get(a.Min, axis) + Eps && Get(b.Min, axis) < Get(a.Max, axis) - Eps;

    /// <summary>The cells a box overlaps, corners inclusive (touching doesn't count).</summary>
    private static (BlockPos Lo, BlockPos Hi) Cells(Box box)
    {
        var lo = box.Min * Grid.CellsPerMeter;
        var hi = box.Max * Grid.CellsPerMeter;
        return (new BlockPos(Floor(lo.X + Eps), Floor(lo.Y + Eps), Floor(lo.Z + Eps)),
            new BlockPos(Ceil(hi.X - Eps) - 1, Ceil(hi.Y - Eps) - 1, Ceil(hi.Z - Eps) - 1));
    }

    private static int Floor(float v) => (int)MathF.Floor(v);
    private static int Ceil(float v) => (int)MathF.Ceiling(v);

    /// <summary>
    /// How far the box can move along one axis (0 = x, 1 = y, 2 = z) towards <paramref name="distance"/>
    /// (metres, either sign) before touching something solid. What it already overlaps is ignored,
    /// so a box stuck inside the ground can still get out.
    /// </summary>
    public float Clip(Box box, int axis, float distance)
    {
        if (distance == 0)
            return 0;
        // Every cell the box sweeps through.
        var swept = distance > 0
            ? new Box(box.Min, box.Max + Along(axis, distance))
            : new Box(box.Min + Along(axis, distance), box.Max);
        var (lo, hi) = Cells(swept);
        int a1 = (axis + 1) % 3, a2 = (axis + 2) % 3;
        var limit = distance;
        for (var y = lo.Y; y <= hi.Y; y++)
        for (var z = lo.Z; z <= hi.Z; z++)
        for (var x = lo.X; x <= hi.X; x++)
        {
            var count = Parts(x, y, z);
            for (var i = 0; i < count; i++)
            {
                var part = _parts[i];
                if (!Across(box, part, a1) || !Across(box, part, a2))
                    continue;
                if (distance > 0)
                {
                    var gap = Get(part.Min, axis) - Get(box.Max, axis);
                    if (gap >= -Eps && gap < limit)
                        limit = Math.Max(0, gap);
                }
                else
                {
                    var gap = Get(part.Max, axis) - Get(box.Min, axis);
                    if (gap <= Eps && gap > limit)
                        limit = Math.Min(0, gap);
                }
            }
        }
        return limit;
    }

    private static float Get(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private static Vector3 Along(int axis, float d) => axis == 0 ? new Vector3(d, 0, 0) : axis == 1 ? new Vector3(0, d, 0) : new Vector3(0, 0, d);

    /// <summary>
    /// Moves a box as far as it can along <paramref name="motion"/>: up or down first, then
    /// sideways (the larger axis first), sliding along what it hits. With <paramref name="stepUp"/>
    /// above 0 and the box <paramref name="grounded"/>, a ledge up to that high is stepped onto
    /// instead of stopping the box (<see cref="GridMove.Stepped"/> says how far it rose).
    /// </summary>
    public GridMove Move(Box box, Vector3 motion, float stepUp = 0, bool grounded = false)
    {
        var plain = Slide(box, motion);
        if (stepUp <= 0 || !grounded || !plain.HitWall)
            return plain;

        // Try again from a step higher: up, across, and back down onto whatever is there.
        var up = Clip(box, 1, stepUp);
        if (up < 0.05f)
            return plain;
        var raised = box.Offset(new Vector3(0, up, 0));
        var across = Slide(raised, motion with { Y = 0 });
        var over = raised.Offset(across.Moved);
        var down = Clip(over, 1, -up + Math.Min(motion.Y, 0));
        var stepped = across.Moved + new Vector3(0, up + down, 0);
        var plainFar = plain.Moved.X * plain.Moved.X + plain.Moved.Z * plain.Moved.Z;
        var steppedFar = stepped.X * stepped.X + stepped.Z * stepped.Z;
        var landed = down > -up + Math.Min(motion.Y, 0);
        if (steppedFar <= plainFar + 1e-6f || !landed)
            return plain;
        return new GridMove(stepped, across.HitX, true, across.HitZ, true, stepped.Y - plain.Moved.Y);
    }

    private GridMove Slide(Box box, Vector3 motion)
    {
        var moved = Vector3.Zero;
        var dy = Clip(box, 1, motion.Y);
        box = box.Offset(new Vector3(0, dy, 0));
        moved.Y = dy;
        bool hitX = false, hitZ = false;
        Span<int> order = MathF.Abs(motion.X) >= MathF.Abs(motion.Z) ? [0, 2] : [2, 0];
        foreach (var axis in order)
        {
            var want = Get(motion, axis);
            var got = Clip(box, axis, want);
            box = box.Offset(Along(axis, got));
            moved += Along(axis, got);
            if (got != want)
            {
                if (axis == 0)
                    hitX = true;
                else
                    hitZ = true;
            }
        }
        var hitY = dy != motion.Y;
        return new GridMove(moved, hitX, hitY, hitZ, hitY && motion.Y < 0, 0);
    }

    /// <summary>Whether there is solid ground within <paramref name="depth"/> metres under the box.</summary>
    public bool Supported(Box box, float depth) => Clip(box, 1, -depth) > -depth;
}
