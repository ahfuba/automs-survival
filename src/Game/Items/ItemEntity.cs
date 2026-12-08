using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.Physics;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Items;

/// <summary>
/// An item lying in the world, simulated on the server: it flies, tumbles, bounces and settles
/// flat. No physics engine: it moves on the cell grid (<see cref="GridCollision"/>) and only asks
/// the engine whether a block body is under it, so hundreds of items cost next to nothing.
/// </summary>
public partial class ItemEntity : Node3D
{
    private const float Gravity = 22f;
    private const float Bounce = 0.25f;     // of the speed it hit the ground with
    private const float WallBounce = 0.3f;
    private const float GroundFriction = 9f;  // per second, on the ground
    private const float AirDrag = 0.05f;
    private const float SpinDrag = 0.8f;      // per second, in the air
    private const float SettleRate = 10f;     // how fast it turns flat on the ground, per second
    private const float RestSpeed = 0.06f;

    private readonly GameContent _content;
    private readonly bool _draw;
    private float _restFor;

    public ItemEntity(GameContent content, int netId, ItemStack stack, bool draw)
    {
        _content = content;
        _draw = draw;
        NetId = netId;
        Stack = stack;
    }

    public ItemEntity() : this(null!, 0, default, false) { }

    public int NetId { get; }
    public ItemStack Stack { get; private set; }
    public Node3D? Model { get; private set; }

    public Vector3 LinearVelocity { get; set; }
    public Vector3 AngularVelocity { get; set; }

    /// <summary>At rest: not simulated until something nearby changes (see <see cref="Wake"/>).</summary>
    public bool Sleeping { get; set; }

    /// <summary>Held still (no ground loaded under it yet).</summary>
    public bool Freeze { get; set; }

    /// <summary>Carried by a physgun (steered each tick, can't be picked up).</summary>
    public bool Grabbed { get; set; }

    /// <summary>Frozen in the air by a physgun until unfrozen; doesn't despawn.</summary>
    public bool Pinned { get; set; }

    /// <summary>Seconds since it appeared.</summary>
    public double Age { get; set; }

    /// <summary>Nobody can pick it up until this runs out (so thrown items fly first).</summary>
    public double PickupDelay { get; set; }

    /// <summary>Whether its resting pose has been sent to clients.</summary>
    public bool SentResting { get; set; }

    public bool Resting => Sleeping || Freeze;

    /// <summary>The block body collider it lies on (as of its last step), and where; null on the ground or in the air.</summary>
    public GodotObject? RestingOn { get; private set; }
    public Vector3 RestPoint { get; private set; }

    /// <summary>How fast it was falling when it landed on a body (m/s), until that's been put into the body; else 0.</summary>
    public float Landing { get; set; }

    /// <summary>Falls slower than this onto a body are just weight, not a knock.</summary>
    private const float LandingSpeed = 2f;

    public void Wake()
    {
        Sleeping = false;
        _restFor = 0;
    }

    public override void _Ready()
    {
        if (_draw)
        {
            Model = ItemModel.Build(_content, Stack);
            AddChild(Model);
        }
    }

    public void SetStack(ItemStack stack)
    {
        var redraw = ItemModel.Shape(_content, stack) != ItemModel.Shape(_content, Stack);
        Stack = stack;
        if (redraw && Model is not null)
            ItemModel.Fill(Model, _content, stack);
    }

    /// <summary>Whether it is a flat item (lies on its face) rather than a little cube.</summary>
    private bool Flat => !ItemModel.IsBlock(_content, Stack.Item);

    /// <summary>Half its collision box, lying flat.</summary>
    private Vector3 Half
    {
        get
        {
            var size = ItemModel.Size(_content, Stack.Item);
            return Flat ? new Vector3(size.X, size.Z, size.Y) / 2 : size / 2;
        }
    }

