using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.Physics;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Automs.Game.Audio;
using Automs.Game.Net;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Player;

/// <summary>
/// First-person player: walking (up steps of up to half a metre), sneaking, jumping, sprinting,
/// a debug fly mode, and breaking and placing terrain a box at a time (1 m). Controls are fixed for now; rebindable input comes later.
/// Ctrl starts a sprint that lasts while you keep moving forward; Shift sneaks (slower, eyes
/// lower, and you won't walk off edges), or descends while flying.
/// </summary>
/// <remarks>
/// The ground is collided with on the cell grid (<see cref="GridCollision"/>), never through the
/// physics engine, which only sees the player for block bodies (to stand and ride on them).
/// Edits are requests: they go to the server (or the local server in single-player), which
/// checks and applies them. Placing uses the selected hotbar slot's material. F5 switches
/// to a third-person view of your own avatar.
/// </remarks>
public partial class PlayerController : CharacterBody3D
{
    public const float Height = 1.8f;
    public const float Radius = 0.3f;
    private const float EyeHeight = 1.62f;
    private const float SneakEyeHeight = 1.32f;
    private const float SneakSpeed = 1.4f;
    private const float EdgeProbe = 0.6f; // a drop deeper than this is an edge while sneaking
    private const float WalkSpeed = 4.3f;
    private const float SprintSpeed = 5.6f;
    private const float FlySpeed = 11f;
    private const float FlyPickUp = 3.5f;  // how quickly flying gets up to speed (per second)
    private const float FlyGlide = 2.5f;   // how quickly it slows with no key held: a short glide
    private const float FlyVertical = 7f;  // up and down settle faster, as in creative flight
    public const float Gravity = 28f;
    private const float JumpVelocity = 8.4f; // about 1.25 m high
    private const float StepHeight = 0.55f; // ledges up to half a block (thin branches, roots) are walked up; whole blocks need a jump

    /// <summary>About how long the view takes to catch up after the feet hop a step, in seconds.</summary>
    private const float StepSmoothTime = 0.09f;

    /// <summary>The farthest the view may trail the feet on stairs, in metres.</summary>
    private const float MaxStepLag = 0.8f;
    public const float Reach = 5f;
    private const float LookSensitivity = 0.0025f;
    private const double ActionRepeat = 0.22;
    private const double BreakDelay = 0.25; // pause after breaking a block before the next one starts
    private const float ThirdPersonDistance = 4f;

    private readonly VoxelWorld _world;
    private readonly ChunkStreamer _streamer;
    private readonly NetSession _net;
    private readonly Color _color;

    private Node3D _head = null!;
    private float _eye = EyeHeight;   // eye height above the feet, eased when sneaking
    private float _stepLag, _stepLagSpeed; // how far the view trails the feet on steps, and how fast it is catching up
    private MeshInstance3D _highlight = null!;
    private PlayerAvatar _avatar = null!;
    private double _actionCooldown;
    private (BlockPos Min, BlockPos Max)? _breakingBox;
    private float _breakingSeconds;
    private (int Piece, Vector3I Min, Vector3I Max)? _breakingPiece;
    private double _punchCooldown;
    private const double PunchInterval = 0.35; // a swing's rhythm while holding the button on a body

    // The physgun (see NetSession.Physgun).
    private bool _gunDown;          // the left button was down last frame, holding a physgun
    private bool _gunFroze;         // froze what it carried this press: wait for the button to come up
    private bool _gunRightDown;
    private (NetSession.CarryKind, int)? _carried; // what the last beam was to, to take its distance once
    private float _carryDistance;
    private Vector2 _carryTurn;     // turning asked for (E and the mouse) since last sent
    private double _sinceCarrySent;
    private const double CarrySendInterval = 1.0 / 60;
    private const float CarryTurnSensitivity = 0.006f;

    public PlayerController(VoxelWorld world, ChunkStreamer streamer, NetSession net, Color color)
    {
        _world = world;
        _streamer = streamer;
        _net = net;
        _color = color;
    }

    public PlayerController() : this(null!, null!, null!, Colors.White) { }

    public Camera3D Camera { get; private set; } = null!;
    public bool Flying { get; private set; }
    public bool Sprinting { get; private set; }
    public bool Sneaking { get; private set; }

    /// <summary>
    /// True while the player is inside a block body (one fell or slid onto them). Like being
    /// inside a block in Minecraft: the body never shoves them anywhere (certainly not through
    /// the ground); they're stuck, can only creep out slowly, and can't jump.
    /// </summary>
    public bool InsideBody { get; private set; }

    /// <summary>0 to 1: how far the player has been suffocating, with their head inside a body. Eases back when they get out.</summary>
    public float Suffocation { get; private set; }

    private const float StuckSpeedScale = 0.3f;
    private const float SuffocateRate = 0.8f; // per second with the head inside; recovery is twice as fast
    private PhysicsShapeQueryParameters3D? _insideQuery;
    public bool ThirdPerson { get; private set; }

