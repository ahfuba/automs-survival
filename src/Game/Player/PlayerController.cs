using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.World;
using Automs.Game.Audio;
using Automs.Game.Net;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Player;

/// <summary>
/// First-person player: walking, sneaking, jumping, sprinting, a debug fly mode, and breaking
/// and placing terrain blocks. Controls are fixed for now; rebindable input comes later.
/// Ctrl starts a sprint that lasts while you keep moving forward; Shift sneaks (slower, eyes
/// lower, and you won't walk off edges), or descends while flying.
/// </summary>
/// <remarks>
/// Edits are requests: they go to the server (or the local server in single-player), which
/// checks and applies them. Placing uses the selected hotbar slot's block item. F5 switches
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
    private const float Gravity = 28f;
    private const float JumpVelocity = 8.4f; // about 1.25 blocks high
    private const float Reach = 5f;
    private const float LookSensitivity = 0.0025f;
    private const double ActionRepeat = 0.22;
    private const double BreakDelay = 0.25; // pause after breaking a block before the next one starts
    private const float ThirdPersonDistance = 4f;

    private readonly VoxelWorld _world;
    private readonly ChunkStreamer _streamer;
    private readonly NetSession _net;
    private readonly Color _color;

    private Node3D _head = null!;
    private MeshInstance3D _highlight = null!;
    private PlayerAvatar _avatar = null!;
    private double _actionCooldown;
    private BlockPos? _breakingPos;
    private ushort _breakingBlock;
    private (int Piece, Vector3I Local)? _breakingPiece;
    private double _punchCooldown;
    private const double PunchInterval = 0.35; // a swing's rhythm while holding the button on a body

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

    public override void _Ready()
    {
        FloorMaxAngle = Mathf.DegToRad(50);
        CollisionMask |= BlockBodies.BodyLayer; // walk on and bump into block bodies
        FloorSnapLength = 0.4f;

        AddChild(new CollisionShape3D
        {
            Shape = new CapsuleShape3D { Radius = Radius, Height = Height },
            Position = new Vector3(0, Height / 2, 0),
        });

        _head = new Node3D { Position = new Vector3(0, EyeHeight, 0) };
        AddChild(_head);
        Camera = new Camera3D { Fov = 75, Near = 0.05f, Far = 1000f };
        _head.AddChild(Camera);

        _highlight = new MeshInstance3D { Mesh = CreateOutlineMesh(), TopLevel = true, Visible = false };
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
        Velocity = Vector3.Zero;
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
                else if (key.Keycode is Key.Bracketleft or Key.Bracketright)
                {
                    var step = key.Keycode == Key.Bracketright ? 0.1f : -0.1f;
                    _streamer.Mesher.Shaping = MathF.Round((_streamer.Mesher.Shaping + step) * 20) / 20;
                    _streamer.RemeshAll();
                    _net.Collision?.RebuildAll();
                }
                else if (key.Keycode >= Key.Key1 && key.Keycode < Key.Key1 + Inventory.HotbarSize)
                    SelectedSlot = (int)(key.Keycode - Key.Key1);
                break;
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        if (!TerrainReady)
        {
            TerrainReady = _net.Collision?.IsReadyAt(GlobalPosition) ?? false;
            return;
        }

        var dt = (float)delta;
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

        var velocity = Velocity;
        if (Flying)
        {
            var speed = Sprinting ? FlySpeed * 4 : FlySpeed;
            var vertical = InputBlocked ? 0 : (Input.IsKeyPressed(Key.Space) ? 1 : 0) - (shift ? 1 : 0);
            velocity = wish * speed + Vector3.Up * vertical * FlySpeed;
        }
        else
        {
            var speed = Sneaking ? SneakSpeed : Sprinting ? SprintSpeed : WalkSpeed;
            var control = IsOnFloor() ? 1f : 0.3f;
            var target = wish * speed;
            velocity.X = Mathf.Lerp(velocity.X, target.X, Mathf.Min(1, 12 * control * dt));
            velocity.Z = Mathf.Lerp(velocity.Z, target.Z, Mathf.Min(1, 12 * control * dt));
            velocity.Y -= Gravity * dt;
            if (IsOnFloor() && !InputBlocked && Input.IsKeyPressed(Key.Space))
                velocity.Y = JumpVelocity;
            else if (Sneaking && IsOnFloor())
                StopAtEdges(ref velocity, dt);
        }

        Velocity = velocity;
        MoveAndSlide();

        var eye = Sneaking ? SneakEyeHeight : EyeHeight;
        _head.Position = _head.Position with { Y = Mathf.Lerp(_head.Position.Y, eye, Mathf.Min(1, 14 * dt)) };
    }

    /// <summary>While sneaking, cancels any horizontal movement that would step off a ledge.</summary>
    private void StopAtEdges(ref Vector3 velocity, float dt)
    {
        // Look a little further than this frame's step, so fast frames can't slip past.
        var lookahead = Math.Max(dt, 0.05f);
        bool Supported(Vector3 offset) => TestMove(GlobalTransform.Translated(offset), Vector3.Down * EdgeProbe);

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
        _actionCooldown = Math.Max(0, _actionCooldown - delta);
        _punchCooldown = Math.Max(0, _punchCooldown - delta);
        _avatar.SetState(GlobalPosition, Yaw, Pitch, Sneaking, smooth: false);
        UpdateTarget();
        var aiming = !InputBlocked && Input.MouseMode == Input.MouseModeEnum.Captured;
        if (aiming && BodyTarget is { } bodyHit && Input.IsMouseButtonPressed(MouseButton.Left))
        {
            BreakPiece(bodyHit, delta);
            return;
        }
        var active = aiming && Target is not null;
        if (active && Input.IsMouseButtonPressed(MouseButton.Left))
        {
            Break(Target!.Value.Block, delta);
            return;
        }
        StopBreaking();
        if (!active || _actionCooldown > 0 || !Input.IsMouseButtonPressed(MouseButton.Right))
            return;

        // Using a block comes before placing against it; sneak to place onto a workbench instead.
        if (!Sneaking && _net.IsWorkbench(Target!.Value.Block))
        {
            OpenWorkbench?.Invoke(Target.Value.Block);
            _actionCooldown = ActionRepeat;
            return;
        }

        var place = Target!.Value.Adjacent;
        var stack = _net.LocalInventory[SelectedSlot];
        if (!stack.IsEmpty && _world.Content.BlockOf(stack.Item) >= 0 && !_world.IsSolid(place) && !OverlapsBody(place))
            _net.RequestPlace(place, SelectedSlot);
        _actionCooldown = ActionRepeat;
    }

    /// <summary>
    /// Holding the button on a block: cracks spread over it, and when they finish it breaks.
    /// Creative mode breaks at once. Moving to another block starts over.
    /// </summary>
    private void Break(BlockPos pos, double delta)
    {
        var id = _world.GetBlock(pos);
        var block = _world.Content.Block(id);
        if (!block.IsBreakable)
        {
            StopBreaking();
            return;
        }
        if (_net.LocalCreative)
        {
            if (_actionCooldown > 0)
                return;
            _net.RequestBreak(pos);
            _actionCooldown = ActionRepeat;
            return;
        }

        if (_breakingPos != pos || _breakingBlock != id)
        {
            if (_actionCooldown > 0)
                return;
            StopBreaking();
            _breakingPos = pos;
            _breakingBlock = id;
            BreakProgress = 0;
            _net.StartBreaking(pos);
        }

        BreakProgress += (float)(delta / Math.Max(block.BreakSeconds, 1e-3f));
        _net.Cracks?.Show(_net.LocalId, pos, BreakProgress);
        if (BreakProgress < 1)
            return;
        _net.RequestBreak(pos);
        _breakingPos = null;
        BreakProgress = 0;
        _net.Cracks?.Hide(_net.LocalId);
        _actionCooldown = BreakDelay;
    }

    /// <summary>Breaking a block out of a block body: the same as breaking a block, on something that may move.</summary>
    private void BreakPiece(BodyHit hit, double delta)
    {
        // Every swing also shoves the body a little.
        if (_punchCooldown <= 0)
        {
            _net.PunchBody(hit.Body, hit.Point, -Camera.GlobalTransform.Basis.Z);
            Sounds.PlayAt(this, hit.Point, Sounds.HitLow, 0.9f, 1.1f, -4f);
            _punchCooldown = PunchInterval;
        }
        var block = _world.Content.Block(hit.Block);
        if (!block.IsBreakable)
        {
            StopBreaking();
            return;
        }
        if (_net.LocalCreative)
        {
            if (_actionCooldown > 0)
                return;
            _net.RequestBreakPiece(hit.Body, hit.Local);
            _actionCooldown = ActionRepeat;
            return;
        }

        if (_breakingPiece != (hit.Body, hit.Local))
        {
            if (_actionCooldown > 0)
                return;
            StopBreaking();
            _breakingPiece = (hit.Body, hit.Local);
            BreakProgress = 0;
            _net.StartBreakingPiece(hit.Body, hit.Local);
        }

        BreakProgress += (float)(delta / Math.Max(block.BreakSeconds, 1e-3f));
        _net.Cracks?.ShowOn(_net.LocalId, hit.Node, hit.Local, BreakProgress);
        if (BreakProgress < 1)
            return;
        _net.RequestBreakPiece(hit.Body, hit.Local);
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
        if (_breakingPos is null)
            return;
        _breakingPos = null;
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
        Target = VoxelRaycast.Cast(
            new System.Numerics.Vector3(origin.X, origin.Y, origin.Z),
            new System.Numerics.Vector3(forward.X, forward.Y, forward.Z),
            Reach, _world.IsSolid);

        // Block bodies are not in the grid: a physics ray finds them.
        BodyTarget = null;
        var query = PhysicsRayQueryParameters3D.Create(origin, origin + forward * Reach, BlockBodies.BodyLayer);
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
            _highlight.GlobalTransform = aimed.BlockTransform;
        else if (Target is { } hit)
            _highlight.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(hit.Block.X, hit.Block.Y, hit.Block.Z));
    }

    private bool OverlapsBody(BlockPos block)
    {
        var p = GlobalPosition;
        return block.X < p.X + Radius && block.X + 1 > p.X - Radius &&
               block.Z < p.Z + Radius && block.Z + 1 > p.Z - Radius &&
               block.Y < p.Y + Height && block.Y + 1 > p.Y;
    }

    /// <summary>A thin dark wireframe cube for showing which block is targeted.</summary>
    private static ArrayMesh CreateOutlineMesh()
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
            AlbedoColor = new Color(0, 0, 0, 0.8f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        });
        return mesh;
    }
}
