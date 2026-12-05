using System.Numerics;

namespace Automs.Core.Content;

/// <summary>How a block can be turned when placed. Each placed block stores a small rotation number (0 = as drawn by default).</summary>
public enum BlockRotation
{
    /// <summary>Doesn't turn (dirt, stone, planks, leaves).</summary>
    None,

    /// <summary>
    /// Lies along one axis, chosen by the face you place it against (logs): on the ground it
    /// stands up, on a wall it sticks out of the wall. Rotations: 0 up and down, 1 east–west, 2 north–south,
    /// and <see cref="BlockRotations.Branch"/> (3) for a tree's branches: bark on every face.
    /// </summary>
    Axis,

    /// <summary>
    /// Stands upright with its front (<see cref="BlockTextures.Front"/>) toward the player who
    /// placed it (a furnace, a chest). Rotations: front toward 0 +Z, 1 +X, 2 −Z, 3 −X.
    /// </summary>
    Horizontal,

    /// <summary>
    /// Points its top toward the player who placed it, in any of six directions (machines).
    /// Rotations: top toward 0 +Y, 1 −Y, 2 +X, 3 −X, 4 +Z, 5 −Z.
    /// </summary>
    Facing,
}

/// <summary>
/// The rules for block rotations: which rotation a placement gives, how designs turn them, and
/// which texture (and how turned) each face of a rotated block shows.
/// </summary>
/// <remarks>
/// Directions are numbered like face facings everywhere else: 0 +X, 1 −X, 2 +Y, 3 −Y, 4 +Z, 5 −Z.
/// Texture slots: 0 top, 1 side, 2 bottom, 3 front.
/// </remarks>
public static class BlockRotations
{
    public const int Top = 0, Side = 1, Bottom = 2, Front = 3;

    /// <summary>
    /// The <see cref="BlockRotation.Axis"/> rotation of a branch grown in a tree: bark on every
    /// face, because a branch running diagonally as a staircase of cells would otherwise show
    /// end grain on every step. Never given by placing; turning leaves it as it is.
    /// </summary>
    public const byte Branch = 3;

