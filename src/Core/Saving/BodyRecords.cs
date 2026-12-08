namespace Automs.Core.Saving;

/// <summary>A block body lying in (or falling through) the world: a felled tree, a fallen piece of a build.</summary>
public sealed record BlockBodyRecord
{
    /// <summary>The world cell its cell coordinates count from, where it came loose (keeps textures in place).</summary>
    public int OriginX { get; init; }
    public int OriginY { get; init; }
    public int OriginZ { get; init; }

    /// <summary>Where that origin is now (in metres), and how the piece is turned.</summary>
    public double X { get; init; }
    public double Y { get; init; }
    public double Z { get; init; }
    public float Qx { get; init; }
    public float Qy { get; init; }
    public float Qz { get; init; }
    public float Qw { get; init; } = 1;

    /// <summary>Frozen in place (by a physgun) rather than left to fall.</summary>
    public bool Pinned { get; init; }

    public List<BodyBlockRecord> Blocks { get; init; } = [];
}

/// <summary>One cell of a body, by block name, relative to the body's origin (in cells).</summary>
public sealed record BodyBlockRecord
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Z { get; init; }
    public required string Block { get; init; }

    /// <summary>Placed or dug by a player, rather than natural.</summary>
    public bool Worked { get; init; }

    /// <summary>How the block is turned (<see cref="Content.BlockRotations"/>); 0 for most.</summary>
    public int Rotation { get; init; }

    /// <summary>Its shape: branch thickness (<see cref="World.Branches"/>); 0 for a whole block.</summary>
    public int Shape { get; init; }

    /// <summary>Impact damage it has taken (see <see cref="Physics.ImpactDamage"/>); 0 for none.</summary>
    public float Damage { get; init; }
}

/// <summary>Impact damage a world cell has taken from bodies landing on it (see <see cref="Physics.ImpactDamage"/>).</summary>
public sealed record GroundDamageRecord
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Z { get; init; }
    public float Damage { get; init; }
}
