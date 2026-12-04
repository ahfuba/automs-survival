using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.World;
using Automs.Core.World.Generation;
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

    public override void _Ready()
    {
        FloorMaxAngle = Mathf.DegToRad(50);
        // Players have a layer of their own that bodies don't collide with, so walking on a body never shoves it.
        CollisionLayer = PhysicsLayers.Players;
        CollisionMask = PhysicsLayers.PlayerMask;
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
                else if (key.Keycode == Key.F7)
                    SaveTreeDesign();
                else if (key.Keycode == Key.F8)
                    GrowTreeDesign();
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

    /// <summary>A short message for the HUD (a design saved, and the like).</summary>
    public event Action<string>? Notice;

    /// <summary>The designs F8 cycles through: those loaded at start, plus any saved since.</summary>
    private List<TreeDesign>? _designs;
    private int _nextDesign;

    /// <summary>F7: saves the tree you're aiming at (built from logs and leaves) as a design.</summary>
    private void SaveTreeDesign()
    {
        if (Target is not { } hit)
        {
            Notice?.Invoke("Aim at a tree to save it as a design.");
            return;
        }
        var design = TreeDesign.Capture(_world, hit.Block, out var problem);
        if (design is null)
        {
            Notice?.Invoke(problem!);
            return;
        }
        try
        {
            var name = TreeDesignFiles.Save(design);
            (_designs ??= [.. _world.Content.TreeDesigns]).Add(design with { Name = name });
            _nextDesign = _designs.Count - 1;
            Notice?.Invoke($"Saved tree design \"{name}\" ({design.Blocks.Count} blocks, grows as {design.Grows})."
                + "\nThe world grows it in new areas from the next start. F8 grows it here now.");
        }
        catch (IOException e)
        {
            Notice?.Invoke($"Couldn't save the design: {e.Message}");
        }
    }

    /// <summary>F8: grows the next saved design where you're aiming, as a natural tree you can fell.</summary>
    private void GrowTreeDesign()
    {
        _designs ??= [.. _world.Content.TreeDesigns];
        if (_designs.Count == 0)
        {
            Notice?.Invoke("No tree designs yet. Build a tree from logs and leaves, aim at it and press F7.");
            return;
        }
        if (!_net.IsAuthority)
        {
            Notice?.Invoke("Only the host can grow tree designs.");
            return;
        }
        if (Target is not { } hit)
        {
            Notice?.Invoke("Aim at the ground where the tree should grow.");
            return;
        }
        var design = _designs[_nextDesign % _designs.Count];
        _nextDesign = (_nextDesign + 1) % _designs.Count;
        var count = _net.GrowDesign(design, hit.Adjacent);
        Notice?.Invoke($"Grew \"{design.Name}\" ({count} blocks). F8 again for the next design.");
    }

    public override void _PhysicsProcess(double delta)
    {
        if (!TerrainReady)
        {
            TerrainReady = _net.Collision?.IsReadyAt(GlobalPosition) ?? false;
            return;
        }

        var dt = (float)delta;
        CheckInsideBody(dt);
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
            var speed = (Sneaking ? SneakSpeed : Sprinting ? SprintSpeed : WalkSpeed) * (InsideBody ? StuckSpeedScale : 1f);
            var control = IsOnFloor() ? 1f : 0.3f;
            var target = wish * speed;
            velocity.X = Mathf.Lerp(velocity.X, target.X, Mathf.Min(1, 12 * control * dt));
            velocity.Z = Mathf.Lerp(velocity.Z, target.Z, Mathf.Min(1, 12 * control * dt));
            velocity.Y -= Gravity * dt;
            if (IsOnFloor() && !InputBlocked && !InsideBody && Input.IsKeyPressed(Key.Space))
                velocity.Y = JumpVelocity;
            else if (Sneaking && IsOnFloor())
                StopAtEdges(ref velocity, dt);
        }

        Velocity = velocity;
        MoveAndSlide();

        var eye = Sneaking ? SneakEyeHeight : EyeHeight;
        _head.Position = _head.Position with { Y = Mathf.Lerp(_head.Position.Y, eye, Mathf.Min(1, 14 * dt)) };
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
        CollisionMask = InsideBody ? PhysicsLayers.Terrain : PhysicsLayers.PlayerMask;

        var eye = new PhysicsPointQueryParameters3D { Position = _head.GlobalPosition, CollisionMask = PhysicsLayers.Bodies };
        var headInside = InsideBody && space.IntersectPoint(eye, 1).Count > 0;
        Suffocation = Mathf.Clamp(Suffocation + (headInside ? SuffocateRate : -2 * SuffocateRate) * dt, 0f, 1f);
    }

    /// <summary>While sneaking, cancels any horizontal movement that would step off a ledge (of the ground or of a block body).</summary>
    private void StopAtEdges(ref Vector3 velocity, float dt)
    {
        // Look a little further than this frame's step, so fast frames can't slip past.
        var lookahead = Math.Max(dt, 0.05f);
        var probe = new KinematicCollision3D();
        var floorLike = Mathf.Cos(FloorMaxAngle) - 0.01f;
        // Standing there, would something be under the feet that you can stand on? Touching only the
        // ledge's corner doesn't count: the round bottom of the body would roll off it and fall.
        bool Supported(Vector3 offset)
        {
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
        var block = stack.IsEmpty ? -1 : _world.Content.BlockOf(stack.Item);
        if (block >= 0 && !_world.IsSolid(place) && !OverlapsBody(place))
        {
            // Turned by the face you placed it against and where you're looking (logs lie along it, fronts face you).
            var face = Target.Value.Face;
            var look = -Camera.GlobalBasis.Z;
            var rotation = BlockRotations.ForPlacement(_world.Content.Block((ushort)block).Rotation,
                BlockRotations.Direction(face.X, face.Y, face.Z), new System.Numerics.Vector3(look.X, look.Y, look.Z));
            _net.RequestPlace(place, SelectedSlot, rotation);
        }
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
