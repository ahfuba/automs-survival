using System.Numerics;
using Automs.Core.Content;
using Automs.Core.Physics;

namespace Automs.Core.World;

/// <summary>
/// Tree branches: a log cell with a <see cref="Chunk.GetShape">shape</see> of 1–7 is not a whole
/// block but a beam that many eighths of a metre thick, joined to its neighbours. A trunk tapers
/// into limbs and twigs on the 1 m grid without looking like a stack of cubes.
/// </summary>
/// <remarks>
/// <para>A branch cell is a cube of its own width in the middle of the cell, plus an arm out to
/// each face where it joins something: another log (as thick as the thinner of the two, so a twig
/// meets a limb at the twig's width) or, straight down, solid ground (its roots). Leaves never get
/// arms: twigs end inside them.</para>
/// <para>Shape 0 (and 8) is a whole block, so player-placed logs stay plain cubes. Only blocks
/// with <see cref="BlockType.Branches"/> take shapes. Drawing, collision, aiming and falling
/// trees all use these same boxes.</para>
/// </remarks>
public static class Branches
{
    /// <summary>Widths are in eighths of a metre; a whole block is this wide.</summary>
    public const int FullWidth = 8;

    /// <summary>The most boxes a branch cell has: its middle and six arms.</summary>
    public const int MaxBoxes = 7;

    /// <summary>A shape's width in eighths of a metre (a whole block for 0).</summary>
    public static int Width(byte shape) => shape is 0 or >= FullWidth ? FullWidth : shape;

    /// <summary>Whether a cell is a branch (drawn and collided as beams), not a whole block.</summary>
    public static bool IsBranch(ReadOnlySpan<bool> branches, ushort id, byte shape) => shape is > 0 and < FullWidth && branches[id];

    /// <summary>
    /// How thick the arm out of a branch cell toward one side is (eighths of a metre), or 0 for none.
    /// </summary>
    /// <param name="side">The side: 0 +X, 1 −X, 2 +Y, 3 −Y, 4 +Z, 5 −Z.</param>
    /// <param name="width">The branch cell's own width.</param>
    /// <param name="neighbor">The block on that side, and its shape.</param>
    public static int Arm(GameContent content, int side, int width, ushort neighbor, byte neighborShape)
    {
        if (neighbor == CellReader.Missing)
            return 0;
        if (content.BranchTable[neighbor])
            return Math.Min(width, Width(neighborShape));
        // Roots: straight down into solid ground (not leaves).
        return side == 3 && content.IsSolid(neighbor) && !content.CutoutTable[neighbor] ? width : 0;
    }

    /// <summary>
    /// The boxes a branch cell is made of, in metres from the cell's low corner (0 to 1), into
    /// <paramref name="into"/> (at least <see cref="MaxBoxes"/> long). Returns how many.
    /// </summary>
    /// <param name="arms">Each side's arm width (see <see cref="Arm"/>), 0 for none.</param>
    public static int Boxes(int width, ReadOnlySpan<int> arms, Span<Box> into)
    {
        var half = width / 16f;
        var count = 0;
        into[count++] = new Box(new Vector3(0.5f - half), new Vector3(0.5f + half));
        for (var side = 0; side < 6; side++)
        {
            if (arms[side] <= 0)
                continue;
            var arm = arms[side] / 16f;
            var axis = side / 2;
            var min = new Vector3(0.5f - arm);
            var max = new Vector3(0.5f + arm);
            if (side % 2 == 0)
            {
                Set(ref min, axis, 0.5f + half);
                Set(ref max, axis, 1f);
            }
            else
            {
                Set(ref min, axis, 0f);
                Set(ref max, axis, 0.5f - half);
            }
            into[count++] = new Box(min, max);
        }
        return count;
    }

