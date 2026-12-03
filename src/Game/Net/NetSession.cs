using System.Text.Json;
using Automs.Core.Content;
using Automs.Core.Saving;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Automs.Game.Player;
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
/// come later; edits are already validated.</para>
/// </remarks>
public partial class NetSession : Node
{
    public const int ProtocolVersion = 2;
    public const int DefaultPort = 24680;
    private const double StateInterval = 0.05; // 20 per second
    private const double AutosaveInterval = 60;
    private const float EditReachSlack = 3f;

    public enum Role { Offline, Host, DedicatedServer, Client, Bot }

    private readonly GameContent _content;
    private readonly Dictionary<long, ServerPlayer> _players = [];   // server side
    private readonly Dictionary<long, PlayerAvatar> _avatars = [];   // what this machine draws
    private readonly Dictionary<long, string> _names = [];          // client side

    private WorldSave? _save;
    private string _localName = "Player";
    private double _sinceStateSend;
    private double _sinceSave;
    private double _lastSaveAge = double.NaN;
    private double _botTime;
    private bool _botEdited;

    public NetSession(GameContent content) => _content = content;

    public NetSession() : this(null!) { }

    public Role Mode { get; private set; }
    public VoxelWorld? World { get; private set; }
    public bool IsAuthority => Mode is Role.Offline or Role.Host or Role.DedicatedServer;
    public long LocalId => Multiplayer.GetUniqueId();
    public int PlayerCount => IsAuthority ? _players.Count : _names.Count + 1;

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

