using Automs.Core.Fluids;
using Automs.Core.Meshing;
using Automs.Core.World;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Player;

/// <summary>
/// The player in liquids: in water you float and swim (Space up, Shift down) and move slowly;
/// lava is thick, you wade through it and can barely rise. A stream pushes you along. With the
/// eyes under, the view takes the liquid's colour (see <c>Hud</c>).
/// </summary>
public partial class PlayerController
{
    /// <summary>How much the body floats when all under (1 would hang still; a little under, you sink slowly).</summary>
    private const float BodyBuoyancy = 0.92f;

    /// <summary>Fastest swimming up (m/s), in a fluid that lets you swim fully.</summary>
    private const float SwimUpSpeed = 3.2f;

    /// <summary>How fast the strongest stream carries you (m/s).</summary>
    private const float StreamSpeed = 2.2f;

    /// <summary>0 to 1: how much of the player's height is in a liquid.</summary>
    public float Submerged { get; private set; }

    /// <summary>The liquid the player is in, if any (the deepest part of them).</summary>
    public FluidType? InFluid { get; private set; }

    /// <summary>The liquid over the eyes, if any.</summary>
    public FluidType? EyesIn { get; private set; }

    /// <summary>Works out how far the player is in a liquid, and what is over their eyes.</summary>
    private void SenseFluids()
    {
        var feet = GlobalPosition;
        var column = Cells.At(feet);
        var top = feet.Y + Height;
        var under = 0f;
        FluidType? kind = null;
        for (var y = column.Y; y <= Mathf.FloorToInt(top); y++)
        {
            var fluid = _world.PeekFluid(column with { Y = y });
            if (fluid.IsEmpty)
                continue;
            var covered = !_world.PeekFluid(column with { Y = y + 1 }).IsEmpty;
            var surface = y + (covered ? 1f : FluidMesher.Height(fluid));
            var from = Mathf.Max(y, feet.Y);
            var to = Mathf.Min(surface, top);
            if (to > from)
            {
                under += to - from;
                kind ??= _world.Content.FluidType(fluid.Type);
            }
        }
        Submerged = Mathf.Clamp(under / Height, 0, 1);
        InFluid = kind;

        var eye = _head.GlobalPosition;
        var eyeCell = Cells.At(eye);
        var there = _world.PeekFluid(eyeCell);
        EyesIn = !there.IsEmpty && (eye.Y - eyeCell.Y < FluidMesher.Height(there) || !_world.PeekFluid(eyeCell with { Y = eyeCell.Y + 1 }).IsEmpty)
            ? _world.Content.FluidType(there.Type)
            : null;
    }

    /// <summary>
    /// Changes this tick's velocity for the liquid the player is in: lift against gravity, drag,
    /// swimming, and the push of a stream. Returns how much walking speed is left (1 out of it).
    /// </summary>
    private float Swim(ref Vector3 velocity, float dt, bool up, bool down)
    {
        if (InFluid is not { } fluid || Submerged <= 0.05f)
            return 1f;
        // Lift: the part under water floats (gravity was already applied this tick).
        velocity.Y += Gravity * BodyBuoyancy * Mathf.Min(1, Submerged / 0.7f) * dt;

        // Drag, more the deeper and the thicker.
        var drag = fluid.Drag * 5f * Submerged;
        velocity *= Mathf.Exp(-drag * dt);

        if (up && fluid.Swim > 0)
            velocity.Y = Mathf.MoveToward(velocity.Y, SwimUpSpeed * fluid.Swim, 14f * dt);
        else if (down)
            velocity.Y = Mathf.MoveToward(velocity.Y, -SwimUpSpeed * 0.8f, 10f * dt);

        // A stream carries you downhill along its surface.
        var push = Stream();
        if (push != Vector2.Zero)
        {
            velocity.X += push.X * StreamSpeed * Submerged * 3f * dt;
            velocity.Z += push.Y * StreamSpeed * Submerged * 3f * dt;
        }
        return WadeScale();
    }

    /// <summary>How much of the walking speed is left, in what the player stands in (1 out of liquids).</summary>
    private float WadeScale() =>
        InFluid is { } fluid ? Mathf.Lerp(1f, 1f - fluid.Drag * 0.6f, Mathf.Min(1, Submerged / 0.5f)) : 1f;

    /// <summary>Which way the liquid at the feet runs (towards lower neighbours), length 0 to 1.</summary>
    private Vector2 Stream()
    {
        var cell = Cells.At(GlobalPosition + new Vector3(0, 0.1f, 0));
        var here = _world.PeekFluid(cell);
        if (here.IsEmpty)
            return Vector2.Zero;
        var flow = Vector2.Zero;
        Span<(int X, int Z)> sides = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        foreach (var (dx, dz) in sides)
        {
            var next = new BlockPos(cell.X + dx, cell.Y, cell.Z + dz);
            if (_world.IsSolid(next))
                continue;
            var there = _world.PeekFluid(next);
            var drop = there.IsEmpty && !_world.IsSolid(next with { Y = next.Y - 1 }) ? Fluid.Full : here.Amount - (there.Type == here.Type ? there.Amount : 0);
            if (drop > 0)
                flow += new Vector2(dx, dz) * drop / Fluid.Full;
        }
        return flow.LengthSquared() > 1 ? flow.Normalized() : flow;
    }

    /// <summary>
    /// Right click with a bucket: an empty one scoops up the liquid aimed at (the ray stops at
    /// liquids too), a full one pours into the cell in front of the block aimed at.
    /// </summary>
    private void UseBucket(Core.Content.BucketInfo bucket)
    {
        if (bucket.Fluid is not null)
        {
            if (Target is { } aim)
                _net.UseBucket(aim.Adjacent, SelectedSlot);
            return;
        }
        var origin = _head.GlobalPosition;
        var forward = -Camera.GlobalTransform.Basis.Z;
        var hit = VoxelRaycast.CastMeters(
            new System.Numerics.Vector3(origin.X, origin.Y, origin.Z),
            new System.Numerics.Vector3(forward.X, forward.Y, forward.Z),
            Reach, p => _world.IsSolid(p) || !_world.PeekFluid(p).IsEmpty);
        if (hit is { } h && !_world.PeekFluid(h.Block).IsEmpty)
            _net.UseBucket(h.Block, SelectedSlot);
    }
}
