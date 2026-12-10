using System.Text.Json;
using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.Meshing;
using Automs.Core.Saving;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Automs.Game.Audio;
using Automs.Game.Items;
using Automs.Game.Player;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Net;

/// <summary>
/// The connection between players and the world. The server is in charge: it owns the world
/// and its save, checks every edit, and tells everyone what happened. Single-player is a server
/// with nobody else connected, so every feature goes through the same path online and offline.
/// </summary>
/// <remarks>
/// <para>World sync: terrain comes from the seed, so a joining player gets the world settings
/// plus every chunk players have changed, never untouched terrain.</para>
/// <para>Movement is trusted from clients for now (position, view). Server-side movement checks
/// come later; edits and inventory actions are already validated.</para>
/// <para>Inventories live on the server. A client applies its own inventory actions at once
/// (prediction), sends them numbered, and replaces its copy with each snapshot the server sends
/// back, re-applying any actions the server has not answered yet.</para>
/// </remarks>
public partial class NetSession : Node
{
    public const int ProtocolVersion = 23; // 15: the quarter-metre grid; 16: block bodies in cells, falling sand; 17: back to 1 m, grown trees with branch shapes; 18: players push block bodies; 19: impact damage shown as cracks; 20: new terrain, kinds of rock, ores and cave minerals; 21: water and lava; 22: oceans, coasts, rivers and lakes; 23: river networks
    public const int DefaultPort = 24680;
    private const double StateInterval = 0.05; // 20 per second
    private const double AutosaveInterval = 60;
    private const float EditReachSlack = 3f;
    private const double BreakTimeSlack = 0.75; // accept breaks this fraction of the full time in (network jitter)

    public enum Role { Offline, Host, DedicatedServer, Client, Bot }

    private readonly GameContent _content;
    private readonly Dictionary<long, ServerPlayer> _players = [];   // server side
    private readonly Dictionary<long, PlayerAvatar> _avatars = [];   // what this machine draws
    private readonly Dictionary<long, string> _names = [];          // client side
    private readonly Inventory _clientInventory = new();             // client side
    private readonly List<(int Seq, InventoryAction Action)> _pending = [];
    private readonly Inventory _noInventory = new();

    private WorldSave? _save;
    private string _localName = "Player";
    private double _sinceStateSend;
    private double _sinceSave;
    private double _lastSaveAge = double.NaN;
    private double _botTime;
    private int _botStep;
    private int _actionSeq;
    private bool _clientCreative;
    private bool _startCreative;

    public NetSession(GameContent content)
    {
        _content = content;
        Mesher = new VoxelMesher(content);
    }

    public NetSession() : this(null!) { }

    public Role Mode { get; private set; }
    public VoxelWorld? World { get; private set; }
    public bool IsAuthority => Mode is Role.Offline or Role.Host or Role.DedicatedServer;
    public long LocalId => Multiplayer.GetUniqueId();
    public int PlayerCount => IsAuthority ? _players.Count : _names.Count + 1;

    /// <summary>Turns terrain into meshes, for both drawing and collision.</summary>
    public VoxelMesher Mesher { get; }

    /// <summary>Terrain colliders: around every player on a server, around the local player on a client.</summary>
    public TerrainCollision? Collision { get; private set; }

    /// <summary>Where breaking cracks are drawn (set by the game once there is something to draw).</summary>
    public BreakCracks? Cracks { get; set; }

    /// <summary>Items lying in the world.</summary>
    public ItemSync Items { get; private set; } = null!;

    /// <summary>Blocks that came loose and move as bodies: felled trees, fallen pieces of builds.</summary>
    public BlockBodies Bodies { get; private set; } = null!;

    /// <summary>Sand falling straight down and sliding into heaps (see <see cref="FallingSand"/>).</summary>
    public FallingSand Sand { get; private set; } = null!;
    private TreeFelling _felling = null!;
    private GroundSupport _ground = null!;
    private StructureLimits _structure = null!;

    /// <summary>The local player's inventory (the real one on a server, a predicted copy on a client).</summary>
    public Inventory LocalInventory =>
        IsAuthority ? _players.GetValueOrDefault(LocalId)?.Inventory ?? _noInventory : _clientInventory;

    /// <summary>Whether the local player is in creative mode (place without using up, take anything).</summary>
    public bool LocalCreative => IsAuthority ? _players.GetValueOrDefault(LocalId)?.Creative ?? false : _clientCreative;

    /// <summary>Set before starting: the local player begins in creative mode (single-player or host only).</summary>
    public bool StartCreative { set => _startCreative = value; }

    /// <summary>Folder of the world save (servers only). Null runs without saving.</summary>
    public string? SaveDirectory { get; set; }

    /// <summary>Where the local player starts: feet position, yaw and pitch in radians.</summary>
    public (Vector3 Feet, float Yaw, float Pitch) LocalSpawn { get; private set; }

    /// <summary>The player this machine controls, if any. Its state is sent to the server.</summary>
    public PlayerController? LocalPlayer { get; set; }

    /// <summary>Where remote players' avatars are added. Setting it shows everyone already known.</summary>
    public Node3D? AvatarParent
    {
        get => _avatarParent;
        set
        {
            _avatarParent = value;
            foreach (var (id, name) in _names)
                SpawnAvatar(id, name);
        }
    }
    private Node3D? _avatarParent;

    /// <summary>Raised once the world is ready to play: at once on a server, after joining on a client.</summary>
    public event Action<VoxelWorld>? WorldReady;

    /// <summary>Human-readable connection status changes ("Connecting…", "Disconnected").</summary>
    public event Action<string>? StatusChanged;

    public override void _Ready()
    {
        Items = new ItemSync(_content) { Name = "Items" };
        AddChild(Items);
        Items.PlayerCenter = PlayerCenter;
        Bodies = new BlockBodies(_content, Mesher, Items) { Name = "Bodies" };
        AddChild(Bodies);
        Items.Bodies = Bodies;
        Sand = new FallingSand(_content) { Name = "Sand" };
        AddChild(Sand);
        _felling = new TreeFelling(_content);
        _ground = new GroundSupport(_content);
        _structure = new StructureLimits(_content);
    }

    // ── Starting ─────────────────────────────────────────────────────────────

    public void StartOffline(long seed, string name)
    {
        Mode = Role.Offline;
        StartServerWorld(seed, name);
    }

    public Error StartHost(long seed, int port, string name)
    {
        var peer = new ENetMultiplayerPeer();
        var error = peer.CreateServer(port, 32);
        if (error != Error.Ok)
            return error;
        Multiplayer.MultiplayerPeer = peer;
        Mode = Role.Host;
        HookServerEvents();
        StartServerWorld(seed, name);
        GD.Print($"Hosting on port {port}.");
        return Error.Ok;
    }

    public Error StartDedicated(long seed, int port)
    {
        var peer = new ENetMultiplayerPeer();
        var error = peer.CreateServer(port, 128);
        if (error != Error.Ok)
            return error;
        Multiplayer.MultiplayerPeer = peer;
        Mode = Role.DedicatedServer;
        HookServerEvents();
        StartServerWorld(seed, localName: null);
        GD.Print($"Dedicated server listening on port {port}.");
        return Error.Ok;
    }

    public Error StartClient(string address, int port, string name, bool bot = false)
    {
        var peer = new ENetMultiplayerPeer();
        var error = peer.CreateClient(address, port);
        if (error != Error.Ok)
            return error;
        Multiplayer.MultiplayerPeer = peer;
        Mode = bot ? Role.Bot : Role.Client;
        _localName = name;
        Items.Draw = !bot;
        Bodies.Draw = !bot;
        Multiplayer.ConnectedToServer += () =>
        {
            StatusChanged?.Invoke("Connected, joining…");
            RpcId(1, MethodName.Hello, _localName, ProtocolVersion);
        };
        Multiplayer.ConnectionFailed += () => StatusChanged?.Invoke($"Could not connect to {address}:{port}.");
        Multiplayer.ServerDisconnected += () =>
        {
            StatusChanged?.Invoke("Disconnected from server.");
            foreach (var avatar in _avatars.Values)
                avatar.QueueFree();
            _avatars.Clear();
        };
        StatusChanged?.Invoke($"Connecting to {address}:{port}…");
        return Error.Ok;
    }

    private void HookServerEvents()
    {
        Multiplayer.PeerConnected += id => GD.Print($"Peer {id} connected.");
        Multiplayer.PeerDisconnected += RemovePlayer;
    }

