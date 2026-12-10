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
    /// <summary>Swimming up and down (m/s), in a fluid that lets you swim fully.</summary>
    private const float SwimUpSpeed = 2.4f;
    private const float SwimDownSpeed = 2.4f;

    /// <summary>How fast you sink with nothing pressed (m/s, in water; slower in denser liquids).</summary>
    private const float SinkSpeed = 0.8f;

    /// <summary>Sprint-swimming speed (m/s), the way you look.</summary>
    private const float SwimSprintSpeed = 5.6f;

    /// <summary>Sprint-swimming: head under, moving fast the way you look.</summary>
    public bool SwimSprinting { get; private set; }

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
    /// Changes this tick's velocity for the liquid the player is in, as in Minecraft: the liquid
    /// holds you up, so with nothing pressed you sink slowly; Space swims up at a steady speed
    /// (bobbing at the surface), Shift down. Sprinting with your head under swims fast the way you
    /// look, up and down too. Thick liquids (lava, mud) slow all of it. A stream pushes you along.
    /// Returns how much walking speed is left (1 out of it).
    /// </summary>
    private float Swim(ref Vector3 velocity, float dt, bool up, bool down, Vector3 wish)
    {
        if (InFluid is not { } fluid || Submerged <= 0.05f)
        {
            SwimSprinting = false;
            return 1f;
        }
        // The liquid takes the weight off: none of gravity once you're well in (some at the surface, so you bob).
        velocity.Y += Gravity * Mathf.Min(1, Submerged / 0.6f) * dt;

        SwimSprinting = Sprinting && EyesIn is not null && wish != Vector3.Zero && fluid.Swim >= 0.5f;
        if (SwimSprinting)
        {
            var look = -Camera.GlobalTransform.Basis.Z;
            velocity = velocity.Lerp(look * SwimSprintSpeed * fluid.Swim, Mathf.Min(1, 5f * dt));
        }
        else
        {
            var targetY = up && fluid.Swim > 0 ? SwimUpSpeed * Mathf.Min(1, fluid.Swim)
                : down ? -SwimDownSpeed
                : -SinkSpeed / Mathf.Max(0.5f, fluid.Density);
            velocity.Y = Mathf.MoveToward(velocity.Y, targetY, 10f * dt);
            // Thick liquids hold you back.
            var drag = fluid.Drag * 3f * Submerged;
            velocity.X *= Mathf.Exp(-drag * dt);
            velocity.Z *= Mathf.Exp(-drag * dt);
        }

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

    /// <summary>Which way the liquid at the feet runs, length 0 to 1 (rivers, streams and waterfalls push).</summary>
    private Vector2 Stream()
    {
        var cell = Cells.At(GlobalPosition + new Vector3(0, 0.1f, 0));
        var flow = Core.Fluids.FluidFlow.At(_world, cell, RiverCourse);
        var flat = new Vector2(flow.X, flow.Z) / Core.Fluids.FluidFlow.FlowSpeed;
        return flat.LengthSquared() > 1 ? flat.Normalized() : flat;
    }

    private System.Numerics.Vector2? RiverCourse(int x, int z) =>
        _world.Generator.RiverAt(x, z) is { } river ? new System.Numerics.Vector2(river.DirX, river.DirZ) : null;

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