    private static System.Numerics.Vector3 N(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 G(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);

    /// <summary>One physics tick (called by <see cref="ItemSync"/> on the server).</summary>
    public void Step(GridCollision grid, PhysicsDirectSpaceState3D space, float dt, Core.World.VoxelWorld? world = null)
    {
        if (Resting)
            return;
        var half = Half;
        var v = LinearVelocity;
        v.Y -= Gravity * dt;
        v *= 1 - AirDrag * dt;
        var floating = world is not null && Float(world, half, ref v, dt);

        var box = Box.Around(N(Position), N(half));
        var move = grid.Move(box, N(v * dt));
        var moved = G(move.Moved);
        var grounded = move.Landed;
        if (move.Landed)
            v.Y = -v.Y * Bounce < 1f ? 0 : -v.Y * Bounce;
        else if (move.HitY)
            v.Y = 0;
        if (move.HitX)
            v.X = -v.X * WallBounce;
        if (move.HitZ)
            v.Z = -v.Z * WallBounce;

        // Block bodies: rest on top of one; pop out of one that fell onto it.
        var bodyQuery = PhysicsRayQueryParameters3D.Create(Position + moved + Vector3.Up * half.Y, Position + moved + Vector3.Down * (half.Y + 0.02f), PhysicsLayers.Bodies);
        bodyQuery.HitFromInside = true;
        var hit = space.IntersectRay(bodyQuery);
        var wasOnBody = RestingOn is not null;
        RestingOn = null;
        if (hit.Count > 0)
        {
            var at = (Vector3)hit["position"];
            var top = at.Y + half.Y;
            if ((Vector3)hit["normal"] == Vector3.Zero)
                v.Y = Math.Max(v.Y, 3f); // inside a body: climb out
            else if (Position.Y + moved.Y < top + 0.02f)
            {
                if (Position.Y + moved.Y < top)
                    moved.Y = top - Position.Y;
                if (v.Y < -LandingSpeed && !wasOnBody) // a fall ending, not riding along
                    Landing = Math.Max(Landing, -v.Y);
                if (v.Y < 0)
                    v.Y = 0;
                grounded = true;
                RestingOn = hit["collider"].AsGodotObject();
                RestPoint = at;
            }
        }
        Position += moved;

        var rotation = Quaternion;
        if (grounded)
        {
            var slow = Mathf.Min(1, GroundFriction * dt);
            v.X -= v.X * slow;
            v.Z -= v.Z * slow;
            AngularVelocity = AngularVelocity.Lerp(Vector3.Zero, slow);
            rotation = rotation.Slerp(FlatTo(rotation), Mathf.Min(1, SettleRate * dt));
        }
        else
            AngularVelocity *= 1 - SpinDrag * dt;
        var spin = AngularVelocity.Length();
        if (spin > 1e-4f)
            rotation = new Quaternion(AngularVelocity / spin, spin * dt) * rotation;
        Quaternion = rotation.Normalized();
        LinearVelocity = v;

        // Asleep once it has lain still for a moment.
        _restFor = grounded && !floating && v.LengthSquared() < RestSpeed * RestSpeed ? _restFor + dt : 0;
        if (_restFor > 0.4f)
        {
            Quaternion = FlatTo(Quaternion);
            LinearVelocity = AngularVelocity = Vector3.Zero;
            Sleeping = true;
        }
    }

    /// <summary>
    /// In a liquid: lifted by what it pushes aside (it floats if its material does), slowed, and
    /// carried a little downhill by a stream. Returns whether it is in one.
    /// </summary>
    private bool Float(Core.World.VoxelWorld world, Vector3 half, ref Vector3 v, float dt)
    {
        var cell = Cells.At(Position);
        var fluid = world.PeekFluid(cell);
        if (fluid.IsEmpty)
            return false;
        var covered = !world.PeekFluid(cell with { Y = cell.Y + 1 }).IsEmpty;
        var surface = cell.Y + (covered ? 1f : Core.Meshing.FluidMesher.Height(fluid));
        var under = Mathf.Clamp((surface - (Position.Y - half.Y)) / (2 * half.Y), 0f, 1f);
        if (under <= 0)
            return false;
        var kind = _content.FluidType(fluid.Type);
        var item = _content.Item(Stack.Item);
        var buoyancy = item.Buoyancy
            ?? (item.PlacesBlock is { } block ? _content.Block(_content.BlockId(block)).Material.Buoyancy : 0.5f);
        v.Y += Gravity * buoyancy * kind.Density * under * dt;
        v *= Mathf.Exp(-kind.Drag * 4f * under * dt);
        return true;
    }

    /// <summary>
    /// The nearest way of lying flat: the item turned the least so that one of its axes points
    /// straight up (its thin axis, for a flat item).
    /// </summary>
    private Quaternion FlatTo(Quaternion rotation)
    {
        var basis = new Basis(rotation);
        var best = basis.Z;
        if (!Flat)
        {
            foreach (var axis in new[] { basis.X, basis.Y })
                if (Mathf.Abs(axis.Y) > Mathf.Abs(best.Y))
                    best = axis;
        }
        var up = best.Y >= 0 ? Vector3.Up : Vector3.Down;
        var from = best.Normalized();
        var cross = from.Cross(up);
        if (cross.LengthSquared() < 1e-8f)
            return rotation;
        var turn = new Quaternion(cross.Normalized(), from.AngleTo(up));
        return (turn * rotation).Normalized();
    }
}