    /// <summary>Opens (or creates) the save, builds the world, adds the local player, then announces the world.</summary>
    private void StartServerWorld(long seed, string? localName)
    {
        var settings = new WorldSettings { Seed = seed };
        if (SaveDirectory is not null)
        {
            _save = WorldSave.OpenOrCreate(SaveDirectory, settings, _content);
            settings = _save.Settings;
            GD.Print($"{(_save.IsNew ? "Created" : "Loaded")} world at {SaveDirectory} (seed {settings.Seed}).");
        }
        World = CreateWorld(_content, settings, _save?.Chunks);
        if (_save is not null && _save.GeneratorVersion != TerrainGenerator.Version)
        {
            var from = _save.GeneratorVersion;
            var (kept, dropped) = _save.UpgradeTerrain(World.Generator);
            GD.Print($"World generation changed (rules {from} → {TerrainGenerator.Version}): {kept} saved chunks remade with their player edits, {dropped} untouched ones regenerated.");
        }
        Sand.IsServer = true;
        Sand.TakeOut = cells => SetCellsEverywhere(cells, GameContent.Air) > 0;
        Sand.Started += (id, bottom, cells, fromX, fromZ) =>
        {
            if (Mode is Role.Host or Role.DedicatedServer)
                Rpc(MethodName.SandFalling, id, ToVector(bottom), cells, fromX, fromZ);
        };
        Sand.Landed += LandSand;
        // Sand lands on block bodies and pours off them when they tip.
        Sand.Bodies = Bodies;
        Bodies.Spilled += Sand.Drop;
        Bodies.GroundBroken += BreakGround;
        Sand.Ended += id =>
        {
            if (Mode is Role.Host or Role.DedicatedServer)
                Rpc(MethodName.SandLanded, id);
        };
        Sand.Attach(World);
        StartFluids();
        StartFarEdits();

        // Ground colliders only go around moving block bodies: players and items collide with the
        // ground on the cell grid (GridCollision), without the physics engine.
        Collision = new TerrainCollision(World, Bodies.MovingCenters) { Name = "Collision" };
        AddChild(Collision);
        Items.IsServer = true;
        Items.Networked = Mode is Role.Host or Role.DedicatedServer;
        Items.Draw = Mode != Role.DedicatedServer;
        Items.Players = () => _players.Values.Select(p => (p.Id, p.Feet));
        Items.Give = GiveItem;
        Items.Attach(World);
        Bodies.IsServer = true;
        Bodies.Networked = Items.Networked;
        Bodies.Draw = Items.Draw;
        Bodies.Collision = Collision;
        Bodies.Attach(World);
        if (_save is not null)
        {
            Items.Load(_save.Items);
            Bodies.Load(_save.Bodies);
            Bodies.LoadGroundDamage(_save.GroundDamage);
        }

        if (localName is not null)
        {
            _localName = localName;
            LocalSpawn = SpawnFor(localName);
            AddPlayer(1, localName, LocalSpawn.Feet);
            if (_startCreative)
                _players[1].Creative = true;
        }
        WorldReady?.Invoke(World);
    }

    public static VoxelWorld CreateWorld(GameContent content, WorldSettings settings, IChunkStore? store = null) =>
        new(new WorldTopology(settings), content, new TerrainGenerator(settings, content), store);