    /// <summary>View yaw in radians (0 = facing −Z).</summary>
    public float Yaw => Rotation.Y;

    /// <summary>View pitch in radians (positive = up).</summary>
    public float Pitch => _head.Rotation.X;

    /// <summary>False until the terrain under the player has loaded; until then the player is held in place.</summary>
    public bool TerrainReady { get; private set; }

    /// <summary>How far through breaking the targeted block (0–1), or 0 when not breaking.</summary>
    public float BreakProgress { get; private set; }

    /// <summary>The selected hotbar slot (0–8).</summary>
    public int SelectedSlot { get; private set; }
    public VoxelHit? Target { get; private set; }

    /// <summary>The block body block aimed at (a felled tree, a fallen beam), when that is nearer than any terrain block.</summary>
    public BodyHit? BodyTarget { get; private set; }

    /// <summary>Raised when the player right-clicks a workbench (without sneaking).</summary>
    public event Action<BlockPos>? OpenWorkbench;

    /// <summary>True while a screen (the inventory) has the mouse and keyboard.</summary>
    public bool InputBlocked { get; set; }

    public void Select(int slot) => SelectedSlot = Math.Clamp(slot, 0, Inventory.HotbarSize - 1);

    /// <summary>Whether the selected item is a physgun the player can use (creative).</summary>
    public bool HoldingPhysgun =>
        _net.LocalCreative && _net.LocalInventory[SelectedSlot] is { IsEmpty: false } stack && _world.Content.Item(stack.Item).Physgun;

    /// <summary>True while carrying something with the physgun (the wheel and E then steer it).</summary>
    public bool Carrying => _gunDown && !_gunFroze && _net.LocalBeam is not null;

    public override void _Ready()
    {
        FloorMaxAngle = Mathf.DegToRad(50);
        // Players have a layer of their own that bodies don't collide with, so walking on a body
        // never shoves it. The engine only sees bodies for them: the ground is GridCollision's.
        CollisionLayer = PhysicsLayers.Players;
        CollisionMask = PhysicsLayers.Bodies;
        FloorSnapLength = 0.4f;

        AddChild(new CollisionShape3D
        {
            // Flat-bottomed, so it stands squarely on cell tops and steps cleanly; a capsule rolls over every edge.
            Shape = new CylinderShape3D { Radius = Radius, Height = Height },
            Position = new Vector3(0, Height / 2, 0),
        });

        _head = new Node3D { Position = new Vector3(0, EyeHeight, 0) };
        AddChild(_head);
        Camera = new Camera3D { Fov = 75, Near = 0.05f, Far = 40_000f }; // the far side of the world (see FarTerrain)
        _head.AddChild(Camera);

        _highlight = new MeshInstance3D { Mesh = CreateOutlineMesh(new Color(0, 0, 0, 0.8f)), TopLevel = true, Visible = false };
        AddChild(_highlight);

        _avatar = new PlayerAvatar("", _color) { TopLevel = true, Visible = false, ShowName = false, Footsteps = new Footsteps(_net.Underfoot) };
        AddChild(_avatar);
    }

    /// <summary>Switches between first person and a camera behind the player showing their avatar.</summary>
    public void SetThirdPerson(bool on)
    {
        ThirdPerson = on;
        Camera.Position = on ? new Vector3(0, 0, ThirdPersonDistance) : Vector3.Zero;
        _avatar.Visible = on;
    }

    /// <summary>Points the view: yaw and pitch in degrees.</summary>
    /// <summary>Debug: puts the player somewhere, flying so they stay there.</summary>
    public void PlaceAt(Vector3 feet)
    {
        Flying = true;
        _velocity = Vector3.Zero;
        GlobalPosition = feet;
    }