        if (localName is not null)
        {
            _localName = localName;
            LocalSpawn = SpawnFor(localName);
            AddPlayer(1, localName);
        }
        WorldReady?.Invoke(World);
    }

    public static VoxelWorld CreateWorld(GameContent content, WorldSettings settings, IChunkStore? store = null) =>
        new(new WorldTopology(settings), content, new TerrainGenerator(settings, content), store);

    private (Vector3 Feet, float Yaw, float Pitch) SpawnFor(string name)
    {
        if (_save?.FindPlayer(name) is { } record)
            return (new Vector3((float)record.X, (float)record.Y, (float)record.Z), record.Yaw, record.Pitch);
        var surface = World!.Generator.SurfaceHeight(0, 0);
        return (new Vector3(0.5f, surface + 1.05f, 0.5f), 0, 0);
    }

    // ── Saving ──────────────────────────────────────────────────────────────

    /// <summary>Writes the world and all player positions. Servers only.</summary>
    public void SaveNow()
    {
        if (_save is null || World is null)
            return;
        foreach (var player in _players.Values)
            RecordPlayer(player);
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
        if (_save is null || !player.HasState)
            return;
        _save.SetPlayer(new PlayerRecord
        {
            Name = player.Name,
            X = player.Feet.X,
            Y = player.Feet.Y,
            Z = player.Feet.Z,
            Yaw = player.Yaw,
            Pitch = player.Pitch,
        });
    }

    public override void _ExitTree()
    {
        if (IsAuthority)
            SaveNow();
    }

    // ── What the local player does ──────────────────────────────────────────

    /// <summary>Asks to change a block. Applied only if the server agrees.</summary>
    public void RequestEdit(BlockPos pos, ushort id)
    {
        if (IsAuthority)
            HandleEdit(LocalId, pos.X, pos.Y, pos.Z, id);
        else if (Mode == Role.Client || Mode == Role.Bot)
            RpcId(1, MethodName.SubmitEdit, pos.X, pos.Y, pos.Z, (int)id);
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
            SendLocalState(player.GlobalPosition, player.Yaw, player.Pitch);

        if (IsAuthority && Mode != Role.Offline)
            BroadcastStates();
    }

    private void SendLocalState(Vector3 feet, float yaw, float pitch)
    {
        if (IsAuthority)
            UpdatePlayerState(LocalId, feet, yaw, pitch);
        else if (Multiplayer.MultiplayerPeer.GetConnectionStatus() == MultiplayerPeer.ConnectionStatus.Connected)
            RpcId(1, MethodName.SubmitState, feet, yaw, pitch);
    }

    /// <summary>Debug bot: walks in a circle in front of spawn and places one block, to test sync.</summary>
    private void RunBot(double delta)
    {
        if (World is null)
            return;
        _botTime += delta;
        var angle = (float)_botTime * 0.8f;
        var x = -5f + Mathf.Cos(angle) * 2.5f;
        var z = -9f + Mathf.Sin(angle) * 2.5f;
        var surface = World.Generator.SurfaceHeight(Mathf.FloorToInt(x), Mathf.FloorToInt(z)) + 1;
        var feet = new Vector3(x, surface, z);
        var yaw = -angle; // walking along the circle
        SendLocalState(feet, yaw, Mathf.Sin((float)_botTime) * 0.4f);

        if (!_botEdited && _botTime > 1.5)
        {
            _botEdited = true;
            var top = World.Generator.SurfaceHeight(-5, -9);
            RequestEdit(new BlockPos(-5, top + 1, -9), _content.BlockId(BaseBlocks.StoneId));
        }
    }

    // ── Server side ─────────────────────────────────────────────────────────

    private sealed class ServerPlayer(long id, string name)
    {
        public long Id { get; } = id;
        public string Name { get; } = name;
        public Vector3 Feet { get; set; }
        public float Yaw { get; set; }
        public float Pitch { get; set; }
        public bool HasState { get; set; }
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
        var blockNames = _content.Blocks.Select(e => e.Id.ToString()).ToArray();
        RpcId(peer, MethodName.Welcome, settings, blockNames, spawn.Feet, spawn.Yaw, spawn.Pitch);

        // Every chunk players have changed, from memory and from the save.
        var sent = new HashSet<ChunkPos>();
        foreach (var chunk in World.ModifiedChunks())
            if (sent.Add(chunk.Pos))
                SendChunk(peer, chunk);
        foreach (var pos in _save?.Chunks.AllSavedChunks() ?? [])
            if (sent.Add(pos))
                SendChunk(peer, World.GetOrGenerate(pos));

        foreach (var other in _players.Values)
            RpcId(peer, MethodName.PlayerJoined, other.Id, other.Name);
        RpcId(peer, MethodName.JoinComplete);
        AddPlayer(peer, name);
    }

    private void SendChunk(long peer, Chunk chunk) =>
        RpcId(peer, MethodName.ChunkData, chunk.Pos.X, chunk.Pos.Y, chunk.Pos.Z, ChunkCodec.Encode(chunk, _content));

    private void AddPlayer(long id, string name)
    {
        _players[id] = new ServerPlayer(id, name);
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
        RecordPlayer(player);
        GD.Print($"{player.Name} left.");
        Rpc(MethodName.PlayerLeft, id);
        DespawnAvatar(id);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void SubmitState(Vector3 feet, float yaw, float pitch)
    {
        if (IsAuthority)
            UpdatePlayerState(Multiplayer.GetRemoteSenderId(), feet, yaw, pitch);
    }

    private void UpdatePlayerState(long id, Vector3 feet, float yaw, float pitch)
    {
        if (!_players.TryGetValue(id, out var player))
            return;
        player.Feet = feet;
        player.Yaw = yaw;
        player.Pitch = pitch;
        player.HasState = true;
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitEdit(int x, int y, int z, int id)
    {
        if (IsAuthority)
            HandleEdit(Multiplayer.GetRemoteSenderId(), x, y, z, id);
    }

    /// <summary>Checks an edit request and, if allowed, applies it and tells everyone.</summary>
    private void HandleEdit(long sender, int x, int y, int z, int id)
    {
        if (World is null || !_players.TryGetValue(sender, out var player) || id < 0 || id >= _content.Blocks.Count)
            return;
        var pos = new BlockPos(x, y, z);
        if (!World.Topology.Contains(pos))
            return;

        // Reach: measured from the eyes, with slack for network delay.
        if (player.HasState)
        {
            var eye = player.Feet + new Vector3(0, 1.62f, 0);
            var center = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f);
            if (eye.DistanceTo(center) > 5f + EditReachSlack)
                return;
        }

        var current = World.GetBlock(pos);
        var newId = (ushort)id;
        if (newId == GameContent.Air)
        {
            if (!_content.IsSolid(current) || !_content.Block(current).IsBreakable)
                return;
        }
        else
        {
            if (_content.IsSolid(current) || !_content.IsSolid(newId) || OverlapsAnyPlayer(pos))
                return;
        }

        if (!World.SetBlock(pos, newId))
            return;
        if (Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.BlockChanged, x, y, z, id);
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
        Rpc(MethodName.PlayerStates, ids, feet, yaws, pitches);
        if (Mode == Role.Host)
            ApplyStates(ids, feet, yaws, pitches);
    }

    // ── Client side ─────────────────────────────────────────────────────────

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void Welcome(string settingsJson, string[] blockNames, Vector3 spawnFeet, float spawnYaw, float spawnPitch)
    {
        var ours = _content.Blocks.Select(e => e.Id.ToString()).ToArray();
        if (!ours.SequenceEqual(blockNames))
        {
            StatusChanged?.Invoke("The server has different content (blocks). Disconnecting.");
            Multiplayer.MultiplayerPeer.Close();
            return;
        }
        var settings = JsonSerializer.Deserialize<WorldSettings>(settingsJson)
            ?? throw new InvalidDataException("Server sent no world settings.");
        World = CreateWorld(_content, settings);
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
    private void Refused(string reason) => StatusChanged?.Invoke(reason);

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BlockChanged(int x, int y, int z, int id) => World?.SetBlock(new BlockPos(x, y, z), (ushort)id);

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
    private void PlayerStates(long[] ids, Vector3[] feet, float[] yaws, float[] pitches) =>
        ApplyStates(ids, feet, yaws, pitches);

    private void ApplyStates(long[] ids, Vector3[] feet, float[] yaws, float[] pitches)
    {
        var count = Math.Min(Math.Min(ids.Length, feet.Length), Math.Min(yaws.Length, pitches.Length));
        for (var i = 0; i < count; i++)
            if (ids[i] != LocalId && _avatars.TryGetValue(ids[i], out var avatar))
                avatar.SetState(feet[i], yaws[i], pitches[i]);
    }

    private void SpawnAvatar(long id, string name)
    {
        if (AvatarParent is null)
            return;
        if (_avatars.Remove(id, out var existing))
            existing.QueueFree();
        var avatar = new PlayerAvatar(name, PlayerAvatar.ColorFor(id)) { Name = $"Avatar{id}" };
        AvatarParent.AddChild(avatar);
        _avatars[id] = avatar;
    }

    private void DespawnAvatar(long id)
    {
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
        return text;
    }
}