    private static readonly (int X, int Y, int Z)[] Vectors = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];
    private static readonly int[] AxisPointing = [2, 0, 4];
    private static readonly int[] HorizontalPointing = [4, 0, 5, 1];
    private static readonly int[] FacingPointing = [2, 3, 0, 1, 4, 5];

    /// <summary>How many rotations a kind has.</summary>
    public static int Count(BlockRotation kind) => kind switch
    {
        BlockRotation.Axis => 4, // the three axes, and Branch
        BlockRotation.Horizontal => 4,
        BlockRotation.Facing => 6,
        _ => 1,
    };

    /// <summary>A direction's vector.</summary>
    public static (int X, int Y, int Z) Vector(int direction) => Vectors[direction];

    /// <summary>The direction of a unit axis vector, or −1.</summary>
    public static int Direction(int x, int y, int z) => Array.IndexOf(Vectors, (x, y, z));

    public static int Opposite(int direction) => direction ^ 1;

    /// <summary>Where a rotated block points: its top for axis and facing blocks (+ end for axes), its front for horizontal ones.</summary>
    public static int Pointing(BlockRotation kind, byte rotation) => kind switch
    {
        BlockRotation.Axis => AxisPointing[rotation % 3],
        BlockRotation.Horizontal => HorizontalPointing[rotation % 4],
        BlockRotation.Facing => FacingPointing[rotation % 6],
        _ => 2,
    };

    /// <summary>The rotation that points a block in <paramref name="direction"/> (an axis kind takes the direction's axis; a horizontal kind ignores up and down).</summary>
    public static byte Pointing(BlockRotation kind, int direction) => kind switch
    {
        BlockRotation.Axis => (byte)((direction / 2) switch { 0 => 1, 1 => 0, _ => 2 }),
        BlockRotation.Horizontal => direction is 2 or 3 ? (byte)0 : (byte)Array.IndexOf(HorizontalPointing, direction),
        BlockRotation.Facing => (byte)Array.IndexOf(FacingPointing, direction),
        _ => 0,
    };

    /// <summary>
    /// The rotation a block gets when placed against the face <paramref name="clickedFace"/>
    /// (the direction from the block you aimed at to the new block) by a player looking along <paramref name="look"/>.
    /// </summary>
    public static byte ForPlacement(BlockRotation kind, int clickedFace, Vector3 look) => kind switch
    {
        BlockRotation.Axis => Pointing(kind, clickedFace),
        BlockRotation.Horizontal => Pointing(kind, Nearest(new Vector3(-look.X, 0, -look.Z), clickedFace)),
        BlockRotation.Facing => Pointing(kind, Nearest(-look, clickedFace)),
        _ => 0,
    };

    /// <summary>
    /// A rotation after the block's design is mirrored (x → −x, first) and then turned a quarter
    /// turn <paramref name="turns"/> times ((x, z) → (−z, x) each), as tree designs are.
    /// </summary>
    public static byte Turned(BlockRotation kind, byte rotation, int turns, bool mirror)
    {
        if (kind == BlockRotation.None)
            return 0;
        if (kind == BlockRotation.Axis && rotation == Branch)
            return Branch;
        var (x, y, z) = Vector(Pointing(kind, rotation));
        if (mirror)
            x = -x;
        for (var t = 0; t < (turns % 4 + 4) % 4; t++)
            (x, z) = (-z, x);
        return Pointing(kind, Direction(x, y, z));
    }

    /// <summary>
    /// Which texture a face of a rotated block shows (<see cref="Top"/>, <see cref="Side"/>,
    /// <see cref="Bottom"/> or <see cref="Front"/>), and how many quarter turns it's turned,
    /// so bark runs along a lying log and a machine's sides point at its top.
    /// </summary>
    /// <param name="face">The direction the face looks out of the block.</param>
    public static (int Slot, int Turns) FaceTexture(BlockRotation kind, byte rotation, int face)
    {
        switch (kind)
        {
            case BlockRotation.Axis when rotation == Branch:
                return (Side, 0);
            case BlockRotation.Axis or BlockRotation.Facing:
            {
                var up = Pointing(kind, rotation);
                if (face == up)
                    return (Top, 0);
                if (face == Opposite(up))
                    return (Bottom, 0);
                return (Side, TurnsToward(face, up));
            }
            case BlockRotation.Horizontal:
            {
                var front = Pointing(kind, rotation);
                if (face == front)
                    return (Front, 0);
                if (face is 2 or 3)
                    return (face == 2 ? Top : Bottom, TurnsToward(face, front));
                return (Side, 0);
            }
            default:
                return (face == 2 ? Top : face == 3 ? Bottom : Side, 0);
        }
    }

    /// <summary>
    /// Quarter turns that make a texture's top edge point toward <paramref name="direction"/> on
    /// a face. Matches the terrain shader: it projects a face looking along ±Y with
    /// u = +X, v = +Z; ±X with u = ∓Z, v = −Y; ±Z with u = ±X, v = −Y. A texture's top is −v
    /// unturned, then −u, +v and +u after one, two and three turns.
    /// </summary>
    public static int TurnsToward(int face, int direction)
    {
        var (u, v) = face switch
        {
            0 => (5, 3), // +X: u = −Z, v = −Y
            1 => (4, 3), // −X: u = +Z
            4 => (0, 3), // +Z: u = +X
            5 => (1, 3), // −Z: u = −X
            _ => (0, 4), // ±Y: u = +X, v = +Z
        };
        if (direction == Opposite(v)) return 0;
        if (direction == Opposite(u)) return 1;
        if (direction == v) return 2;
        if (direction == u) return 3;
        return 0;
    }

    /// <summary>The direction nearest a vector; <paramref name="fallback"/> if it's zero.</summary>
    private static int Nearest(Vector3 v, int fallback)
    {
        var a = Vector3.Abs(v);
        if (a.X < 1e-6f && a.Y < 1e-6f && a.Z < 1e-6f)
            return fallback;
        if (a.X >= a.Y && a.X >= a.Z)
            return v.X > 0 ? 0 : 1;
        if (a.Y >= a.Z)
            return v.Y > 0 ? 2 : 3;
        return v.Z > 0 ? 4 : 5;
    }
}