    public void Look(float yawDegrees, float pitchDegrees)
    {
        Rotation = new Vector3(0, Mathf.DegToRad(yawDegrees), 0);
        _head.Rotation = new Vector3(Mathf.DegToRad(Mathf.Clamp(pitchDegrees, -89, 89)), 0, 0);
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (InputBlocked)
            return;
        switch (@event)
        {
            case InputEventMouseButton { Pressed: true } when Input.MouseMode != Input.MouseModeEnum.Captured:
                Input.MouseMode = Input.MouseModeEnum.Captured;
                _actionCooldown = ActionRepeat; // the capturing click shouldn't also break a block
                GetViewport().SetInputAsHandled();
                break;
            case InputEventKey { Keycode: Key.Escape, Pressed: true }:
                Input.MouseMode = Input.MouseModeEnum.Visible;
                break;
            case InputEventMouseMotion motion when Input.MouseMode == Input.MouseModeEnum.Captured && Carrying && Input.IsKeyPressed(Key.E):
                _carryTurn += new Vector2(-motion.Relative.X, motion.Relative.Y) * CarryTurnSensitivity; // spins it the way the mouse goes
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.WheelUp or MouseButton.WheelDown, Pressed: true } wheel when Carrying:
                _carryDistance = Math.Clamp(_carryDistance * (wheel.ButtonIndex == MouseButton.WheelUp ? 1.12f : 1 / 1.12f),
                    NetSession.PhysgunNearest, NetSession.PhysgunRange);
                break;
            case InputEventMouseMotion motion when Input.MouseMode == Input.MouseModeEnum.Captured:
                RotateY(-motion.Relative.X * LookSensitivity);
                var pitch = Mathf.Clamp(_head.Rotation.X - motion.Relative.Y * LookSensitivity, -1.55f, 1.55f);
                _head.Rotation = new Vector3(pitch, 0, 0);
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.WheelDown, Pressed: true }:
                SelectedSlot = (SelectedSlot + 1) % Inventory.HotbarSize;
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.WheelUp, Pressed: true }:
                SelectedSlot = (SelectedSlot + Inventory.HotbarSize - 1) % Inventory.HotbarSize;
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.Middle, Pressed: true }:
                PickBlock();
                break;
            case InputEventKey { Pressed: true, Echo: false } key:
                if (key.Keycode == Key.F)
                    Flying = !Flying;
                else if (key.Keycode == Key.Q)
                    _net.Act(new InventoryAction(InventoryActionKind.Drop, SelectedSlot, key.CtrlPressed ? 1 : 0));
                else if (key.Keycode == Key.F4)
                    _net.ToggleCreative();
                else if (key.Keycode == Key.F5)
                    SetThirdPerson(!ThirdPerson);
                else if (key.Keycode == Key.R && HoldingPhysgun)
                    _net.PhysgunUnfreeze(Camera.GlobalPosition, -Camera.GlobalBasis.Z);
                else if (key.Keycode == Key.F8)
                    GrowTree(key.ShiftPressed ? TreeSpecies.Pine : TreeSpecies.Oak);
                else if (key.Keycode >= Key.Key1 && key.Keycode < Key.Key1 + Inventory.HotbarSize)
                    SelectedSlot = (int)(key.Keycode - Key.Key1);
                break;
        }
    }

    /// <summary>A short message for the HUD (a tree grown, and the like).</summary>
    public event Action<string>? Notice;

    /// <summary>F8 (Shift+F8 for a pine): grows a new oak where you're aiming, as a natural tree you can fell. Host only.</summary>
    private void GrowTree(TreeSpecies species)
    {
        if (!_net.IsAuthority)
        {
            Notice?.Invoke("Only the host can grow trees.");
            return;
        }
        if (Target is not { } hit)
        {
            Notice?.Invoke("Aim at the ground where the tree should grow.");
            return;
        }
        var seed = (ulong)Random.Shared.NextInt64();
        var count = _net.GrowTree(species, seed, hit.Adjacent);
        Notice?.Invoke($"Grew a {species.ToString().ToLowerInvariant()} ({count} blocks). F8 again for another; Shift+F8 for a pine.");
    }

    /// <summary>The player's velocity (the engine's <see cref="CharacterBody3D.Velocity"/> is only used for moving among bodies).</summary>
    private Vector3 _velocity;

    /// <summary>Whether the player stood on something (ground or a body) after the last tick.</summary>
    private bool _grounded;

    private static System.Numerics.Vector3 N(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 G(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);

    /// <summary>The player's box with the feet at <paramref name="feet"/>.</summary>
    private static Box BoxAt(Vector3 feet) => Box.Standing(N(feet), Radius, Height);

    /// <summary>Whether the chunks the player stands in and on are in memory.</summary>
    private bool GroundLoaded()
    {
        var feet = _world.Topology.CellAt(GlobalPosition.X, GlobalPosition.Y, GlobalPosition.Z);
        return _world.TryGetChunk(_world.Topology.ChunkOf(feet), out _)
            && _world.TryGetChunk(_world.Topology.ChunkOf(feet with { Y = feet.Y - Grid.Cells(2) }), out _);
    }

    public override void _PhysicsProcess(double delta)
    {
        if (!TerrainReady)
        {
            TerrainReady = GroundLoaded();
            return;
        }

        var dt = (float)delta;
        CheckInsideBody(dt);
        var grid = new GridCollision(_world);
        var input = Vector2.Zero;
        if (!InputBlocked)
        {
            if (Input.IsKeyPressed(Key.W)) input.Y -= 1;
            if (Input.IsKeyPressed(Key.S)) input.Y += 1;
            if (Input.IsKeyPressed(Key.A)) input.X -= 1;
            if (Input.IsKeyPressed(Key.D)) input.X += 1;
        }
        var wish = Transform.Basis * new Vector3(input.X, 0, input.Y);
        wish.Y = 0;
        if (wish != Vector3.Zero)
            wish = wish.Normalized();

        var shift = !InputBlocked && Input.IsKeyPressed(Key.Shift);
        var ctrl = !InputBlocked && Input.IsKeyPressed(Key.Ctrl);
        Sneaking = shift && !Flying;
        // Like Minecraft: Ctrl starts a sprint, which lasts while moving forward.
        if (ctrl && input.Y < 0 && !Sneaking)
            Sprinting = true;
        else if (input.Y >= 0 || Sneaking)
            Sprinting = false;

        SenseFluids();
        var velocity = _velocity;
        var jumped = false;
        if (Flying)
        {
            // Like creative flight: speed builds up and glides off rather than snapping.
            var speed = Sprinting ? FlySpeed * 4 : FlySpeed;
            var vertical = InputBlocked ? 0 : (Input.IsKeyPressed(Key.Space) ? 1 : 0) - (shift ? 1 : 0);
            var target = wish * speed;
            var across = Mathf.Min(1, (wish == Vector3.Zero ? FlyGlide : FlyPickUp) * dt);
            velocity.X = Mathf.Lerp(velocity.X, target.X, across);
            velocity.Z = Mathf.Lerp(velocity.Z, target.Z, across);
            velocity.Y = Mathf.Lerp(velocity.Y, vertical * FlySpeed, Mathf.Min(1, FlyVertical * dt));
        }
        else
        {
            var speed = (Sneaking ? SneakSpeed : Sprinting ? SprintSpeed : WalkSpeed) * (InsideBody ? StuckSpeedScale : 1f) * WadeScale();
            var control = _grounded ? 1f : 0.3f;
            var target = wish * speed;
            velocity.X = Mathf.Lerp(velocity.X, target.X, Mathf.Min(1, 12 * control * dt));
            velocity.Z = Mathf.Lerp(velocity.Z, target.Z, Mathf.Min(1, 12 * control * dt));
            velocity.Y -= Gravity * dt;
            if (_grounded && !InputBlocked && !InsideBody && Submerged < 0.5f && Input.IsKeyPressed(Key.Space))
            {
                velocity.Y = JumpVelocity;
                jumped = true;
            }
            else if (Sneaking && _grounded && InFluid is null)
                StopAtEdges(grid, ref velocity, dt);
            var space = !InputBlocked && Input.IsKeyPressed(Key.Space);
            if (!jumped)
                Swim(ref velocity, dt, up: space, down: shift, wish);
        }

        var wasGrounded = _grounded;
        var before = GlobalPosition;

        // The ground: on the grid, stepping up ledges while walking.
        var walking = !Flying && wasGrounded && !InsideBody && !jumped;
        var move = grid.Move(BoxAt(before), N(velocity * dt), walking ? StepHeight : 0, walking);
        var moved = G(move.Moved);
        if (move.HitX)
            velocity.X = 0;
        if (move.HitZ)
            velocity.Z = 0;
        if (move.HitY)
            velocity.Y = 0;
        // Swimming into a bank with Space held: climb out over it.
        if (!Flying && InFluid is { Swim: > 0 } && Submerged > 0.15f && (move.HitX || move.HitZ)
            && !InputBlocked && Input.IsKeyPressed(Key.Space))
            velocity.Y = Mathf.Max(velocity.Y, JumpVelocity * 0.75f);
        var landed = move.Landed;

        // Walking off a step down: stay on the ground rather than drop off it.
        if (walking && !landed && velocity.Y <= 0)
        {
            var down = grid.Clip(BoxAt(before + moved), 1, -StepHeight);
            if (down > -StepHeight)
            {
                moved.Y += down;
                velocity.Y = 0;
                landed = true;
            }
        }

        // Block bodies, through the engine: the same move, cut short by any body in the way.
        Velocity = moved / dt;
        MoveAndSlide();
        if (grid.Overlaps(BoxAt(GlobalPosition)) && !grid.Overlaps(BoxAt(before + moved)))
            GlobalPosition = before + moved; // a body slid the player into the ground: ignore it
        var actual = GlobalPosition - before;
        for (var axis = 0; axis < 3; axis++)
            if (Mathf.Abs(actual[axis] - moved[axis]) > 1e-3f && Mathf.Abs(actual[axis]) < Mathf.Abs(moved[axis]))
                velocity[axis] = 0; // stopped by a body
        Pushing = PushOf(new Vector3(wish.X, 0, wish.Z) * (Flying ? 0 : (Sneaking ? SneakSpeed : Sprinting ? SprintSpeed : WalkSpeed)));
        var onBody = IsOnFloor();
        if (onBody && velocity.Y < 0)
            velocity.Y = 0;
        _grounded = !Flying && (landed || onBody);
        _velocity = velocity;

        // Walking up or down steps, the feet hop a cell at a time; the view glides instead,
        // trailing a little and catching up. Jumps and falls are not smoothed.
        if (wasGrounded && _grounded && !Flying)
            _stepLag -= GlobalPosition.Y - before.Y;
        _stepLag = Smoothing.Damp(Mathf.Clamp(_stepLag, -MaxStepLag, MaxStepLag), 0, ref _stepLagSpeed, StepSmoothTime, dt);
        _eye = Mathf.Lerp(_eye, Sneaking ? SneakEyeHeight : EyeHeight, Mathf.Min(1, 14 * dt));
        _head.Position = _head.Position with { Y = _eye + _stepLag };
    }

    /// <summary>
    /// What the player is pushing against: where they want to go, into the side of a block body
    /// they bumped into this tick (m/s, world, flat), or zero. The server pushes the body with it
    /// (see <c>NetSession.PressPlayers</c>); the player's own movement doesn't change.
    /// </summary>
    public Vector3 Pushing { get; private set; }

    private Vector3 PushOf(Vector3 wanted)
    {
        if (wanted.LengthSquared() < 1e-4f)
            return Vector3.Zero;
        var push = Vector3.Zero;
        for (var i = 0; i < GetSlideCollisionCount(); i++)
        {
            var normal = GetSlideCollision(i).GetNormal();
            if (Mathf.Abs(normal.Y) > 0.5f)
                continue; // floor or ceiling, not a side
            var into = -new Vector3(normal.X, 0, normal.Z).Normalized();
            var along = wanted.Dot(into);
            if (along > push.Length())
                push = into * along;
        }
        return push;
    }

    /// <summary>
    /// Whether the player overlaps a block body, and whether their head is in one. While inside,
    /// the player stops colliding with bodies, so the physics can't push them out sideways or
    /// down through the terrain; they creep out on their own. The test shape is a little smaller
    /// than the player, so standing on or brushing against a body doesn't count.
    /// </summary>
    private void CheckInsideBody(float dt)
    {
        var space = GetWorld3D().DirectSpaceState;
        _insideQuery ??= new PhysicsShapeQueryParameters3D
        {
            Shape = new CapsuleShape3D { Radius = Radius - 0.05f, Height = Height - 0.2f },
            CollisionMask = PhysicsLayers.Bodies,
        };
        _insideQuery.Transform = new Transform3D(Basis.Identity, GlobalPosition + new Vector3(0, Height / 2, 0));
        InsideBody = space.IntersectShape(_insideQuery, 1).Count > 0;
        CollisionMask = InsideBody ? 0 : PhysicsLayers.Bodies;

        var eye = new PhysicsPointQueryParameters3D { Position = _head.GlobalPosition, CollisionMask = PhysicsLayers.Bodies };
        var headInside = InsideBody && space.IntersectPoint(eye, 1).Count > 0;
        Suffocation = Mathf.Clamp(Suffocation + (headInside ? SuffocateRate : -2 * SuffocateRate) * dt, 0f, 1f);
    }

    /// <summary>While sneaking, cancels any horizontal movement that would step off a ledge (of the ground or of a block body).</summary>
    private void StopAtEdges(GridCollision grid, ref Vector3 velocity, float dt)
    {
        // Look a little further than this frame's step, so fast frames can't slip past.
        var lookahead = Math.Max(dt, 0.05f);
        var probe = new KinematicCollision3D();
        var floorLike = Mathf.Cos(FloorMaxAngle) - 0.01f;
        // Standing there, would something be under the feet? The ground within EdgeProbe, or the
        // flat top of a body (touching only its corner doesn't count).
        bool Supported(Vector3 offset)
        {
            if (grid.Supported(BoxAt(GlobalPosition + offset), EdgeProbe))
                return true;
            if (!TestMove(GlobalTransform.Translated(offset), Vector3.Down * EdgeProbe, probe, maxCollisions: 4))
                return false;
            for (var i = 0; i < probe.GetCollisionCount(); i++)
                if (probe.GetNormal(i).Dot(Vector3.Up) >= floorLike)
                    return true;
            return false;
        }

        var dx = new Vector3(velocity.X * lookahead, 0, 0);
        var dz = new Vector3(0, 0, velocity.Z * lookahead);
        if (velocity.X != 0 && !Supported(dx))
            velocity.X = 0;
        if (velocity.Z != 0 && !Supported(dz))
            velocity.Z = 0;
        if (velocity.X != 0 && velocity.Z != 0 && !Supported(dx + dz))
            velocity.X = velocity.Z = 0;
    }

    public override void _Process(double delta)
    {
        using var frameTimer = FrameTimers.Time("player");
        _actionCooldown = Math.Max(0, _actionCooldown - delta);
        _punchCooldown = Math.Max(0, _punchCooldown - delta);
        _avatar.SetState(GlobalPosition, Yaw, Pitch, Sneaking, smooth: false);
        UpdateTarget();
        var aiming = !InputBlocked && Input.MouseMode == Input.MouseModeEnum.Captured;
        if (HoldingPhysgun || _gunDown)
        {
            UsePhysgun(aiming && HoldingPhysgun, delta);
            return;
        }
        if (aiming && BodyTarget is { } bodyHit && Input.IsMouseButtonPressed(MouseButton.Left))
        {
            BreakPiece(bodyHit, delta);
            return;
        }
        var active = aiming && Target is not null;
        if (active && Input.IsMouseButtonPressed(MouseButton.Left))
        {
            Break(Target!.Value, delta);
            return;
        }
        StopBreaking();
        if (aiming && _actionCooldown <= 0 && Input.IsMouseButtonPressed(MouseButton.Right) &&
            _net.LocalInventory[SelectedSlot] is { IsEmpty: false } held && _world.Content.Item(held.Item).Bucket is { } bucket)
        {
            UseBucket(bucket);
            _actionCooldown = ActionRepeat;
            return;
        }
        if (aiming && Target is null && BodyTarget is { } onBody && _actionCooldown <= 0 && Input.IsMouseButtonPressed(MouseButton.Right))
        {
            PlaceAgainstBody(onBody);
            _actionCooldown = ActionRepeat;
            return;
        }
        if (!active || _actionCooldown > 0 || !Input.IsMouseButtonPressed(MouseButton.Right))
            return;

        // Using a block comes before placing against it; sneak to place onto a workbench instead.
        if (!Sneaking && _net.IsWorkbench(Target!.Value.Block))
        {
            OpenWorkbench?.Invoke(Target.Value.Block);
            _actionCooldown = ActionRepeat;
            return;
        }

        var stack = _net.LocalInventory[SelectedSlot];
        var block = stack.IsEmpty ? -1 : _world.Content.BlockOf(stack.Item);
        var (min, max) = Brush.PlaceBox(Target!.Value, BrushSize);
        if (block >= 0 && Brush.Open(_world, min, max).Count > 0 && !Overlaps(GlobalPosition, min, max))
        {
            // Turned by the face you placed it against and where you're looking (logs lie along it, fronts face you).
            var face = Target.Value.Face;
            var look = -Camera.GlobalBasis.Z;
            var rotation = BlockRotations.ForPlacement(_world.Content.Block((ushort)block).Rotation,
                BlockRotations.Direction(face.X, face.Y, face.Z), new System.Numerics.Vector3(look.X, look.Y, look.Z));
            _net.RequestPlace(Target.Value, SelectedSlot, rotation);
        }
        _actionCooldown = ActionRepeat;
    }

    /// <summary>
    /// The physgun: the left button picks up what's aimed at and carries it until let go (it flies
    /// on); the right button, while carrying, freezes it there. The wheel and E (with the mouse)
    /// move and turn it: see <see cref="_UnhandledInput"/>.
    /// </summary>
    private void UsePhysgun(bool aiming, double delta)
    {
        StopBreaking();
        var left = aiming && Input.IsMouseButtonPressed(MouseButton.Left);
        var right = aiming && Input.IsMouseButtonPressed(MouseButton.Right);
        var eye = Camera.GlobalPosition;
        var aim = -Camera.GlobalBasis.Z;
        if (left && !_gunDown)
        {
            _net.PhysgunGrab(eye, aim);
            _carried = null;
            _carryTurn = Vector2.Zero;
            _gunFroze = false;
        }
        else if (!left && _gunDown)
        {
            if (!_gunFroze)
                _net.PhysgunRelease(freeze: false);
            _gunFroze = false;
        }
        _gunDown = left;
        if (left && !_gunFroze && right && !_gunRightDown && _net.LocalBeam is not null)
        {
            _net.PhysgunRelease(freeze: true);
            _gunFroze = true;
        }
        _gunRightDown = right;
        if (!Carrying || _net.LocalBeam is not { } beam)
            return;
        if (_carried != (beam.Kind, beam.Id))
        {
            _carried = (beam.Kind, beam.Id);
            _carryDistance = beam.Distance;
        }
        _sinceCarrySent += delta;
        if (_sinceCarrySent < CarrySendInterval)
            return;
        _sinceCarrySent = 0;
        _net.PhysgunMove(eye, aim, _carryDistance, _carryTurn);
        _carryTurn = Vector2.Zero;
    }

    /// <summary>
    /// Places the held block onto a block body, against the face aimed at: it joins the body and
    /// moves with it, turned the way it would be on the ground, but in the body's own frame.
    /// </summary>
    private void PlaceAgainstBody(BodyHit hit)
    {
        var stack = _net.LocalInventory[SelectedSlot];
        var block = stack.IsEmpty ? -1 : _world.Content.BlockOf(stack.Item);
        if (block < 0)
            return;
        var cell = hit.Local + hit.Face;
        if (_net.Bodies.CellsIn(hit.Body, cell, cell).Count > 0 || _net.Bodies.CellCenter(hit.Body, cell) is not { } center)
            return;
        var at = Cells.At(center);
        if (Overlaps(GlobalPosition, at, at))
            return;
        var look = hit.Node.GlobalBasis.Inverse() * -Camera.GlobalBasis.Z;
        var rotation = BlockRotations.ForPlacement(_world.Content.Block((ushort)block).Rotation,
            BlockRotations.Direction(hit.Face.X, hit.Face.Y, hit.Face.Z), new System.Numerics.Vector3(look.X, look.Y, look.Z));
        _net.RequestPlaceOnPiece(hit.Body, hit.Local, hit.Face, SelectedSlot, rotation);
    }

    /// <summary>The held tool, if any.</summary>
    private ToolInfo? HeldTool =>
        _net.LocalInventory[SelectedSlot] is { IsEmpty: false } stack ? _world.Content.Item(stack.Item).Tool : null;

    /// <summary>How many cells across the held item breaks and places: one metre for now.</summary>
    private int BrushSize => HeldTool?.Cells ?? Grid.BlockCells;

    /// <summary>
    /// Holding the button: cracks spread over the box aimed at, and when they finish it breaks.
    /// The time depends on what is in the box and the tool held. Creative mode breaks at once.
    /// Aiming somewhere else (the box moves) starts over.
    /// </summary>
    private void Break(VoxelHit aim, double delta)
    {
        var box = Brush.BreakBox(aim, BrushSize);
        if (_net.LocalCreative)
        {
            if (_actionCooldown > 0)
                return;
            _net.RequestBreak(aim, SelectedSlot);
            _actionCooldown = ActionRepeat;
            return;
        }

        if (_breakingBox != box)
        {
            if (_actionCooldown > 0)
                return;
            StopBreaking();
            var seconds = Brush.BreakSeconds(_world.Content, Brush.CellsIn(_world, box.Min, box.Max), HeldTool);
            if (float.IsInfinity(seconds))
                return;
            _breakingBox = box;
            _breakingSeconds = seconds;
            BreakProgress = 0;
            _net.StartBreaking(aim, SelectedSlot);
        }

        BreakProgress += (float)(delta / Math.Max(_breakingSeconds, 1e-3f));
        _net.Cracks?.Show(_net.LocalId, box.Min, box.Max, BreakProgress);
        if (BreakProgress < 1)
            return;
        _net.RequestBreak(aim, SelectedSlot);
        _breakingBox = null;
        BreakProgress = 0;
        _net.Cracks?.Hide(_net.LocalId);
        _actionCooldown = BreakDelay;
    }

    /// <summary>The box of a body's cells the brush takes where a player aims at it, in the body's cells.</summary>
    private (Vector3I Min, Vector3I Max) PieceBox(BodyHit hit)
    {
        var aim = new VoxelHit(new BlockPos(hit.Local.X, hit.Local.Y, hit.Local.Z), new BlockPos(hit.Face.X, hit.Face.Y, hit.Face.Z), hit.Distance,
            new System.Numerics.Vector3(hit.LocalPoint.X, hit.LocalPoint.Y, hit.LocalPoint.Z));
        var (min, max) = Brush.BreakBox(aim, BrushSize);
        return (new Vector3I(min.X, min.Y, min.Z), new Vector3I(max.X, max.Y, max.Z));
    }

    /// <summary>Breaking cells out of a block body: the same as breaking the ground, on something that may move.</summary>
    private void BreakPiece(BodyHit hit, double delta)
    {
        // Every swing also shoves the body a little.
        if (_punchCooldown <= 0)
        {
            _net.PunchBody(hit.Body, hit.Point, -Camera.GlobalTransform.Basis.Z);
            Sounds.PlayAt(this, hit.Point, Sounds.HitLow, 0.9f, 1.1f, -4f);
            _punchCooldown = PunchInterval;
        }
        var (min, max) = PieceBox(hit);
        var seconds = Brush.BreakSeconds(_world.Content, _net.Bodies.CellsIn(hit.Body, min, max), HeldTool);
        if (float.IsInfinity(seconds))
        {
            StopBreaking();
            return;
        }
        if (_net.LocalCreative)
        {
            if (_actionCooldown > 0)
                return;
            _net.RequestBreakPiece(hit.Body, hit.Local, hit.Face, hit.LocalPoint, SelectedSlot);
            _actionCooldown = ActionRepeat;
            return;
        }

        if (_breakingPiece != (hit.Body, min, max))
        {
            if (_actionCooldown > 0)
                return;
            StopBreaking();
            _breakingPiece = (hit.Body, min, max);
            _breakingSeconds = seconds;
            BreakProgress = 0;
            _net.StartBreakingPiece(hit.Body, hit.Local, hit.Face, hit.LocalPoint, SelectedSlot);
        }

        BreakProgress += (float)(delta / Math.Max(_breakingSeconds, 1e-3f));
        _net.Cracks?.ShowOn(_net.LocalId, hit.Node, min, max, BreakProgress);
        if (BreakProgress < 1)
            return;
        _net.RequestBreakPiece(hit.Body, hit.Local, hit.Face, hit.LocalPoint, SelectedSlot);
        _breakingPiece = null;
        BreakProgress = 0;
        _net.Cracks?.Hide(_net.LocalId);
        _actionCooldown = BreakDelay;
    }

    private void StopBreaking()
    {
        if (_breakingPiece is not null)
        {
            _breakingPiece = null;
            BreakProgress = 0;
            _net.Cracks?.Hide(_net.LocalId);
            _net.StopBreaking();
        }
        if (_breakingBox is null)
            return;
        _breakingBox = null;
        BreakProgress = 0;
        _net.Cracks?.Hide(_net.LocalId);
        _net.StopBreaking();
    }

    /// <summary>Middle click: select the looked-at block's item if it is on the hotbar, else fetch it.</summary>
    private void PickBlock()
    {
        if (Target is not { } hit)
            return;
        var item = _world.Content.DropOf(_world.GetBlock(hit.Block));
        var blockItem = _world.Content.Items.TryGet(_world.Content.Blocks.Get(_world.GetBlock(hit.Block)).Id, out var own)
            ? own.RuntimeId
            : item;
        if (blockItem == GameContent.NoItem)
            return;
        var slot = _net.LocalInventory.FindInHotbar(blockItem);
        if (slot >= 0)
            SelectedSlot = slot;
        else
            _net.Act(new InventoryAction(InventoryActionKind.PickBlock, SelectedSlot, blockItem));
    }

    private void UpdateTarget()
    {
        var origin = _head.GlobalPosition; // the eyes, even when the camera is behind in third person
        var forward = -Camera.GlobalTransform.Basis.Z;
        Target = VoxelRaycast.CastMeters(
            new System.Numerics.Vector3(origin.X, origin.Y, origin.Z),
            new System.Numerics.Vector3(forward.X, forward.Y, forward.Z),
            Reach, _world.IsSolid, VoxelRaycast.BranchesOf(_world));

        // Block bodies are not in the grid: a physics ray finds them.
        BodyTarget = null;
        var query = PhysicsRayQueryParameters3D.Create(origin, origin + forward * Reach, BlockBodies.AimMask);
        var result = GetWorld3D().DirectSpaceState.IntersectRay(query);
        if (result.Count > 0)
        {
            var point = result["position"].AsVector3();
            var distance = origin.DistanceTo(point);
            if ((Target is not { } voxel || distance < voxel.Distance) &&
                _net.Bodies.TryResolve(result["collider"].AsGodotObject(), point, result["normal"].AsVector3(), distance, out var bodyHit))
            {
                BodyTarget = bodyHit;
                Target = null;
            }
        }

        _highlight.Visible = Target.HasValue || BodyTarget.HasValue;
        if (BodyTarget is { } aimed)
        {
            // The brush box on the body, turned and moving with it.
            // A single branch cell: hug its beams, not the whole cell.
            var (bmin, bmax) = PieceBox(aimed);
            var box = bmin == bmax && _net.Bodies.TryBranchBounds(aimed.Body, bmin, out var beams)
                ? beams
                : new Aabb((Vector3)bmin * Cells.Size, (Vector3)(bmax - bmin + Vector3I.One) * Cells.Size);
            _highlight.GlobalTransform = aimed.Node.GlobalTransform * new Transform3D(Basis.Identity.Scaled(box.Size), box.Position);
        }
        else if (Target is { } hit)
        {
            // What breaking would take out (placing goes against the face aimed at, as you'd expect).
            var (min, max) = Brush.BreakBox(hit, BrushSize);
            _highlight.GlobalTransform = min == max && Branches.BoundsAt(_targetReader ??= new CellReader(_world, generate: false), min) is { } beams
                ? new Transform3D(Basis.Identity.Scaled(ToGodot(beams.Max - beams.Min)), ToGodot(beams.Min))
                : BoxTransform(min, max);
        }
    }

    private CellReader? _targetReader;

    private static Vector3 ToGodot(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);

    /// <summary>Places a unit outline over a box of cells.</summary>
    private static Transform3D BoxTransform(BlockPos min, BlockPos max) =>
        new(Basis.Identity.Scaled(Cells.Extent(min, max)), Cells.Corner(min));

    /// <summary>Whether a player standing at <paramref name="feet"/> overlaps a box of cells.</summary>
    public static bool Overlaps(Vector3 feet, BlockPos min, BlockPos max)
    {
        var low = Cells.Corner(min);
        var high = Cells.Corner(max) + Vector3.One * Cells.Size;
        return low.X < feet.X + Radius && high.X > feet.X - Radius &&
               low.Z < feet.Z + Radius && high.Z > feet.Z - Radius &&
               low.Y < feet.Y + Height && high.Y > feet.Y;
    }

    /// <summary>A thin wireframe cube (0 to 1) for showing what is targeted.</summary>
    private static ArrayMesh CreateOutlineMesh(Color color)
    {
        const float e = 0.004f;
        Vector3[] corners =
        [
            new(-e, -e, -e), new(1 + e, -e, -e), new(1 + e, -e, 1 + e), new(-e, -e, 1 + e),
            new(-e, 1 + e, -e), new(1 + e, 1 + e, -e), new(1 + e, 1 + e, 1 + e), new(-e, 1 + e, 1 + e),
        ];
        int[] edges = [0, 1, 1, 2, 2, 3, 3, 0, 4, 5, 5, 6, 6, 7, 7, 4, 0, 4, 1, 5, 2, 6, 3, 7];

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = corners;
        arrays[(int)Mesh.ArrayType.Index] = edges;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Lines, arrays);
        mesh.SurfaceSetMaterial(0, new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = color,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        });
        return mesh;
    }
}