    /// <summary>
    /// The boxes of the branch at <paramref name="pos"/>, in metres in the world, read through
    /// <paramref name="reader"/>. Returns how many (0 if the cell is not a branch).
    /// </summary>
    public static int BoxesAt(CellReader reader, BlockPos pos, Span<Box> into)
    {
        var content = reader.World.Content;
        var id = reader.Get(pos);
        if (id == CellReader.Missing)
            return 0;
        var shape = reader.GetShape(pos);
        if (!IsBranch(content.BranchTable, id, shape))
            return 0;
        var width = Width(shape);
        Span<int> arms = stackalloc int[6];
        for (var side = 0; side < 6; side++)
        {
            var (dx, dy, dz) = BlockRotations.Vector(side);
            var next = pos.Offset(dx, dy, dz);
            arms[side] = Arm(content, side, width, reader.Get(next), reader.GetShape(next));
        }
        var count = Boxes(width, arms, into);
        var corner = new Vector3(pos.X, pos.Y, pos.Z) * Grid.CellSize;
        for (var i = 0; i < count; i++)
            into[i] = new Box(into[i].Min * Grid.CellSize + corner, into[i].Max * Grid.CellSize + corner);
        return count;
    }

    /// <summary>
    /// The smallest box around a branch cell's beams, in metres from the cell's low corner (0 to 1):
    /// what the aim outline hugs, instead of the whole cell.
    /// </summary>
    public static Box Bounds(int width, ReadOnlySpan<int> arms)
    {
        Span<Box> boxes = stackalloc Box[MaxBoxes];
        return Union(boxes[..Boxes(width, arms, boxes)]);
    }

    /// <summary>
    /// <see cref="Bounds(int, ReadOnlySpan{int})"/> of the branch at <paramref name="pos"/>, in
    /// metres in the world. Null if the cell is not a branch.
    /// </summary>
    public static Box? BoundsAt(CellReader reader, BlockPos pos)
    {
        Span<Box> boxes = stackalloc Box[MaxBoxes];
        var count = BoxesAt(reader, pos, boxes);
        return count == 0 ? null : Union(boxes[..count]);
    }

    private static Box Union(ReadOnlySpan<Box> boxes)
    {
        var min = boxes[0].Min;
        var max = boxes[0].Max;
        foreach (var box in boxes[1..])
        {
            min = Vector3.Min(min, box.Min);
            max = Vector3.Max(max, box.Max);
        }
        return new Box(min, max);
    }

    private static void Set(ref Vector3 v, int axis, float value)
    {
        if (axis == 0)
            v.X = value;
        else if (axis == 1)
            v.Y = value;
        else
            v.Z = value;
    }

    /// <summary>
    /// Where a ray (in metres) first enters any of the boxes, at or after <paramref name="from"/>:
    /// the distance along it and the side it came in through. Null if it misses them all.
    /// </summary>
    public static (float Distance, int Side)? Raycast(ReadOnlySpan<Box> boxes, Vector3 origin, Vector3 direction, float from, float to)
    {
        (float, int)? best = null;
        foreach (var box in boxes)
        {
            var near = from;
            var far = to;
            var side = -1;
            var miss = false;
            for (var axis = 0; axis < 3 && !miss; axis++)
            {
                var o = Get(origin, axis);
                var d = Get(direction, axis);
                float lo = Get(box.Min, axis), hi = Get(box.Max, axis);
                if (MathF.Abs(d) < 1e-9f)
                {
                    miss = o < lo || o > hi;
                    continue;
                }
                var t0 = (lo - o) / d;
                var t1 = (hi - o) / d;
                var enterSide = axis * 2 + (d > 0 ? 1 : 0); // entering through the low face looks −axis
                if (t0 > t1)
                {
                    (t0, t1) = (t1, t0);
                    enterSide = axis * 2 + (d > 0 ? 1 : 0);
                }
                if (t0 > near)
                {
                    near = t0;
                    side = enterSide;
                }
                far = Math.Min(far, t1);
                miss = near > far;
            }
            if (miss || (best is { } b && b.Item1 <= near))
                continue;
            best = (near, side);
        }
        return best;
    }

    private static float Get(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;
}
