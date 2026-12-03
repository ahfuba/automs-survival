using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Automs.Game.Player;
using Godot;

namespace Automs.Game.Net;

/// <summary>
/// The connection between players and the world. The server is in charge: it owns the world,
/// checks every edit, and tells everyone what happened. Single-player is a server with nobody
/// else connected, so every feature goes through the same path online and offline.
/// </summary>
/// <remarks>
/// <para>World sync: terrain comes from the seed, so the server sends only the seed and the list
/// of player edits, never whole chunks.</para>
/// <para>Movement is trusted from clients for now (position, view). Server-side movement checks
/// come later; edits are already validated.</para>
/// </remarks>
public partial class NetSession : Node
{
    public const int ProtocolVersion = 1;
    public const int DefaultPort = 24680;
    private const double StateInterval = 0.05; // 20 per second
    private const float EditReachSlack = 3f;

    public enum Role { Offline, Host, DedicatedServer, Client, Bot }

    private readonly GameContent _content;
    private readonly Dictionary<long, ServerPlayer> _players = [];   // server side
    private readonly Dictionary<long, PlayerAvatar> _avatars = [];   // what this machine draws
    private readonly Dictionary<long, string> _names = [];          // client side
    private readonly Dictionary<BlockPos, ushort> _edits = [];       // server side: every player edit

    private long _seed;
    private string _localName = "Player";
    private double _sinceStateSend;
    private double _botTime;
    private bool _botEdited;

    public NetSession(GameContent content) => _content = content;

    public NetSession() : this(null!) { }

    public Role Mode { get; private set; }
    public VoxelWorld? World { get; private set; }
    public bool IsAuthority => Mode is Role.Offline or Role.Host or Role.DedicatedServer;
    public long LocalId => Multiplayer.GetUniqueId();
    public int PlayerCount => IsAuthority ? _players.Count : _names.Count + 1;

    /// <summary>The player this machine controls, if any. Its state is sent to the server.</summary>
    public PlayerController? LocalPlayer { get; set; }

    /// <summary>Where remote players' avatars are added.</summary>
    public Node3D? AvatarParent { get; set; }

    /// <summary>Raised once the world exists: at once on a server, after the welcome on a client.</summary>
    public event Action<VoxelWorld>? WorldReady;

    /// <summary>Human-readable connection status changes ("Connecting…", "Disconnected").</summary>
    public event Action<string>? StatusChanged;

    // ── Starting ─────────────────────────────────────────────────────────────

    public void StartOffline(long seed, string name)
    {
        Mode = Role.Offline;
        _localName = name;
        CreateServerWorld(seed);
        AddPlayer(1, name);
    }

    public Error StartHost(long seed, int port, string name)
    {
        var peer = new ENetMultiplayerPeer();
        var error = peer.CreateServer(port, 32);
        if (error != Error.Ok)
            return error;
        Multiplayer.MultiplayerPeer = peer;
        Mode = Role.Host;
        _localName = name;
        HookServerEvents();
        CreateServerWorld(seed);
        AddPlayer(1, name);
        GD.Print($"Hosting on port {port} (seed {seed}).");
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
        CreateServerWorld(seed);
        GD.Print($"Dedicated server listening on port {port} (seed {seed}).");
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

    private void CreateServerWorld(long seed)
    {
        _seed = seed;
        World = CreateWorld(_content, seed);
        World.BlockChanged += (pos, _, id) => _edits[pos] = id;
        WorldReady?.Invoke(World);
    }

    public static VoxelWorld CreateWorld(GameContent content, long seed)
    {
        var settings = new WorldSettings { Seed = seed };
        return new VoxelWorld(new WorldTopology(settings), content, new TerrainGenerator(settings, content));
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
        if (!IsAuthority)
            return;
        var peer = Multiplayer.GetRemoteSenderId();
        if (protocol != ProtocolVersion)
        {
            GD.Print($"Peer {peer} uses protocol {protocol}, expected {ProtocolVersion}; disconnecting.");
            ((ENetMultiplayerPeer)Multiplayer.MultiplayerPeer).DisconnectPeer(peer);
            return;
        }

        name = string.IsNullOrWhiteSpace(name) ? $"Player{peer}" : name.Trim()[..Math.Min(name.Trim().Length, 24)];
        var blockNames = _content.Blocks.Select(e => e.Id.ToString()).ToArray();
        RpcId(peer, MethodName.Welcome, _seed, blockNames);

        // Every edit so far, in batches of (x, y, z, id).
        const int batch = 4096;
        var all = _edits.ToArray();
        for (var start = 0; start < all.Length; start += batch)
        {
            var count = Math.Min(batch, all.Length - start);
            var data = new int[count * 4];
            for (var i = 0; i < count; i++)
            {
                var (pos, id) = all[start + i];
                data[i * 4] = pos.X;
                data[i * 4 + 1] = pos.Y;
                data[i * 4 + 2] = pos.Z;
                data[i * 4 + 3] = id;
            }
            RpcId(peer, MethodName.EditBatch, data);
        }

        foreach (var other in _players.Values)
            RpcId(peer, MethodName.PlayerJoined, other.Id, other.Name);
        AddPlayer(peer, name);
    }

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
    private void Welcome(long seed, string[] blockNames)
    {
        var ours = _content.Blocks.Select(e => e.Id.ToString()).ToArray();
        if (!ours.SequenceEqual(blockNames))
        {
            StatusChanged?.Invoke("The server has different content (blocks). Disconnecting.");
            Multiplayer.MultiplayerPeer.Close();
            return;
        }
        World = CreateWorld(_content, seed);
        StatusChanged?.Invoke("");
        WorldReady?.Invoke(World);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void EditBatch(int[] data)
    {
        if (World is null)
            return;
        for (var i = 0; i + 3 < data.Length; i += 4)
            World.SetBlock(new BlockPos(data[i], data[i + 1], data[i + 2]), (ushort)data[i + 3]);
    }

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
        if (AvatarParent is null || _avatars.ContainsKey(id))
            return;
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
        return text;
    }
}