    private (Vector3 Feet, float Yaw, float Pitch) SpawnFor(string name)
    {
        if (_save?.FindPlayer(name) is { } record)
            return (new Vector3((float)record.X, (float)record.Y, (float)record.Z), record.Yaw, record.Pitch);
        // The nearest dry land to the world's middle (searched coarsely: oceans are kilometres
        // across), then the nearest column there with room to stand (not inside a tree).
        var generator = World!.Generator;
        bool Dry(int x, int z)
        {
            var surface = generator.SurfaceHeight(x, z);
            return surface > World.Topology.Settings.SeaLevel && generator.FluidAt(x, surface + 1, z).IsEmpty;
        }
        var (cx, cz) = (0, 0);
        for (var ring = 0; ring <= 250 && !Dry(cx, cz); ring++)
        {
            var found = false;
            for (var k = 0; k < Math.Max(1, ring * 8) && !found; k++)
            {
                var angle = k * Math.Tau / Math.Max(1, ring * 8);
                var x = (int)(Math.Cos(angle) * ring * 16);
                var z = (int)(Math.Sin(angle) * ring * 16);
                if (Dry(x, z) && Dry(x + 6, z) && Dry(x - 6, z) && Dry(x, z + 6) && Dry(x, z - 6))
                    (cx, cz, found) = (x, z, true);
            }
            if (found)
                break;
        }
        var headroom = Grid.Cell(PlayerController.Height) + 1;
        for (var r = 0; r <= Grid.Cells(12); r++)
        for (var dz = -r; dz <= r; dz++)
        for (var dx = -r; dx <= r; dx++)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != r)
                continue;
            int x = cx + dx, z = cz + dz;
            var surface = generator.SurfaceHeight(x, z);
            var clear = Dry(x, z);
            for (var y = 1; y <= headroom && clear; y++)
                clear = !World.IsSolid(new BlockPos(x, surface + y, z));
            if (clear)
                return (Cells.Center(new BlockPos(x, surface + 1, z)) with { Y = Grid.Meters(surface + 1) + 0.05f }, 0, 0);
        }
        return (new Vector3(cx + 0.5f, Grid.Meters(generator.SurfaceHeight(cx, cz) + 1) + 0.05f, cz + 0.5f), 0, 0);
    }

    // ── Saving ──────────────────────────────────────────────────────────────

    /// <summary>Writes the world and all player positions. Servers only.</summary>
    public void SaveNow()
    {
        if (_save is null || World is null)
            return;
        foreach (var player in _players.Values)
            RecordPlayer(player);
        _save.Items = Items.ToRecords();
        _save.Bodies = Bodies.ToRecords();
        _save.GroundDamage = Bodies.GroundDamageRecords();
        var count = _save.Save(World);
        _sinceSave = 0;
        _lastSaveAge = 0;
        GD.Print($"Saved world ({count} chunk{(count == 1 ? "" : "s")} written).");

        // A dedicated server has no chunk streamer: drop everything that is safely on disk.
        if (Mode == Role.DedicatedServer)
            foreach (var pos in World.LoadedPositions)
                World.TryUnload(pos);
    }

    private void RecordPlayer(ServerPlayer player)
    {
        if (_save is null)
            return;
        _save.SetPlayer(new PlayerRecord
        {
            Name = player.Name,
            X = player.Feet.X,
            Y = player.Feet.Y,
            Z = player.Feet.Z,
            Yaw = player.Yaw,
            Pitch = player.Pitch,
            Creative = player.Creative,
            Inventory = InventoryCodec.ToRecords(player.Inventory, _content),
            Cursor = StackRecord.From(player.Inventory.Cursor, _content),
        });
    }

    public override void _ExitTree()
    {
        if (IsAuthority)
            SaveNow();
    }

    // ── What the local player does ──────────────────────────────────────────

    /// <summary>
    /// Tells the server (and so other players) that the local player started breaking where they
    /// aim, holding the hotbar slot <paramref name="slot"/> (its tool decides the size).
    /// </summary>
    public void StartBreaking(VoxelHit aim, int slot)
    {
        if (IsAuthority)
            HandleBreakStart(LocalId, aim, slot);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitBreakStart, ToVector(aim.Block), ToVector(aim.Face), ToGodot(aim.Point), slot);
    }

    public void StopBreaking()
    {
        if (IsAuthority)
            HandleBreakStop(LocalId);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitBreakStop);
    }

    /// <summary>Asks to break where the local player aims, once the break time has passed. What comes out drops as material.</summary>
    public void RequestBreak(VoxelHit aim, int slot)
    {
        if (IsAuthority)
            HandleBreak(LocalId, aim, slot);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitBreak, ToVector(aim.Block), ToVector(aim.Face), ToGodot(aim.Point), slot);
    }

    private static Vector3I ToVector(BlockPos p) => new(p.X, p.Y, p.Z);
    private static Vector3 ToGodot(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);

    private static VoxelHit AimOf(Vector3I cell, Vector3I face, Vector3 point) =>
        new(new BlockPos(cell.X, cell.Y, cell.Z), new BlockPos(Math.Sign(face.X), Math.Sign(face.Y), Math.Sign(face.Z)), 0,
            new System.Numerics.Vector3(point.X, point.Y, point.Z));

    /// <summary>
    /// Tells the server the local player started breaking a block body where they aim: cell
    /// <paramref name="local"/>, face <paramref name="face"/> and <paramref name="point"/> (in the
    /// body's cells), with the tool in a hotbar slot. The server works out the same brush box.
    /// </summary>
    public void StartBreakingPiece(int piece, Vector3I local, Vector3I face, Vector3 point, int slot)
    {
        if (IsAuthority)
            HandlePieceBreakStart(LocalId, piece, local, face, point, slot);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitPieceBreakStart, piece, local, face, point, slot);
    }

    /// <summary>A punch on a block body: a small shove at the hit point, the way the player is looking.</summary>
    public void PunchBody(int body, Vector3 point, Vector3 direction)
    {
        if (IsAuthority)
            HandlePunch(LocalId, body, point, direction);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitPunch, body, point, direction);
    }

    /// <summary>Asks to break the brush box out of a block body once its break time has passed.</summary>
    public void RequestBreakPiece(int piece, Vector3I local, Vector3I face, Vector3 point, int slot)
    {
        if (IsAuthority)
            HandlePieceBreak(LocalId, piece, local, face, point, slot);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitPieceBreak, piece, local, face, point, slot);
    }

    /// <summary>
    /// Asks to place the material in a hotbar slot onto a block body, against the face
    /// <paramref name="face"/> of its cell <paramref name="local"/>: the block joins the body.
    /// </summary>
    public void RequestPlaceOnPiece(int piece, Vector3I local, Vector3I face, int slot, byte rotation)
    {
        if (IsAuthority)
            HandlePlaceOnPiece(LocalId, piece, local, face, slot, rotation);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitPlaceOnPiece, piece, local, face, slot, (int)rotation);
    }

    /// <summary>
    /// Asks to place the material in a hotbar slot where the local player aims, turned by
    /// <paramref name="rotation"/> (<see cref="BlockRotations.ForPlacement"/>). Fills the empty
    /// cells of the box and uses that much up, unless in creative.
    /// </summary>
    public void RequestPlace(VoxelHit aim, int hotbarSlot, byte rotation = 0)
    {
        if (IsAuthority)
            HandlePlace(LocalId, aim, hotbarSlot, rotation);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitPlace, ToVector(aim.Block), ToVector(aim.Face), ToGodot(aim.Point), hotbarSlot, (int)rotation);
    }

    /// <summary>Does something to the local inventory: at once here, confirmed by the server.</summary>
    public void Act(InventoryAction action)
    {
        if (IsAuthority)
        {
            HandleAction(LocalId, action);
            return;
        }
        if (!IsConnectedToServer)
            return;
        _actionSeq++;
        _pending.Add((_actionSeq, action));
        _clientInventory.Apply(action, _content, _clientCreative);
        RpcId(1, MethodName.SubmitInventoryAction, _actionSeq, (int)action.Kind, action.Slot, action.Arg, action.Slots ?? []);
    }

    /// <summary>Switches the local player between survival and creative (single-player or host only).</summary>
    public void ToggleCreative()
    {
        if (IsAuthority && _players.TryGetValue(LocalId, out var player))
            player.Creative = !player.Creative;
    }

    private bool IsConnectedToServer =>
        Mode is Role.Client or Role.Bot &&
        Multiplayer.MultiplayerPeer.GetConnectionStatus() == MultiplayerPeer.ConnectionStatus.Connected;

    /// <summary>The middle of a player's body as drawn on this machine.</summary>
    private Vector3? PlayerCenter(long id)
    {
        var up = new Vector3(0, 0.9f, 0);
        if (id == LocalId && LocalPlayer is not null)
            return LocalPlayer.GlobalPosition + up;
        if (_avatars.TryGetValue(id, out var avatar))
            return avatar.GlobalPosition + up;
        return _players.TryGetValue(id, out var player) ? player.Feet + up : null;
    }

    /// <summary>How many of a felled tree's cells leave the world per frame (see <see cref="Fell"/>).</summary>
    private const int FellCellsPerFrame = 3000;

    /// <summary>Work put off to the next frame, to spread a big change over two (see <see cref="Fell"/>).</summary>
    private readonly Queue<Action> _nextFrame = new();

    public override void _Process(double delta)
    {
        using var frameTimer = FrameTimers.Time("net (server+sync)");
        for (var n = _nextFrame.Count; n > 0; n--)
            _nextFrame.Dequeue()();
        if (IsAuthority)
            StepFarEdits();
        if (_save is not null)
        {
            _lastSaveAge += delta;
            _sinceSave += delta;
            if (_sinceSave >= AutosaveInterval)
                SaveNow();
        }

        _sinceStateSend += delta;
        if (_sinceStateSend < StateInterval)
            return;
        _sinceStateSend = 0;

        if (Mode == Role.Bot)
            RunBot(StateInterval);
        else if (LocalPlayer is { TerrainReady: true } player)
            SendLocalState(player.GlobalPosition, player.Yaw, player.Pitch, player.Sneaking, player.Pushing);

        if (IsAuthority && Mode != Role.Offline)
            BroadcastStates();
    }

    private void SendLocalState(Vector3 feet, float yaw, float pitch, bool sneaking = false, Vector3 pushing = default)
    {
        if (IsAuthority)
            UpdatePlayerState(LocalId, feet, yaw, pitch, sneaking, pushing);
        else if (Multiplayer.MultiplayerPeer.GetConnectionStatus() == MultiplayerPeer.ConnectionStatus.Connected)
            RpcId(1, MethodName.SubmitState, feet, yaw, pitch, sneaking, pushing);
    }

    /// <summary>
    /// Debug bot, to test sync: walks a circle in front of spawn, digs two blocks, stands over
    /// the drops to pick them up, places one as a pillar, then throws the other.
    /// </summary>
    private void RunBot(double delta)
    {
        if (World is null)
            return;
        _botTime += delta;
        // Positions in cells; the bot works 1 m at a time like a player.
        int Ground(int x, int z) => World.Generator.SurfaceHeight(x, z);
        VoxelHit Down(int x, int z) => new(new BlockPos(x, Ground(x, z), z), new BlockPos(0, 1, 0), 1f,
            new System.Numerics.Vector3(x + 0.5f, Ground(x, z) + 1, z + 0.5f));
        const int hx = -20, hz = -36; // 5 m west, 9 m north
        Vector3 feet;
        float yaw;
        if (_botTime < 2 || _botTime > 6)
        {
            var angle = (float)_botTime * 0.8f;
            var x = -5f + Mathf.Cos(angle) * 2.5f;
            var z = -9f + Mathf.Sin(angle) * 2.5f;
            feet = new Vector3(x, Grid.Meters(Ground(Grid.Cell(x), Grid.Cell(z)) + 1), z);
            yaw = -angle; // walking along the circle
        }
        else
        {
            feet = new Vector3(-4f, Grid.Meters(Ground(hx + 4, hz) + 1), -8.5f); // standing beside the hole
            yaw = 0;
        }
        SendLocalState(feet, yaw, 0);

        // Breaking takes time: start, wait out the break time, then break.
        if (_botStep == 0 && _botTime > 1.5)
        {
            _botStep = 1;
            StartBreaking(Down(hx, hz), 1);
        }
        else if (_botStep == 1 && _botTime > 2.6)
        {
            _botStep = 2;
            RequestBreak(Down(hx, hz), 1);
            StartBreaking(Down(hx + 4, hz), 1);
        }
        else if (_botStep == 2 && _botTime > 3.7)
        {
            _botStep = 3;
            RequestBreak(Down(hx + 4, hz), 1);
        }
        else if (_botStep == 3 && _botTime > 4.8 && !_clientInventory[0].IsEmpty)
        {
            _botStep = 4;
            RequestPlace(Down(hx + 8, hz), 0);
        }
        else if (_botStep == 4 && _botTime > 7)
        {
            _botStep = 5;
            Act(new InventoryAction(InventoryActionKind.Drop, 0, 0));
        }
    }

    // ── Server side ─────────────────────────────────────────────────────────

    private sealed class ServerPlayer(long id, string name, Vector3 spawn)
    {
        public long Id { get; } = id;
        public string Name { get; } = name;

        /// <summary>Where the player stands; their spawn until the first update arrives.</summary>
        public Vector3 Feet { get; set; } = spawn;
        public float Yaw { get; set; }
        public float Pitch { get; set; }
        public bool HasState { get; set; }
        public bool Sneaking { get; set; }
        public bool Creative { get; set; }
        public Inventory Inventory { get; } = new();

        /// <summary>The box of cells they are breaking and when they started (server clock, seconds).</summary>
        public (BlockPos Min, BlockPos Max)? BreakingBox { get; set; }

        /// <summary>The block body block they are breaking instead, if any (same start time).</summary>
        public (int Piece, Vector3I Min, Vector3I Max)? BreakingPiece { get; set; }

        /// <summary>The workbench whose 3×3 grid they have open, if any.</summary>
        public BlockPos? WorkbenchPos { get; set; }
        public double BreakingSince { get; set; }

        /// <summary>The last inventory action of theirs that was applied, echoed in snapshots.</summary>
        public int LastAction { get; set; }

        /// <summary>How fast they were moving at their last update (from where they were before), and when that came.</summary>
        public Vector3 Velocity { get; set; }
        public double StateAt { get; set; }

        /// <summary>The speed of a fall that just ended (m/s), until it's put into what they landed on; else 0.</summary>
        public float Landing { get; set; }

        /// <summary>Whether they're falling (faster than a landing counts), and from what height.</summary>
        public bool Falling { get; set; }

        public float FallTop { get; set; }

        /// <summary>Where they're trying to walk into the side of a block body (m/s, flat), or zero.</summary>
        public Vector3 Pushing { get; set; }
    }

    // ── Server: players on block bodies ─────────────────────────────────────

    /// <summary>Falls faster than this (m/s) that stop on a body knock it with the player's momentum.</summary>
    private const float LandingSpeed = 3f;

    /// <summary>The hardest landing counted (m/s), so a fall from the sky doesn't fling what it lands on.</summary>
    private const float MaxLandingSpeed = 30f;

    /// <summary>The hardest a player shoves a body they walk into, in newtons: enough to slide a plank or a log, not a stone block.</summary>
    private const float PushForce = 1000f;

    private const float PushSpeedLimit = 6f;

    /// <summary>The gravity bodies fall with, so a player's weight tips them as a block would.</summary>
    private const float BodyGravity = 9.8f * 1.5f;

    public override void _PhysicsProcess(double delta)
    {
        if (IsAuthority && World is not null)
        {
            PressPlayers();
            CheckStrained();
            StepFluids(delta);
            StepCarries();
        }
    }

    /// <summary>Cells changed since the last tick, around which builds are checked against their limits.</summary>
    private readonly HashSet<BlockPos> _strained = [];

    /// <summary>
    /// Builds near cells that changed: any part whose joint can't hold it (a beam reaching out too
    /// far, too much piled on its end) breaks off and falls as a block body. What's left is looked
    /// at again next tick, now lighter.
    /// </summary>
    private void CheckStrained()
    {
        if (_strained.Count == 0)
            return;
        var changed = _strained.ToList();
        _strained.Clear();
        foreach (var piece in _structure.Overloaded(World!, changed))
        {
            GD.Print($"A build gave way: {piece.Count} block(s) broke off at {piece[0].Pos.X},{piece[0].Pos.Y},{piece[0].Pos.Z}.");
            Bodies.Spawn(TakeOut(piece), drops: true);
        }
    }

    /// <summary>
    /// Players are two-way with block bodies, though they move on the grid: standing on one
    /// presses it with their weight (shared over the spots under their feet), landing on one
    /// knocks it with their fall, and walking into the side of one shoves it.
    /// </summary>
    private void PressPlayers()
    {
        Span<Vector2> spots = [Vector2.Zero, new(-1, -1), new(1, -1), new(-1, 1), new(1, 1)];
        var under = new List<(int Id, Vector3 Point)>(5);
        foreach (var player in _players.Values)
        {
            if (!player.HasState)
                continue;
            under.Clear();
            var reach = PlayerController.Radius * 0.8f;
            foreach (var spot in spots)
            {
                var at = player.Feet + new Vector3(spot.X * reach, 0, spot.Y * reach);
                if (Bodies.Ray(at + Vector3.Up * 0.3f, at + Vector3.Down * 0.12f) is { } hit && hit.Normal.Y > 0.5f)
                    under.Add((hit.Id, hit.Point));
            }
            if (under.Count > 0)
            {
                var share = Core.Physics.Weights.Player * BodyGravity / under.Count;
                foreach (var (id, point) in under)
                    Bodies.Press(id, point, Vector3.Down * share);
                if (player.Landing > 0)
                    Bodies.Strike(under[0].Id, under[0].Point, Vector3.Down * (Core.Physics.Weights.Player * player.Landing));
            }
            // A landing waits a moment for the feet to be found on something (the state and the
            // physics tick don't line up exactly), then is dropped.
            if (player.Landing > 0 && (under.Count > 0 || Now - player.StateAt > 0.2))
                player.Landing = 0;

            if (player.Pushing.LengthSquared() > 0.01f)
            {
                var along = player.Pushing.Normalized();
                var waist = player.Feet + Vector3.Up * 0.8f;
                if (Bodies.Ray(waist, waist + along * (PlayerController.Radius + 0.3f)) is { } side)
                {
                    // Less the faster the body already moves away (it gets no faster than the player walks).
                    var wanted = player.Pushing.Length();
                    var moving = Bodies.VelocityAt(side.Id, side.Point).Dot(along);
                    var force = PushForce * Mathf.Clamp((wanted - moving) / wanted, 0f, 1f);
                    if (force > 0)
                        Bodies.Press(side.Id, side.Point, along * force);
                }
            }
        }
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void Hello(string name, int protocol)
    {
        if (!IsAuthority || World is null)
            return;
        var peer = Multiplayer.GetRemoteSenderId();
        var enet = (ENetMultiplayerPeer)Multiplayer.MultiplayerPeer;
        if (protocol != ProtocolVersion)
        {
            GD.Print($"Peer {peer} uses protocol {protocol}, expected {ProtocolVersion}; disconnecting.");
            enet.DisconnectPeer(peer);
            return;
        }

        name = name.Trim();
        if (name.Length == 0)
            name = $"Player{peer}";
        name = name[..Math.Min(name.Length, 24)];
        if (_players.Values.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            GD.Print($"Peer {peer} tried to join as {name}, who is already playing; disconnecting.");
            RpcId(peer, MethodName.Refused, $"Someone named {name} is already playing. Pick another name.");
            enet.DisconnectPeer(peer);
            return;
        }

        var spawn = SpawnFor(name);
        var settings = JsonSerializer.Serialize(World.Topology.Settings);
        RpcId(peer, MethodName.Welcome, settings, ContentNames(), spawn.Feet, spawn.Yaw, spawn.Pitch);

        // Every chunk players have changed, from memory and from the save.
        var sent = new HashSet<ChunkPos>();
        foreach (var chunk in World.ModifiedChunks())
            if (sent.Add(chunk.Pos))
                SendChunk(peer, chunk);
        foreach (var pos in _save?.Chunks.AllSavedChunks() ?? [])
            if (sent.Add(pos))
                SendChunk(peer, World.GetOrGenerate(pos));

        Items.SendAllTo(peer);
        Bodies.SendAllTo(peer);
        SendBeamsTo(peer);
        SendFarEditsTo(peer);

        foreach (var other in _players.Values)
            RpcId(peer, MethodName.PlayerJoined, other.Id, other.Name);
        AddPlayer(peer, name, spawn.Feet);
        SendInventory(peer);
        RpcId(peer, MethodName.JoinComplete);
    }

    /// <summary>Every block and item name in registry order. Both sides must match exactly.</summary>
    private string[] ContentNames() =>
        _content.Blocks.Select(e => "block " + e.Id).Concat(_content.Items.Select(e => "item " + e.Id))
            .Concat(_content.Fluids.Select(e => "fluid " + e.Id)).ToArray();

    private void SendChunk(long peer, Chunk chunk) =>
        RpcId(peer, MethodName.ChunkData, chunk.Pos.X, chunk.Pos.Y, chunk.Pos.Z, ChunkCodec.Encode(chunk, _content));

    private void AddPlayer(long id, string name, Vector3 spawn)
    {
        var player = new ServerPlayer(id, name, spawn);
        if (_save?.FindPlayer(name) is { } record)
        {
            InventoryCodec.FromRecords(player.Inventory, record.Inventory, record.Cursor, _content);
            player.Creative = record.Creative;
        }
        _players[id] = player;
        GD.Print($"{name} joined (id {id}).");
        if (Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.PlayerJoined, id, name);
        if (Mode == Role.Host && id != LocalId)
            SpawnAvatar(id, name);
    }

    private void RemovePlayer(long id)
    {
        Drop(id, freeze: false);
        if (!_players.Remove(id, out var player))
            return;
        HandleActionFor(player, new InventoryAction(InventoryActionKind.CloseCrafting)); // nothing left in a grid
        RecordPlayer(player);
        GD.Print($"{player.Name} left.");
        Rpc(MethodName.PlayerLeft, id);
        DespawnAvatar(id);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void SubmitState(Vector3 feet, float yaw, float pitch, bool sneaking, Vector3 pushing)
    {
        if (IsAuthority)
            UpdatePlayerState(Multiplayer.GetRemoteSenderId(), feet, yaw, pitch, sneaking, pushing);
    }

    private void UpdatePlayerState(long id, Vector3 feet, float yaw, float pitch, bool sneaking, Vector3 pushing)
    {
        if (!_players.TryGetValue(id, out var player))
            return;
        // How fast they move, from where they were: a fall that just stopped is a landing.
        var now = Now;
        if (player.HasState && now > player.StateAt)
        {
            var velocity = (feet - player.Feet) / (float)(now - player.StateAt);
            // A landing's speed comes from how far they fell, not from these samples' timing
            // (which jitters with the network): the top of the fall to where it stopped.
            if (velocity.Length() > MaxLandingSpeed * 2)
                player.Falling = false; // moved, not fell (a teleport, a respawn)
            else if (velocity.Y < -LandingSpeed)
                player.Falling = true;
            else if (velocity.Y > -0.5f)
            {
                var drop = player.FallTop - feet.Y;
                if (player.Falling && drop > 0)
                    player.Landing = Mathf.Min(Mathf.Sqrt(2 * PlayerController.Gravity * drop), MaxLandingSpeed);
                player.Falling = false;
            }
            if (!player.Falling)
                player.FallTop = feet.Y;
            player.Velocity = velocity;
        }
        player.StateAt = now;
        // A push can't be faster than sprinting (a client could claim anything).
        pushing.Y = 0;
        player.Pushing = pushing.LimitLength(PushSpeedLimit);
        player.Feet = feet;
        player.Yaw = yaw;
        player.Pitch = pitch;
        player.Sneaking = sneaking;
        player.HasState = true;
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitBreak(Vector3I cell, Vector3I face, Vector3 point, int slot)
    {
        if (IsAuthority)
            HandleBreak(Multiplayer.GetRemoteSenderId(), AimOf(cell, face, point), slot);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitPlace(Vector3I cell, Vector3I face, Vector3 point, int slot, int rotation)
    {
        if (IsAuthority)
            HandlePlace(Multiplayer.GetRemoteSenderId(), AimOf(cell, face, point), slot, (byte)Math.Clamp(rotation, 0, 255));
    }

    /// <summary>Checks that a player may touch a cell: inside the world and within reach (with slack for delay).</summary>
    private bool CanReach(ServerPlayer player, BlockPos pos)
    {
        if (World is null || !World.Topology.Contains(pos))
            return false;
        if (!player.HasState)
            return true;
        var eye = player.Feet + new Vector3(0, 1.62f, 0);
        return eye.DistanceTo(Cells.Center(pos)) <= PlayerController.Reach + EditReachSlack;
    }

    /// <summary>The tool in a player's hotbar slot, if it holds one.</summary>
    private ToolInfo? ToolIn(ServerPlayer player, int slot) =>
        (uint)slot < Inventory.HotbarSize && player.Inventory[slot] is { IsEmpty: false } stack ? _content.Item(stack.Item).Tool : null;

    /// <summary>How many cells across a player works with the hotbar slot (1 m for every tool for now).</summary>
    private int BrushSize(ServerPlayer player, int slot) => ToolIn(player, slot)?.Cells ?? Grid.BlockCells;

    private void HandleBreak(long sender, VoxelHit aim, int slot)
    {
        if (World is null || !_players.TryGetValue(sender, out var player) || !CanReach(player, aim.Block))
            return;
        var box = Brush.BreakBox(aim, BrushSize(player, slot));
        var cells = Brush.Breakable(World, box.Min, box.Max);
        if (cells.Count == 0)
            return;
        if (!player.Creative)
        {
            // Breaking takes time: the player must have started on this box long enough ago.
            var elapsed = Now - player.BreakingSince;
            var seconds = Brush.BreakSeconds(_content, Brush.CellsIn(World, box.Min, box.Max), ToolIn(player, slot));
            if (player.BreakingBox != box || elapsed < seconds * BreakTimeSlack)
                return;
        }
        HandleBreakStop(sender);
        var shaped = cells.Select(c => (c.Id, World.GetShape(c.Pos))).ToList();
        SetCellsEverywhere(cells.Select(c => c.Pos).ToList(), GameContent.Air);
        if (!player.Creative)
            foreach (var (item, count) in Brush.Drops(_content, shaped))
                Items.DropFromBox(box.Min, box.Max, new ItemStack(item, count));
        AfterRemoved(cells, player.HasState ? player.Feet : null, drops: !player.Creative);
    }

    /// <summary>
    /// After cells are removed: whatever lost its footing comes out of the world as block bodies.
    /// A cut tree tips away from the player who cut it; anything else left floating (a beam
    /// without its post, undercut rock) just drops.
    /// </summary>
    public void AfterRemoved(List<(BlockPos Pos, ushort Id)> removed, Vector3? cutter, bool drops)
    {
        if (!FallingBlocks || removed.Count == 0)
            return;
        // What falls with it (a felled tree) is worked out, read and meshed in the background:
        // a big oak is tens of thousands of cells, which froze the game for a moment. It comes
        // down a frame or two later.
        var world = World!;
        var cut = removed.Select(r => r.Pos).ToList();
        Workers.Run(() =>
        {
            var tree = _felling.Detached(world, removed);
            if (tree.Count == 0)
                return null;
            var cells = tree.Select(b => (b.Pos, b.Id, world.IsWorked(b.Pos), world.GetRotation(b.Pos), world.GetShape(b.Pos))).ToList();
            return new Felled(cells, Bodies.Prepare(cells));
        }).ContinueWith(t =>
        {
            if (t.IsFaulted)
                GD.PushError($"Working out a felled tree failed: {t.Exception}");
            else if (t.Result is { } felled)
                Callable.From(() => Fell(world, felled, cut, cutter, drops)).CallDeferred();
        });
        foreach (var group in _ground.Floating(World!, removed.Select(r => r.Pos).ToList()))
            Bodies.Spawn(TakeOut(group), drops);
    }

    /// <summary>
    /// World cells knocked out by a body landing hard on them: they come out as if mined (each
    /// dropping its item), and whatever they held up comes loose.
    /// </summary>
    private void BreakGround(List<(BlockPos Pos, ushort Id)> broken)
    {
        if (World is null)
            return;
        var still = broken.Where(b => World.GetBlock(b.Pos) == b.Id).ToList();
        if (still.Count == 0)
            return;
        var shaped = still.Select(c => (c.Pos, c.Id, Shape: World.GetShape(c.Pos))).ToList();
        SetCellsEverywhere(still.Select(c => c.Pos).ToList(), GameContent.Air);
        foreach (var (pos, id, shape) in shaped)
            foreach (var (item, count) in Brush.Drops(_content, [(id, shape)]))
                Items.DropFromBox(pos, pos, new ItemStack(item, count));
        AfterRemoved(still, null, drops: true);
    }

    /// <summary>A felled tree worked out in the background (see <see cref="AfterRemoved"/>).</summary>
    private sealed record Felled(List<(BlockPos Pos, ushort Id, bool Worked, byte Rotation, byte Shape)> Cells, BlockBodies.PreparedBody Prepared);

    /// <summary>
    /// Takes a felled tree out of the world and starts it falling away from the cutter, once it
    /// has been worked out. Only cells still as they were come along (it may have been chopped
    /// again meanwhile; then the second result finds nothing left).
    /// </summary>
    private void Fell(VoxelWorld world, Felled felled, List<BlockPos> cut, Vector3? cutter, bool drops)
    {
        if (World != world)
            return;
        var still = felled.Cells.Where(c => world.GetBlock(c.Pos) == c.Id).ToList();
        if (still.Count == 0)
            return;
        // Spread over frames, so no one frame pays for it all: the body first (held still, looking
        // just like the cells it is made of), then the cells leave the world a few chunks a frame,
        // then it is let go. (A big oak is sixteen thousand cells in a dozen and a half chunks.)
        var id = Bodies.Spawn(still, drops, still.Count == felled.Cells.Count ? felled.Prepared : null, held: true);
        var chunks = still.GroupBy(c => world.Topology.ChunkOf(c.Pos)).Select(g => g.Select(c => c.Pos).ToList()).ToList();
        var next = 0;
        void TakeOut()
        {
            if (World != world)
                return;
            var batch = new List<BlockPos>();
            while (next < chunks.Count && (batch.Count == 0 || batch.Count + chunks[next].Count <= FellCellsPerFrame))
                batch.AddRange(chunks[next++]);
            SetCellsEverywhere(batch, GameContent.Air);
            if (next < chunks.Count)
                _nextFrame.Enqueue(TakeOut);
            else
                Bodies.Release(id);
        }
        _nextFrame.Enqueue(TakeOut);
        var center = Cells.Center(new BlockPos(cut.Min(p => p.X), cut.Min(p => p.Y), cut.Min(p => p.Z)), new BlockPos(cut.Max(p => p.X), cut.Max(p => p.Y), cut.Max(p => p.Z)));
        var away = cutter is { } feet ? center - feet : new Vector3(Random.Shared.NextSingle() - 0.5f, 0, Random.Shared.NextSingle() - 0.5f);
        away = new Vector3(away.X, 0, away.Z);
        away = away.LengthSquared() < 1e-4f ? Vector3.Forward : away.Normalized();
        var logs = still.Where(b => _felling.IsLog(b.Id)).Select(b => b.Pos).DefaultIfEmpty(still[0].Pos).ToList();
        var low = logs.Min(p => p.Y);
        var bottom = logs.Where(p => p.Y == low).ToList();
        var pivot = new Vector3((float)bottom.Average(p => p.X) + 0.5f, low, (float)bottom.Average(p => p.Z) + 0.5f) * Cells.Size;
        Bodies.Tip(id, Vector3.Up.Cross(away) * TreeTipSpeed, pivot);
    }

    /// <summary>
    /// Whether blocks that lose their footing fall as physics bodies (felled trees, undercut
    /// builds and rock). On by default; <c>--no-falling-blocks</c> turns it off.
    /// </summary>
    public bool FallingBlocks { get; set; } = true;

    private const float TreeTipSpeed = 0.8f; // radians per second, the nudge that starts a felled tree's fall (enough that it still topples after dropping onto its stump)

    /// <summary>Removes cells from the world (for everyone), noting which were player-placed.</summary>
    private List<(BlockPos, ushort, bool, byte, byte)> TakeOut(List<(BlockPos Pos, ushort Id)> cells)
    {
        var taken = cells.Select(b => (b.Pos, b.Id, World!.IsWorked(b.Pos), World.GetRotation(b.Pos), World.GetShape(b.Pos))).ToList();
        SetCellsEverywhere(cells.Select(b => b.Pos).ToList(), GameContent.Air);
        return taken;
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitBreakStart(Vector3I cell, Vector3I face, Vector3 point, int slot)
    {
        if (IsAuthority)
            HandleBreakStart(Multiplayer.GetRemoteSenderId(), AimOf(cell, face, point), slot);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitBreakStop()
    {
        if (IsAuthority)
            HandleBreakStop(Multiplayer.GetRemoteSenderId());
    }

    private static double Now => Time.GetTicksMsec() / 1000.0;

    private void HandleBreakStart(long id, VoxelHit aim, int slot)
    {
        if (World is null || !_players.TryGetValue(id, out var player) || !CanReach(player, aim.Block))
            return;
        var box = Brush.BreakBox(aim, BrushSize(player, slot));
        player.BreakingBox = box;
        player.BreakingPiece = null;
        player.BreakingSince = Now;
        var seconds = Brush.BreakSeconds(_content, Brush.CellsIn(World, box.Min, box.Max), ToolIn(player, slot));
        if (float.IsInfinity(seconds))
            return;
        if (Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.BreakingStarted, id, ToVector(box.Min), ToVector(box.Max), seconds);
        if (id != LocalId)
            Cracks?.ShowTimed(id, box.Min, box.Max, seconds);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitPieceBreakStart(int piece, Vector3I local, Vector3I face, Vector3 point, int slot)
    {
        if (IsAuthority)
            HandlePieceBreakStart(Multiplayer.GetRemoteSenderId(), piece, local, face, point, slot);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitPieceBreak(int piece, Vector3I local, Vector3I face, Vector3 point, int slot)
    {
        if (IsAuthority)
            HandlePieceBreak(Multiplayer.GetRemoteSenderId(), piece, local, face, point, slot);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitPunch(int body, Vector3 point, Vector3 direction)
    {
        if (IsAuthority)
            HandlePunch(Multiplayer.GetRemoteSenderId(), body, point, direction);
    }

    /// <summary>How hard a punch shoves a block body (kg·m/s): a lone 60 kg block gets about 1 m/s.</summary>
    private const float PunchImpulse = 60f;

    private void HandlePunch(long id, int body, Vector3 point, Vector3 direction)
    {
        if (!_players.TryGetValue(id, out var player) || direction.LengthSquared() < 1e-6f)
            return;
        if (player.HasState && (player.Feet + new Vector3(0, 1.62f, 0)).DistanceTo(point) > 5f + EditReachSlack)
            return;
        Bodies.Push(body, point, direction.Normalized() * PunchImpulse);
    }

    /// <summary>Whether a player can reach a cell of a block body.</summary>
    private bool CanReachPiece(ServerPlayer player, int piece, Vector3I local)
    {
        if (Bodies.BlockCenter(piece, local) is not { } center)
            return false;
        if (!player.HasState)
            return true;
        return (player.Feet + new Vector3(0, 1.62f, 0)).DistanceTo(center) <= 5f + EditReachSlack;
    }

    /// <summary>The box of a body's cells a player's brush takes, aimed at <paramref name="local"/> (as on the ground).</summary>
    private (Vector3I Min, Vector3I Max) PieceBox(ServerPlayer player, Vector3I local, Vector3I face, Vector3 point, int slot)
    {
        var (min, max) = Brush.BreakBox(AimOf(local, face, point), BrushSize(player, slot));
        return (ToVector(min), ToVector(max));
    }

    private void HandlePieceBreakStart(long id, int piece, Vector3I local, Vector3I face, Vector3 point, int slot)
    {
        if (!_players.TryGetValue(id, out var player) || !CanReachPiece(player, piece, local))
            return;
        var (min, max) = PieceBox(player, local, face, point, slot);
        player.BreakingBox = null;
        player.BreakingPiece = (piece, min, max);
        player.BreakingSince = Now;
    }

    private void HandlePieceBreak(long sender, int piece, Vector3I local, Vector3I face, Vector3 point, int slot)
    {
        if (!_players.TryGetValue(sender, out var player) || !CanReachPiece(player, piece, local))
            return;
        var (min, max) = PieceBox(player, local, face, point, slot);
        var seconds = Brush.BreakSeconds(_content, Bodies.CellsIn(piece, min, max), ToolIn(player, slot));
        if (float.IsInfinity(seconds))
            return; // nothing breakable there
        if (!player.Creative && (player.BreakingPiece != (piece, min, max) || Now - player.BreakingSince < seconds * BreakTimeSlack))
            return;
        player.BreakingPiece = null;
        Bodies.Chop(piece, min, max, drops: !player.Creative);
    }

    private void HandleBreakStop(long id)
    {
        if (_players.TryGetValue(id, out var stopping))
            stopping.BreakingPiece = null;
        if (!_players.TryGetValue(id, out var player) || player.BreakingBox is null)
            return;
        player.BreakingBox = null;
        if (Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.BreakingStopped, id);
        if (id != LocalId)
            Cracks?.Hide(id);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitPlaceOnPiece(int piece, Vector3I local, Vector3I face, int slot, int rotation)
    {
        if (IsAuthority)
            HandlePlaceOnPiece(Multiplayer.GetRemoteSenderId(), piece, local, face, slot, (byte)Math.Clamp(rotation, 0, 255));
    }

    private void HandlePlaceOnPiece(long sender, int piece, Vector3I local, Vector3I face, int slot, byte rotation)
    {
        if (!_players.TryGetValue(sender, out var player) || (uint)slot >= Inventory.HotbarSize ||
            Math.Abs(face.X) + Math.Abs(face.Y) + Math.Abs(face.Z) != 1 || !CanReachPiece(player, piece, local))
            return;
        var stack = player.Inventory[slot];
        var block = stack.IsEmpty ? -1 : _content.BlockOf(stack.Item);
        if (block < 0)
        {
            SendInventory(sender); // the client thought it had something; correct it
            return;
        }
        if (!_content.IsSolid((ushort)block))
            return;
        var cell = local + face;
        if (Bodies.CellCenter(piece, cell) is not { } center)
            return;
        var at = Cells.At(center);
        if (OverlapsAnyPlayer(at, at) || !Bodies.AddBlock(piece, cell, (ushort)block, rotation))
            return;
        if (!player.Creative)
        {
            player.Inventory.Take(slot, 1);
            SendInventory(sender);
        }
    }

    private void HandlePlace(long sender, VoxelHit aim, int slot, byte rotation)
    {
        if (World is null || !_players.TryGetValue(sender, out var player) || !CanReach(player, aim.Adjacent) ||
            (uint)slot >= Inventory.HotbarSize)
            return;
        var stack = player.Inventory[slot];
        var block = stack.IsEmpty ? -1 : _content.BlockOf(stack.Item);
        if (block < 0)
        {
            SendInventory(sender); // the client thought it had something; correct it
            return;
        }
        var newId = (ushort)block;
        var box = Brush.PlaceBox(aim, BrushSize(player, slot));
        if (!_content.IsSolid(newId) || OverlapsAnyPlayer(box.Min, box.Max) || Bodies.Occupies(box.Min, box.Max))
            return;
        // Fills the empty cells, lowest first, as far as the material lasts.
        var open = Brush.Open(World, box.Min, box.Max);
        if (!player.Creative)
            open = open.Take(stack.Count).ToList();
        if (open.Count == 0)
            return;
        var placed = SetCellsEverywhere(open, newId, rotation);
        if (!player.Creative && placed > 0)
        {
            player.Inventory.Take(slot, placed);
            SendInventory(sender);
        }
    }

    /// <summary>Sets cells (for everyone), with one message to clients. Returns how many changed.</summary>
    public int SetCellsEverywhere(List<BlockPos> cells, ushort id, byte rotation = 0, bool worked = true, byte shape = 0)
    {
        if (World is null || cells.Count == 0)
            return 0;
        var reader = new CellReader(World);
        var before = new List<(BlockPos Pos, ushort Old)>(cells.Count);
        foreach (var p in cells)
            before.Add((p, reader.Get(p)));
        var written = World.SetCells(cells, id, worked, rotation, shape);
        if (written.Count == 0)
            return 0;
        if (IsAuthority && FallingBlocks)
            _strained.UnionWith(written); // builds there are checked against their limits next tick
        CellsSound(before.Where(c => c.Old != id).Select(c => (c.Pos, c.Old, id)));
        BroadcastRegion(written);
        return written.Count;
    }

    /// <summary>Sends the box around changed cells to clients, in pieces small enough for one message each.</summary>
    private void BroadcastRegion(IReadOnlyCollection<BlockPos> changed)
    {
        if (Mode is not (Role.Host or Role.DedicatedServer) || changed.Count == 0 || Multiplayer.GetPeers().Length == 0)
            return; // (nobody to send to: clients joining later get whole chunks)
        // Group by chunk, so a felled tree's long thin shape doesn't become one huge box.
        foreach (var group in changed.GroupBy(p => World!.Topology.ChunkOf(p)))
        {
            BlockPos min = new(int.MaxValue, int.MaxValue, int.MaxValue), max = new(int.MinValue, int.MinValue, int.MinValue);
            foreach (var p in group)
            {
                min = new BlockPos(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
                max = new BlockPos(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
            }
            Rpc(MethodName.RegionData, ToVector(min), ToVector(max), RegionCodec.Encode(World!, min, max));
        }
    }

    /// <summary>Server: a cell of falling sand reached the ground. Puts it back for everyone, or drops it if there was no room.</summary>
    private void LandSand(BlockPos rest, ushort id)
    {
        if (LooseSoil.Land(World!, rest, id) is { } landed)
        {
            BroadcastRegion([landed]);
            return;
        }
        foreach (var (item, count) in Brush.Drops(_content, [id]))
            Items.DropFromBox(rest, rest, new ItemStack(item, count));
    }

    /// <summary>Client: draw a fall the server started.</summary>
    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SandFalling(int id, Vector3I bottom, int[] cells, int fromX, int fromZ)
    {
        if (World is not null && cells.All(c => (uint)c < _content.Blocks.Count))
            Sand.Show(id, new BlockPos(bottom.X, bottom.Y, bottom.Z), cells, fromX, fromZ);
    }

    /// <summary>Client: a fall is over; its cells arrive as a region edit.</summary>
    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SandLanded(int id) => Sand.Remove(id);

    /// <summary>Client: the cells of a box after an edit on the server.</summary>
    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void RegionData(Vector3I min, Vector3I max, byte[] data)
    {
        if (World is null)
            return;
        var changed = RegionCodec.Apply(World, new BlockPos(min.X, min.Y, min.Z), new BlockPos(max.X, max.Y, max.Z), data);
        CellsSound(changed);
    }

    /// <summary>
    /// Grows a tree (<see cref="TreeGrowth"/>) with its trunk's foot at the cell <paramref name="at"/>,
    /// as a natural tree (it can be felled). Fills only air, and wood replaces leaves. Server only;
    /// returns how many cells it placed.
    /// </summary>
    public int GrowTree(TreeSpecies species, ulong seed, BlockPos at)
    {
        if (!IsAuthority || World is null)
            return 0;
        var world = World;
        // Roots only run along solid, level ground.
        int GroundAt(int dx, int dz) => world.IsSolid(at.Offset(dx, -1, dz)) && !world.IsSolid(at.Offset(dx, 0, dz)) ? -1 : -2;
        var placed = new List<BlockPos>();
        foreach (var cell in TreeGrowth.Grow(_content, species, seed, GroundAt).OrderBy(c => _felling.IsLog(c.Id) ? 1 : 0))
        {
            var pos = at.Offset(cell.X, cell.Y, cell.Z);
            var existing = World.GetBlock(pos);
            if (existing != GameContent.Air && !(_felling.IsLog(cell.Id) && _felling.IsLeaves(existing)))
                continue; // only into air; wood may take a leaf's place
            if (World.Write(pos, cell.Id, worked: false, rotation: cell.Rotation, shape: cell.Shape))
                placed.Add(pos);
        }
        World.RaiseFor(placed);
        BroadcastRegion(placed);
        return placed.Count;
    }

    // ── Server: inventories ─────────────────────────────────────────────────

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitInventoryAction(int seq, int kind, int slot, int arg, int[] slots)
    {
        if (!IsAuthority)
            return;
        var sender = Multiplayer.GetRemoteSenderId();
        if (!_players.TryGetValue(sender, out var player))
            return;
        player.LastAction = seq;
        if (Enum.IsDefined((InventoryActionKind)kind) && slots.Length <= Inventory.Size)
            HandleAction(sender, new InventoryAction((InventoryActionKind)kind, slot, arg, slots));
        SendInventory(sender); // always answer, so the client can drop the pending action
    }

    private void HandleAction(long id, InventoryAction action)
    {
        if (!_players.TryGetValue(id, out var player))
            return;
        // The 3×3 grid needs a workbench within reach, both when opening and when crafting.
        if (action.Kind == InventoryActionKind.OpenCrafting && action.Arg == 3)
        {
            if (action.Slots is [var x, var y, var z] && IsWorkbenchFor(player, new BlockPos(x, y, z)))
                player.WorkbenchPos = new BlockPos(x, y, z);
            else
                action = action with { Arg = 2 };
        }
        else if (player.Inventory.CraftSize == 3 && action.Slot == Inventory.ResultSlot &&
                 (player.WorkbenchPos is not { } bench || !IsWorkbenchFor(player, bench)))
            action = new InventoryAction(InventoryActionKind.CloseCrafting);

        HandleActionFor(player, action);
    }

    private void HandleActionFor(ServerPlayer player, InventoryAction action)
    {
        var drops = new List<ItemStack>();
        player.Inventory.Apply(action, _content, player.Creative, drops);
        foreach (var stack in drops)
            Items.Throw(player.Feet, player.Yaw, player.Pitch, stack);
    }

    /// <summary>Whether a block is a workbench the player can reach.</summary>
    private bool IsWorkbenchFor(ServerPlayer player, BlockPos pos) =>
        World is not null && CanReach(player, pos) && IsWorkbench(pos);

    public bool IsWorkbench(BlockPos pos) =>
        World is not null && _content.BlockTags.Contains(BaseBlocks.Workbenches, _content.Blocks.Get(World.GetBlock(pos)));

    /// <summary>Gives a player as much of a stack as fits. Returns how many they took.</summary>
    private int GiveItem(long id, ItemStack stack)
    {
        if (!_players.TryGetValue(id, out var player))
            return 0;
        var rest = player.Inventory.Insert(stack, _content);
        var taken = stack.Count - rest.Count;
        if (taken > 0)
            SendInventory(id);
        return taken;
    }

    private void SendInventory(long id)
    {
        if (id == LocalId || !_players.TryGetValue(id, out var player) || Mode is not (Role.Host or Role.DedicatedServer))
            return;
        RpcId(id, MethodName.InventorySnapshot, player.LastAction, player.Creative, InventoryCodec.Encode(player.Inventory));
    }

    /// <summary>Whether a box of cells would overlap any player.</summary>
    private bool OverlapsAnyPlayer(BlockPos min, BlockPos max)
    {
        foreach (var p in _players.Values)
            if (p.HasState && PlayerController.Overlaps(p.Feet, min, max))
                return true;
        return false;
    }

    private void BroadcastStates()
    {
        var ready = _players.Values.Where(p => p.HasState).ToArray();
        if (ready.Length == 0)
            return;
        var ids = ready.Select(p => p.Id).ToArray();
        var feet = ready.Select(p => p.Feet).ToArray();
        var yaws = ready.Select(p => p.Yaw).ToArray();
        var pitches = ready.Select(p => p.Pitch).ToArray();
        var flags = ready.Select(p => (byte)(p.Sneaking ? 1 : 0)).ToArray();
        Rpc(MethodName.PlayerStates, ids, feet, yaws, pitches, flags);
        if (Mode == Role.Host)
            ApplyStates(ids, feet, yaws, pitches, flags);
    }

    // ── Client side ─────────────────────────────────────────────────────────

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void Welcome(string settingsJson, string[] contentNames, Vector3 spawnFeet, float spawnYaw, float spawnPitch)
    {
        if (!ContentNames().SequenceEqual(contentNames))
        {
            StatusChanged?.Invoke("The server has different content (blocks or items). Disconnecting.");
            Multiplayer.MultiplayerPeer.Close();
            return;
        }
        var settings = JsonSerializer.Deserialize<WorldSettings>(settingsJson)
            ?? throw new InvalidDataException("Server sent no world settings.");
        World = CreateWorld(_content, settings);
        Sand.Attach(World);
        LocalSpawn = (spawnFeet, spawnYaw, spawnPitch);
        StatusChanged?.Invoke("Receiving world…");
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ChunkData(int x, int y, int z, byte[] data)
    {
        if (World is null)
            return;
        var pos = new ChunkPos(x, y, z);
        World.Install(ChunkCodec.Decode(data, pos, World.ChunkSize, _content, out _));
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void JoinComplete()
    {
        if (World is null)
            return;
        StatusChanged?.Invoke("");
        WorldReady?.Invoke(World);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void InventorySnapshot(int lastAction, bool creative, byte[] data)
    {
        InventoryCodec.Decode(data, _clientInventory, _content);
        _clientCreative = creative;
        _pending.RemoveAll(p => p.Seq <= lastAction);
        foreach (var (_, action) in _pending)
            _clientInventory.Apply(action, _content, creative);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void Refused(string reason) => StatusChanged?.Invoke(reason);

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BreakingStarted(long id, Vector3I min, Vector3I max, float seconds)
    {
        if (id != LocalId)
            Cracks?.ShowTimed(id, new BlockPos(min.X, min.Y, min.Z), new BlockPos(max.X, max.Y, max.Z), seconds);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BreakingStopped(long id)
    {
        if (id != LocalId)
            Cracks?.Hide(id);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PlayerJoined(long id, string name)
    {
        if (id == LocalId)
            return;
        _names[id] = name;
        SpawnAvatar(id, name);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PlayerLeft(long id)
    {
        _names.Remove(id);
        _beams.Remove(id);
        DespawnAvatar(id);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void PlayerStates(long[] ids, Vector3[] feet, float[] yaws, float[] pitches, byte[] flags) =>
        ApplyStates(ids, feet, yaws, pitches, flags);

    /// <summary>Flags per player: bit 0 = sneaking.</summary>
    private void ApplyStates(long[] ids, Vector3[] feet, float[] yaws, float[] pitches, byte[] flags)
    {
        var count = Math.Min(Math.Min(ids.Length, feet.Length), Math.Min(Math.Min(yaws.Length, pitches.Length), flags.Length));
        for (var i = 0; i < count; i++)
            if (ids[i] != LocalId && _avatars.TryGetValue(ids[i], out var avatar))
                avatar.SetState(feet[i], yaws[i], pitches[i], (flags[i] & 1) != 0);
    }

    /// <summary>
    /// What a player standing at <paramref name="feet"/> stands on, for footstep sounds: the cell
    /// just under the feet (or a little further down, on a step), checked at the middle and then
    /// the edges of the feet. Null in the air.
    /// </summary>
    public Core.Content.BlockSound? Underfoot(Vector3 feet)
    {
        if (World is null)
            return null;
        foreach (var down in new[] { 0.1f, 0.35f })
        foreach (var (dx, dz) in new[] { (0f, 0f), (0.3f, 0f), (-0.3f, 0f), (0f, 0.3f), (0f, -0.3f) })
        {
            var pos = Cells.At(new Vector3(feet.X + dx, feet.Y - down, feet.Z + dz));
            var id = World.GetBlock(pos);
            if (_content.IsSolid(id))
                return _content.Block(id).Sound;
        }
        return null;
    }

    private ulong _lastRustle;

    /// <summary>Leaves rustle when they're broken out of the world (a felled tree takes them all, so one rustle at most every tenth of a second).</summary>
    private void CellsSound(IEnumerable<(BlockPos Pos, ushort Old, ushort New)> changed)
    {
        if (!Sounds.Audible)
            return;
        foreach (var (pos, old, now) in changed)
        {
            if (_content.IsSolid(now) || _content.Block(old).Sound != Core.Content.BlockSound.Leaves)
                continue;
            var ticks = Time.GetTicksMsec();
            if (ticks - _lastRustle < 100)
                return;
            _lastRustle = ticks;
            Sounds.PlayAt(this, Cells.Center(pos), Sounds.LeavesRustle, 0.9f, 1.1f, -4f);
            return;
        }
    }

    private void SpawnAvatar(long id, string name)
    {
        if (AvatarParent is null)
            return;
        if (_avatars.Remove(id, out var existing))
            existing.QueueFree();
        var avatar = new PlayerAvatar(name, PlayerAvatar.ColorFor(id)) { Name = $"Avatar{id}", Footsteps = new Footsteps(Underfoot) };
        AvatarParent.AddChild(avatar);
        _avatars[id] = avatar;
    }

    private void DespawnAvatar(long id)
    {
        Cracks?.Hide(id);
        if (_avatars.Remove(id, out var avatar))
            avatar.QueueFree();
    }

    /// <summary>One line for the debug overlay.</summary>
    public string Describe()
    {
        var text = $"{Mode}, {PlayerCount} player{(PlayerCount == 1 ? "" : "s")}, you are #{LocalId}";
        if (Mode == Role.Client && Multiplayer.MultiplayerPeer is ENetMultiplayerPeer enet &&
            enet.GetConnectionStatus() == MultiplayerPeer.ConnectionStatus.Connected)
            text += $", ping {enet.GetPeer(1).GetStatistic(ENetPacketPeer.PeerStatistic.RoundTripTime):0} ms";
        if (_save is not null)
            text += double.IsNaN(_lastSaveAge) ? ", not saved yet" : $", saved {_lastSaveAge:0}s ago";
        return text + $"\n          {Items.Count} item{(Items.Count == 1 ? "" : "s")} on the ground, " +
               $"{Collision?.ColliderCount ?? 0} terrain colliders";
    }
}
