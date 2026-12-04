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
    public const int ProtocolVersion = 12;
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
        Mesher = new SurfaceNetsMesher(content);
    }

    public NetSession() : this(null!) { }

    public Role Mode { get; private set; }
    public VoxelWorld? World { get; private set; }
    public bool IsAuthority => Mode is Role.Offline or Role.Host or Role.DedicatedServer;
    public long LocalId => Multiplayer.GetUniqueId();
    public int PlayerCount => IsAuthority ? _players.Count : _names.Count + 1;

    /// <summary>Turns terrain into meshes, for both drawing and collision.</summary>
    public SurfaceNetsMesher Mesher { get; }

    /// <summary>Terrain colliders: around every player on a server, around the local player on a client.</summary>
    public TerrainCollision? Collision { get; private set; }

    /// <summary>Where breaking cracks are drawn (set by the game once there is something to draw).</summary>
    public BreakCracks? Cracks { get; set; }

    /// <summary>Items lying in the world.</summary>
    public ItemSync Items { get; private set; } = null!;

    /// <summary>Blocks that came loose and move as bodies: felled trees, fallen pieces of builds.</summary>
    public BlockBodies Bodies { get; private set; } = null!;
    private TreeFelling _felling = null!;
    private GroundSupport _ground = null!;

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
        _felling = new TreeFelling(_content);
        _ground = new GroundSupport(_content);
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
            RpcId(1, MethodName.Hello, _localName, ProtocolVersion, TreeDesign.Fingerprint(_content.TreeDesigns));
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
        World.BlockChanged += BlockSound;

        // Ground colliders go around every player and every moving body, so a body far from players still has ground to land on.
        Collision = new TerrainCollision(World, Mesher, () => _players.Values.Select(p => p.Feet).Concat(Bodies.MovingCenters())) { Name = "Collision" };
        AddChild(Collision);
        Items.IsServer = true;
        Items.Networked = Mode is Role.Host or Role.DedicatedServer;
        Items.Draw = Mode != Role.DedicatedServer;
        Items.Collision = Collision;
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
        // The nearest column to the world's middle with room to stand (not inside a tree).
        for (var r = 0; r <= 12; r++)
        for (var dz = -r; dz <= r; dz++)
        for (var dx = -r; dx <= r; dx++)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != r)
                continue;
            var surface = World!.Generator.SurfaceHeight(dx, dz);
            if (!World.IsSolid(new BlockPos(dx, surface + 1, dz)) && !World.IsSolid(new BlockPos(dx, surface + 2, dz)))
                return (new Vector3(dx + 0.5f, surface + 1.05f, dz + 0.5f), 0, 0);
        }
        return (new Vector3(0.5f, World!.Generator.SurfaceHeight(0, 0) + 1.05f, 0.5f), 0, 0);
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

    /// <summary>Tells the server (and so other players) that the local player started breaking a block.</summary>
    public void StartBreaking(BlockPos pos)
    {
        if (IsAuthority)
            HandleBreakStart(LocalId, pos);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitBreakStart, pos.X, pos.Y, pos.Z);
    }

    public void StopBreaking()
    {
        if (IsAuthority)
            HandleBreakStop(LocalId);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitBreakStop);
    }

    /// <summary>Asks to break a block once its break time has passed. The block drops as an item.</summary>
    public void RequestBreak(BlockPos pos)
    {
        if (IsAuthority)
            HandleBreak(LocalId, pos.X, pos.Y, pos.Z);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitBreak, pos.X, pos.Y, pos.Z);
    }

    /// <summary>Tells the server the local player started breaking a block of a block body.</summary>
    public void StartBreakingPiece(int piece, Vector3I local)
    {
        if (IsAuthority)
            HandlePieceBreakStart(LocalId, piece, local);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitPieceBreakStart, piece, local);
    }

    /// <summary>A punch on a block body: a small shove at the hit point, the way the player is looking.</summary>
    public void PunchBody(int body, Vector3 point, Vector3 direction)
    {
        if (IsAuthority)
            HandlePunch(LocalId, body, point, direction);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitPunch, body, point, direction);
    }

    /// <summary>Asks to break a block out of a block body once its break time has passed.</summary>
    public void RequestBreakPiece(int piece, Vector3I local)
    {
        if (IsAuthority)
            HandlePieceBreak(LocalId, piece, local);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitPieceBreak, piece, local);
    }

    /// <summary>
    /// Asks to place the block item in a hotbar slot, turned by <paramref name="rotation"/>
    /// (<see cref="BlockRotations.ForPlacement"/>). Uses one up unless in creative.
    /// </summary>
    public void RequestPlace(BlockPos pos, int hotbarSlot, byte rotation = 0)
    {
        if (IsAuthority)
            HandlePlace(LocalId, pos.X, pos.Y, pos.Z, hotbarSlot, rotation);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitPlace, pos.X, pos.Y, pos.Z, hotbarSlot, (int)rotation);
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

    public override void _Process(double delta)
    {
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
            SendLocalState(player.GlobalPosition, player.Yaw, player.Pitch, player.Sneaking);

        if (IsAuthority && Mode != Role.Offline)
            BroadcastStates();
    }

    private void SendLocalState(Vector3 feet, float yaw, float pitch, bool sneaking = false)
    {
        if (IsAuthority)
            UpdatePlayerState(LocalId, feet, yaw, pitch, sneaking);
        else if (Multiplayer.MultiplayerPeer.GetConnectionStatus() == MultiplayerPeer.ConnectionStatus.Connected)
            RpcId(1, MethodName.SubmitState, feet, yaw, pitch, sneaking);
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
        var top = World.Generator.SurfaceHeight(-5, -9);
        var hole = new BlockPos(-5, top, -9);
        Vector3 feet;
        float yaw;
        if (_botTime < 2 || _botTime > 6)
        {
            var angle = (float)_botTime * 0.8f;
            var x = -5f + Mathf.Cos(angle) * 2.5f;
            var z = -9f + Mathf.Sin(angle) * 2.5f;
            feet = new Vector3(x, World.Generator.SurfaceHeight(Mathf.FloorToInt(x), Mathf.FloorToInt(z)) + 1, z);
            yaw = -angle; // walking along the circle
        }
        else
        {
            feet = new Vector3(-4.5f, top + 1, -8.5f); // standing over the hole
            yaw = 0;
        }
        SendLocalState(feet, yaw, 0);

        // Breaking takes time now: start, wait out the break time, then break.
        var second = new BlockPos(-4, World.Generator.SurfaceHeight(-4, -9), -9);
        if (_botStep == 0 && _botTime > 1.5)
        {
            _botStep = 1;
            StartBreaking(hole);
        }
        else if (_botStep == 1 && _botTime > 2.6)
        {
            _botStep = 2;
            RequestBreak(hole);
            StartBreaking(second);
        }
        else if (_botStep == 2 && _botTime > 3.7)
        {
            _botStep = 3;
            RequestBreak(second);
        }
        else if (_botStep == 3 && _botTime > 4.8 && !_clientInventory[0].IsEmpty)
        {
            _botStep = 4;
            RequestPlace(new BlockPos(-3, World.Generator.SurfaceHeight(-3, -9) + 1, -9), 0);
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

        /// <summary>The block they are breaking and when they started (server clock, seconds).</summary>
        public BlockPos? BreakingPos { get; set; }

        /// <summary>The block body block they are breaking instead, if any (same start time).</summary>
        public (int Piece, Vector3I Local)? BreakingPiece { get; set; }

        /// <summary>The workbench whose 3×3 grid they have open, if any.</summary>
        public BlockPos? WorkbenchPos { get; set; }
        public double BreakingSince { get; set; }

        /// <summary>The last inventory action of theirs that was applied, echoed in snapshots.</summary>
        public int LastAction { get; set; }
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void Hello(string name, int protocol, string trees)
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
        if (trees != TreeDesign.Fingerprint(_content.TreeDesigns))
        {
            // Everyone grows untouched trees themselves, so different designs mean different worlds.
            GD.Print($"Peer {peer} has different tree designs; refusing.");
            RpcId(peer, MethodName.Refused, "Your tree designs (assets/trees) differ from the host's. Copy the host's assets/trees folder and try again.");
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

        foreach (var other in _players.Values)
            RpcId(peer, MethodName.PlayerJoined, other.Id, other.Name);
        AddPlayer(peer, name, spawn.Feet);
        SendInventory(peer);
        RpcId(peer, MethodName.JoinComplete);
    }

    /// <summary>Every block and item name in registry order. Both sides must match exactly.</summary>
    private string[] ContentNames() =>
        _content.Blocks.Select(e => "block " + e.Id).Concat(_content.Items.Select(e => "item " + e.Id)).ToArray();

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
        if (!_players.Remove(id, out var player))
            return;
        HandleActionFor(player, new InventoryAction(InventoryActionKind.CloseCrafting)); // nothing left in a grid
        RecordPlayer(player);
        GD.Print($"{player.Name} left.");
        Rpc(MethodName.PlayerLeft, id);
        DespawnAvatar(id);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void SubmitState(Vector3 feet, float yaw, float pitch, bool sneaking)
    {
        if (IsAuthority)
            UpdatePlayerState(Multiplayer.GetRemoteSenderId(), feet, yaw, pitch, sneaking);
    }

    private void UpdatePlayerState(long id, Vector3 feet, float yaw, float pitch, bool sneaking)
    {
        if (!_players.TryGetValue(id, out var player))
            return;
        player.Feet = feet;
        player.Yaw = yaw;
        player.Pitch = pitch;
        player.Sneaking = sneaking;
        player.HasState = true;
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitBreak(int x, int y, int z)
    {
        if (IsAuthority)
            HandleBreak(Multiplayer.GetRemoteSenderId(), x, y, z);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitPlace(int x, int y, int z, int slot, int rotation)
    {
        if (IsAuthority)
            HandlePlace(Multiplayer.GetRemoteSenderId(), x, y, z, slot, (byte)Math.Clamp(rotation, 0, 255));
    }

    /// <summary>Checks that a player may touch a block: inside the world and within reach (with slack for delay).</summary>
    private bool CanReach(ServerPlayer player, BlockPos pos)
    {
        if (World is null || !World.Topology.Contains(pos))
            return false;
        if (!player.HasState)
            return true;
        var eye = player.Feet + new Vector3(0, 1.62f, 0);
        var center = new Vector3(pos.X + 0.5f, pos.Y + 0.5f, pos.Z + 0.5f);
        return eye.DistanceTo(center) <= 5f + EditReachSlack;
    }

    private void HandleBreak(long sender, int x, int y, int z)
    {
        var pos = new BlockPos(x, y, z);
        if (World is null || !_players.TryGetValue(sender, out var player) || !CanReach(player, pos))
            return;
        var current = World.GetBlock(pos);
        if (!_content.IsSolid(current) || !_content.Block(current).IsBreakable)
            return;
        if (!player.Creative)
        {
            // Breaking takes time: the player must have started on this block long enough ago.
            var elapsed = Now - player.BreakingSince;
            if (player.BreakingPos != pos || elapsed < _content.Block(current).BreakSeconds * BreakTimeSlack)
                return;
        }
        HandleBreakStop(sender);
        if (!SetBlockEverywhere(pos, GameContent.Air))
            return;
        var drop = _content.DropOf(current);
        if (!player.Creative && drop != GameContent.NoItem)
            Items.DropFromBlock(pos, new ItemStack(drop, 1));
        AfterRemoved(pos, current, player.HasState ? player.Feet : null, drops: !player.Creative);
    }

    /// <summary>
    /// After a block is removed: whatever lost its footing comes out of the world as block bodies.
    /// A cut tree tips away from the player who cut it; anything else left floating (a beam
    /// without its post, undercut rock) just drops.
    /// </summary>
    public void AfterRemoved(BlockPos cut, ushort cutId, Vector3? cutter, bool drops)
    {
        if (!FallingBlocks)
            return;
        var tree = _felling.Detached(World!, cut, cutId);
        if (tree.Count > 0)
        {
            var id = Bodies.Spawn(TakeOut(tree), drops);
            var center = new Vector3(cut.X + 0.5f, cut.Y, cut.Z + 0.5f);
            var away = cutter is { } feet ? center - feet : new Vector3(Random.Shared.NextSingle() - 0.5f, 0, Random.Shared.NextSingle() - 0.5f);
            away = new Vector3(away.X, 0, away.Z);
            away = away.LengthSquared() < 1e-4f ? Vector3.Forward : away.Normalized();
            var bottom = tree.Where(b => _felling.IsLog(b.Id)).Select(b => b.Pos).DefaultIfEmpty(tree[0].Pos).MinBy(p => p.Y);
            Bodies.Tip(id, Vector3.Up.Cross(away) * TreeTipSpeed, new Vector3(bottom.X + 0.5f, bottom.Y, bottom.Z + 0.5f));
        }
        foreach (var group in _ground.Floating(World!, cut))
            Bodies.Spawn(TakeOut(group), drops);
    }

    /// <summary>
    /// Whether blocks that lose their footing fall as physics bodies (felled trees, undercut
    /// builds and rock). On by default; <c>--no-falling-blocks</c> turns it off.
    /// </summary>
    public bool FallingBlocks { get; set; } = true;

    private const float TreeTipSpeed = 0.35f; // radians per second, the nudge that starts a felled tree's fall

    /// <summary>Removes blocks from the world (for everyone), noting which were player-placed.</summary>
    private List<(BlockPos, ushort, bool, byte)> TakeOut(List<(BlockPos Pos, ushort Id)> blocks)
    {
        var taken = blocks.Select(b => (b.Pos, b.Id, World!.IsWorked(b.Pos), World.GetRotation(b.Pos))).ToList();
        SetBlocksEverywhere(blocks.Select(b => b.Pos).ToList(), GameContent.Air);
        return taken;
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitBreakStart(int x, int y, int z)
    {
        if (IsAuthority)
            HandleBreakStart(Multiplayer.GetRemoteSenderId(), new BlockPos(x, y, z));
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitBreakStop()
    {
        if (IsAuthority)
            HandleBreakStop(Multiplayer.GetRemoteSenderId());
    }

    private static double Now => Time.GetTicksMsec() / 1000.0;

    private void HandleBreakStart(long id, BlockPos pos)
    {
        if (World is null || !_players.TryGetValue(id, out var player) || !CanReach(player, pos))
            return;
        player.BreakingPos = pos;
        player.BreakingPiece = null;
        player.BreakingSince = Now;
        var seconds = _content.Block(World.GetBlock(pos)).BreakSeconds;
        if (float.IsInfinity(seconds))
            return;
        if (Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.BreakingStarted, id, pos.X, pos.Y, pos.Z, seconds);
        if (id != LocalId)
            Cracks?.ShowTimed(id, pos, seconds);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitPieceBreakStart(int piece, Vector3I local)
    {
        if (IsAuthority)
            HandlePieceBreakStart(Multiplayer.GetRemoteSenderId(), piece, local);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitPieceBreak(int piece, Vector3I local)
    {
        if (IsAuthority)
            HandlePieceBreak(Multiplayer.GetRemoteSenderId(), piece, local);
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

    /// <summary>Whether a player can reach a block of a block body.</summary>
    private bool CanReachPiece(ServerPlayer player, int piece, Vector3I local)
    {
        if (Bodies.BlockCenter(piece, local) is not { } center)
            return false;
        if (!player.HasState)
            return true;
        return (player.Feet + new Vector3(0, 1.62f, 0)).DistanceTo(center) <= 5f + EditReachSlack;
    }

    private void HandlePieceBreakStart(long id, int piece, Vector3I local)
    {
        if (!_players.TryGetValue(id, out var player) || !CanReachPiece(player, piece, local))
            return;
        player.BreakingPos = null;
        player.BreakingPiece = (piece, local);
        player.BreakingSince = Now;
    }

    private void HandlePieceBreak(long sender, int piece, Vector3I local)
    {
        if (!_players.TryGetValue(sender, out var player) || !CanReachPiece(player, piece, local))
            return;
        var block = Bodies.BlockAt(piece, local);
        if (!_content.Block(block).IsBreakable)
            return;
        if (!player.Creative && (player.BreakingPiece != (piece, local) ||
            Now - player.BreakingSince < _content.Block(block).BreakSeconds * BreakTimeSlack))
            return;
        player.BreakingPiece = null;
        Bodies.Chop(piece, local, drops: !player.Creative);
    }

    private void HandleBreakStop(long id)
    {
        if (_players.TryGetValue(id, out var stopping))
            stopping.BreakingPiece = null;
        if (!_players.TryGetValue(id, out var player) || player.BreakingPos is null)
            return;
        player.BreakingPos = null;
        if (Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.BreakingStopped, id);
        if (id != LocalId)
            Cracks?.Hide(id);
    }

    private void HandlePlace(long sender, int x, int y, int z, int slot, byte rotation)
    {
        var pos = new BlockPos(x, y, z);
        if (World is null || !_players.TryGetValue(sender, out var player) || !CanReach(player, pos) ||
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
        if (_content.IsSolid(World.GetBlock(pos)) || !_content.IsSolid(newId) || OverlapsAnyPlayer(pos))
            return;
        if (!SetBlockEverywhere(pos, newId, rotation))
            return;
        if (!player.Creative)
        {
            player.Inventory.Take(slot, 1);
            SendInventory(sender);
        }
    }

    /// <summary>Sets many blocks at once, with one message to clients.</summary>
    public void SetBlocksEverywhere(List<BlockPos> positions, ushort id)
    {
        var changed = positions.Where(p => World!.SetBlock(p, id)).ToList();
        if (changed.Count > 0 && Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.BlocksChanged, changed.SelectMany(p => new[] { p.X, p.Y, p.Z }).ToArray(), (int)id, 0, true);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BlocksChanged(int[] xyz, int id, int rotation, bool worked)
    {
        for (var i = 0; i + 2 < xyz.Length; i += 3)
            World?.SetBlock(new BlockPos(xyz[i], xyz[i + 1], xyz[i + 2]), (ushort)id, worked, (byte)rotation);
    }

    /// <summary>
    /// Grows a saved tree design with its trunk base at <paramref name="at"/>, as a natural tree
    /// (it can be felled). Fills only air, and logs replace leaves. Server only; returns how many
    /// blocks it placed.
    /// </summary>
    public int GrowDesign(TreeDesign design, BlockPos at)
    {
        if (!IsAuthority || World is null)
            return 0;
        var placed = new Dictionary<(ushort Id, byte Rotation), List<BlockPos>>();
        foreach (var block in design.Blocks.Where(b => b.Y >= 0).OrderBy(b => _felling.IsLog(_content.BlockId(b.Block)) ? 1 : 0))
        {
            if (!_content.Blocks.TryGet(block.Block, out var entry))
                continue;
            var id = (ushort)entry.RuntimeId;
            var pos = new BlockPos(at.X + block.X, at.Y + block.Y, at.Z + block.Z);
            var existing = World.GetBlock(pos);
            if (existing != GameContent.Air && !(_felling.IsLog(id) && _felling.IsLeaves(existing)))
                continue; // only into air; a log may take a leaf's place
            if (World.SetBlock(pos, id, worked: false, rotation: block.Rotation))
                (placed.TryGetValue((id, World.GetRotation(pos)), out var list) ? list : placed[(id, World.GetRotation(pos))] = []).Add(pos);
        }
        if (Mode is Role.Host or Role.DedicatedServer)
            foreach (var ((id, rotation), list) in placed)
                Rpc(MethodName.BlocksChanged, list.SelectMany(p => new[] { p.X, p.Y, p.Z }).ToArray(), (int)id, (int)rotation, false);
        return placed.Values.Sum(l => l.Count);
    }

    private bool SetBlockEverywhere(BlockPos pos, ushort id, byte rotation = 0)
    {
        if (!World!.SetBlock(pos, id, rotation: rotation))
            return false;
        if (Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.BlockChanged, pos.X, pos.Y, pos.Z, (int)id, (int)World.GetRotation(pos));
        return true;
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

    private bool OverlapsAnyPlayer(BlockPos block)
    {
        foreach (var p in _players.Values)
        {
            if (!p.HasState)
                continue;
            var f = p.Feet;
            if (block.X < f.X + PlayerController.Radius && block.X + 1 > f.X - PlayerController.Radius &&
                block.Z < f.Z + PlayerController.Radius && block.Z + 1 > f.Z - PlayerController.Radius &&
                block.Y < f.Y + PlayerController.Height && block.Y + 1 > f.Y)
                return true;
        }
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
        World.BlockChanged += BlockSound;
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
        if (Mode == Role.Client)
        {
            Collision = new TerrainCollision(World, Mesher,
                () => [LocalPlayer?.GlobalPosition ?? LocalSpawn.Feet]) { Name = "Collision" };
            AddChild(Collision);
        }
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
    private void BlockChanged(int x, int y, int z, int id, int rotation) =>
        World?.SetBlock(new BlockPos(x, y, z), (ushort)id, rotation: (byte)rotation);

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BreakingStarted(long id, int x, int y, int z, float seconds)
    {
        if (id != LocalId)
            Cracks?.ShowTimed(id, new BlockPos(x, y, z), seconds);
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
    /// What a player standing at <paramref name="feet"/> stands on, for footstep sounds: the block
    /// just under the feet (or a little further down, where smoothed terrain dips), checked at the
    /// middle and then the edges of the feet. Null in the air.
    /// </summary>
    public Core.Content.BlockSound? Underfoot(Vector3 feet)
    {
        if (World is null)
            return null;
        foreach (var down in new[] { 0.15f, 0.6f })
        foreach (var (dx, dz) in new[] { (0f, 0f), (0.3f, 0f), (-0.3f, 0f), (0f, 0.3f), (0f, -0.3f) })
        {
            var pos = new BlockPos(Mathf.FloorToInt(feet.X + dx), Mathf.FloorToInt(feet.Y - down), Mathf.FloorToInt(feet.Z + dz));
            var id = World.GetBlock(pos);
            if (_content.IsSolid(id))
                return _content.Block(id).Sound;
        }
        return null;
    }

    private ulong _lastRustle;

    /// <summary>Leaves rustle when they're broken out of the world (a felled tree takes them all, so one rustle at most every tenth of a second).</summary>
    private void BlockSound(BlockPos pos, ushort oldId, ushort newId)
    {
        if (!Sounds.Audible || _content.IsSolid(newId) || _content.Block(oldId).Sound != Core.Content.BlockSound.Leaves)
            return;
        var now = Time.GetTicksMsec();
        if (now - _lastRustle < 100)
            return;
        _lastRustle = now;
        Sounds.PlayAt(this, new Vector3(pos.X + 0.5f, pos.Y + 0.5f, pos.Z + 0.5f), Sounds.LeavesRustle, 0.9f, 1.1f, -4f);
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
