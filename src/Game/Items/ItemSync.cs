using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.Saving;
using Automs.Core.World;
using Automs.Game.Audio;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Items;

/// <summary>
/// All items lying in the world. The server simulates them as rigid bodies, merges ones that
/// come to rest together, hands them to players who walk close, and despawns old ones. Clients
/// draw mirrors that follow the poses the server sends.
/// </summary>
/// <remarks>
/// Only moving items are sent, 20 times a second; an item that comes to rest sends its final pose
/// once, reliably, then costs nothing. Every machine sees every item for now (no interest
/// management yet), which is fine for the item counts the cap allows.
/// </remarks>
public partial class ItemSync : Node3D
{
    public const float PickupRange = 1.5f;
    private const double Lifetime = 300;
    private const double BlinkTime = 10;
    private const int MaxItems = 2000;
    private const double StateInterval = 0.05;
    private const double MergeInterval = 0.25;
    private const float MergeDistance = 1.5f;
    private const double MergeMinAge = 0.25;
    private const double BlockDropPickupDelay = 0.4;
    private const double ThrowPickupDelay = 1.5;

    private readonly GameContent _content;
    private readonly Dictionary<int, ItemEntity> _entities = [];
    private readonly List<int> _expired = [];   // server
    private readonly Dictionary<int, ItemView> _views = [];        // clients
    private VoxelWorld? _world;
    private int _nextId = 1;
    private double _sinceState;
    private double _sinceMerge;

    public ItemSync(GameContent content) => _content = content;

    public ItemSync() : this(null!) { }

    /// <summary>True on the machine that simulates items (server or single-player).</summary>
    public bool IsServer { get; set; }

    /// <summary>True when there are remote players to tell about items.</summary>
    public bool Networked { get; set; }

    /// <summary>False on a dedicated server or bot, which draw nothing.</summary>
    public bool Draw { get; set; } = true;

    /// <summary>Server: every player who can pick things up (id and feet position).</summary>
    public Func<IEnumerable<(long Id, Vector3 Feet)>> Players { get; set; } = () => [];

    /// <summary>Server: offers a stack to a player; returns how many they took.</summary>
    public Func<long, ItemStack, int> Give { get; set; } = (_, _) => 0;

    /// <summary>The middle of a player's body as drawn here, for the pickup flight.</summary>
    public Func<long, Vector3?> PlayerCenter { get; set; } = _ => null;

    public int Count => IsServer ? _entities.Count : _views.Count;

    public void Attach(VoxelWorld world)
    {
        _world = world;
        world.RegionChanged += OnRegionChanged;
        world.FluidsChanged += OnFluidsChanged;
        if (Draw)
            ItemModel.Prewarm(_content);
    }

    public override void _ExitTree()
    {
        if (_world is not null)
        {
            _world.RegionChanged -= OnRegionChanged;
            _world.FluidsChanged -= OnFluidsChanged;
        }
    }

    // â”€â”€ Server: creating items â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>What breaking gives pops out of the middle of the box that was broken.</summary>
    public void DropFromBox(BlockPos min, BlockPos max, ItemStack stack)
    {
        var random = Random.Shared;
        var center = Cells.Center(min, max);
        var velocity = new Vector3(random.NextSingle() * 2 - 1, 2f + random.NextSingle(), random.NextSingle() * 2 - 1);
        Spawn(stack, center, RandomRotation(), velocity, RandomSpin(), BlockDropPickupDelay);
    }

    /// <summary>Throws a stack forward from a player's chest, where they are looking.</summary>
    public void Throw(Vector3 feet, float yaw, float pitch, ItemStack stack)
    {
        var forward = new Vector3(-Mathf.Sin(yaw) * Mathf.Cos(pitch), Mathf.Sin(pitch), -Mathf.Cos(yaw) * Mathf.Cos(pitch));
        var start = feet + new Vector3(0, 1.35f, 0) + forward * 0.35f;
        Spawn(stack, start, RandomRotation(), forward * 4.5f + Vector3.Up * 1.5f, RandomSpin(), ThrowPickupDelay);
    }

    public void Spawn(ItemStack stack, Vector3 position, Quaternion rotation, Vector3 velocity, Vector3 spin,
        double pickupDelay, double age = 0)
    {
        if (!IsServer || stack.IsEmpty)
            return;
        if (_entities.Count >= MaxItems)
            Remove(_entities.Values.MaxBy(e => e.Age)!.NetId, 0);

        var entity = new ItemEntity(_content, _nextId++, stack, Draw)
        {
            Name = $"Item{_nextId - 1}",
            Position = position,
            Quaternion = rotation,
            LinearVelocity = velocity,
            AngularVelocity = spin,
            PickupDelay = pickupDelay,
            Age = age,
        };
        AddChild(entity);
        _entities[entity.NetId] = entity;
        if (Networked)
            Rpc(MethodName.ItemSpawned, entity.NetId, EncodeStack(stack), position, Pack(rotation), (float)age);
    }

    private static Quaternion RandomRotation()
    {
        var r = Random.Shared;
        return new Quaternion(new Vector3(r.NextSingle(), r.NextSingle(), r.NextSingle()).Normalized(), r.NextSingle() * Mathf.Tau)
            .Normalized();
    }

    private static Vector3 RandomSpin()
    {
        var r = Random.Shared;
        return new Vector3(r.NextSingle() - 0.5f, r.NextSingle() - 0.5f, r.NextSingle() - 0.5f) * 10f;
    }

    // â”€â”€ Server: simulation â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    public override void _PhysicsProcess(double delta)
    {
        if (!IsServer)
            return;

        var minY = (_world?.Topology.Settings.MinY ?? -256) - 32;
        _expired.Clear();
        var expired = _expired;
        var grid = _world is null ? null : new Core.Physics.GridCollision(_world);
        var space = GetWorld3D().DirectSpaceState;
        foreach (var e in _entities.Values)
        {
            if (!e.Pinned && !e.Grabbed)
                e.Age += delta;
            e.PickupDelay = e.Grabbed ? Math.Max(e.PickupDelay, 0.5) : e.PickupDelay - delta;
            if (e.Age > Lifetime || e.Position.Y < minY)
            {
                expired.Add(e.NetId);
                continue;
            }
            // Hold items still where there is no ground to land on yet (far from players, or loading).
            var ready = !e.Pinned && (e.Grabbed || _world is null || _world.TryGetChunk(_world.Topology.ChunkOf(Cells.At(e.Position)), out _));
            if (e.Freeze == ready)
                e.Freeze = !ready;
            if (grid is not null)
                e.Step(grid, space, (float)delta, _world);
            PressOnBody(e);
            if (e.Model is not null)
                e.Model.Visible = !Blinking(e.Age);
        }
        foreach (var id in expired)
            Remove(id, 0);

        _sinceState += delta;
        if (_sinceState >= StateInterval)
        {
            _sinceState = 0;
            Pickups();
            if (Networked)
                SendPoses();
        }

        _sinceMerge += delta;
        if (_sinceMerge >= MergeInterval)
        {
            _sinceMerge = 0;
            Merge();
        }
    }

    // ── Server: the physgun ──────────────────────────────────────────────────

    /// <summary>How quickly a carried item catches up with where it's held (seconds to close the gap).</summary>
    private const float CarryFollow = 0.06f;

    /// <summary>Where an item is (the server's, or a client's view of it), or null.</summary>
    public Vector3? PositionOf(int id) =>
        IsServer ? _entities.GetValueOrDefault(id)?.Position : _views.TryGetValue(id, out var v) && IsInstanceValid(v) ? v.GlobalPosition : null;

    /// <summary>Server: the item nearest along a ray that passes within reach of it, and how far along; null if none.</summary>
    public (int Id, float Distance)? Ray(Vector3 from, Vector3 direction, float range, float radius = 0.35f)
    {
        direction = direction.Normalized();
        (int Id, float Distance)? best = null;
        foreach (var e in _entities.Values)
        {
            var along = (e.Position - from).Dot(direction);
            if (along < 0 || along > range || (best is { } b && along >= b.Distance))
                continue;
            if ((from + direction * along).DistanceSquaredTo(e.Position) <= radius * radius)
                best = (e.NetId, along);
        }
        return best;
    }

    /// <summary>Server: picks an item up with a physgun or lets it go (it keeps its speed).</summary>
    public bool SetGrabbed(int id, bool grabbed)
    {
        if (!_entities.TryGetValue(id, out var e))
            return false;
        e.Grabbed = grabbed;
        e.Pinned = false;
        e.Freeze = false;
        e.Wake();
        return true;
    }

    /// <summary>Server: freezes an item in the air, or lets it fall again.</summary>
    public void SetPinned(int id, bool pinned)
    {
        if (!_entities.TryGetValue(id, out var e))
            return;
        e.Grabbed = false;
        e.Pinned = pinned;
        e.LinearVelocity = Vector3.Zero;
        e.Freeze = pinned;
        e.SentResting = false;
        e.Wake();
    }

    public bool IsPinned(int id) => _entities.TryGetValue(id, out var e) && e.Pinned;

    /// <summary>Server: steers a carried item toward <paramref name="target"/>.</summary>
    public void Steer(int id, Vector3 target)
    {
        if (!_entities.TryGetValue(id, out var e) || !e.Grabbed)
            return;
        e.LinearVelocity = ((target - e.Position) / CarryFollow).LimitLength(60f);
        e.Wake();
    }

    /// <summary>Block bodies, so items lying on them weigh on them (set on the server).</summary>
    public World.BlockBodies? Bodies { get; set; }

    /// <summary>
    /// An item lying on a block body presses on it with its weight, and knocks it when it lands;
    /// when the body moves, the item wakes and is carried along with it rather than left in the air.
    /// </summary>
    private void PressOnBody(ItemEntity e)
    {
        if (Bodies?.BodyOf(e.RestingOn) is not { } body)
        {
            e.Landing = 0;
            return;
        }
        var mass = Core.Physics.Weights.Of(_content, e.Stack);
        if (e.Landing > 0)
        {
            Bodies.Strike(body, e.RestPoint, Vector3.Down * (mass * e.Landing));
            e.Landing = 0;
        }
        Bodies.Press(body, e.RestPoint, Vector3.Down * (mass * BodyGravity));
        if (!Bodies.IsMoving(body))
            return;
        // Carried along: it moves as the spot it lies on does (it doesn't slide on bodies).
        if (e.Sleeping)
            e.Wake();
        e.LinearVelocity = Bodies.VelocityAt(body, e.RestPoint);
    }

    /// <summary>The gravity bodies fall with, so an item's weight counts as a block's would.</summary>
    private const float BodyGravity = 9.8f * 1.5f;

    private static bool Blinking(double age) =>
        age > Lifetime - BlinkTime && (int)(age * (age > Lifetime - 3 ? 8 : 4)) % 2 == 0;

    private void Pickups()
    {
        var players = Players().ToList();
        if (players.Count == 0)
            return;
        foreach (var e in _entities.Values.ToList())
        {
            if (e.PickupDelay > 0)
                continue;
            foreach (var (id, feet) in players)
            {
                if (DistanceToBody(e.Position, feet) > PickupRange)
                    continue;
                var taken = Give(id, e.Stack);
                if (taken >= e.Stack.Count)
                    Remove(e.NetId, id);
                else if (taken > 0)
                    ChangeStack(e, e.Stack.WithCount(e.Stack.Count - taken));
                break;
            }
        }
    }

    /// <summary>Distance from a point to a player's body, a line from knee to shoulder height.</summary>
    private static float DistanceToBody(Vector3 point, Vector3 feet)
    {
        var y = Mathf.Clamp(point.Y, feet.Y + 0.3f, feet.Y + 1.5f);
        return point.DistanceTo(new Vector3(feet.X, y, feet.Z));
    }

    /// <summary>
    /// Items of the same kind within 1.5 m of each other become one stack, moving or not:
    /// the smaller flies into the bigger. Keeps piles of mined blocks down to a few items.
    /// </summary>
    private void Merge()
    {
        var candidates = _entities.Values.Where(e => e.Age > MergeMinAge).ToList();
        foreach (var group in candidates.GroupBy(e => e.Stack.Item))
        {
            // Bigger stacks absorb smaller ones; between equals, the one lying still stays put.
            var items = group.OrderByDescending(e => e.Stack.Count).ThenByDescending(e => e.Resting).ThenBy(e => e.NetId).ToList();
            for (var i = 0; i < items.Count; i++)
            {
                var a = items[i];
                if (!_entities.ContainsKey(a.NetId))
                    continue;
                var max = a.Stack.MaxStack(_content);
                for (var j = i + 1; j < items.Count && a.Stack.Count < max; j++)
                {
                    var b = items[j];
                    if (!_entities.ContainsKey(b.NetId) || !a.Stack.CanStackWith(b.Stack) ||
                        a.Position.DistanceTo(b.Position) > MergeDistance)
                        continue;
                    var move = Math.Min(max - a.Stack.Count, b.Stack.Count);
                    ChangeStack(a, a.Stack.WithCount(a.Stack.Count + move));
                    a.Age = Math.Min(a.Age, b.Age);
                    if (move >= b.Stack.Count)
                        MergeInto(b, a);
                    else
                        ChangeStack(b, b.Stack.WithCount(b.Stack.Count - move));
                }
            }
        }
    }

    private void ChangeStack(ItemEntity e, ItemStack stack)
    {
        e.SetStack(stack);
        if (Networked)
            Rpc(MethodName.ItemStackChanged, e.NetId, EncodeStack(stack));
    }

    /// <summary>Removes an item that merged into another, showing it fly into that one.</summary>
    private void MergeInto(ItemEntity from, ItemEntity into)
    {
        if (!_entities.Remove(from.NetId))
            return;
        if (Draw)
        {
            var last = into.Position;
            StartFlight(from.Position, from.Quaternion, from.Stack,
                () => IsInstanceValid(into) ? last = into.Position : last, sound: false);
        }
        from.QueueFree();
        if (Networked)
            Rpc(MethodName.ItemMerged, from.NetId, into.NetId);
    }

    /// <summary>Removes an item; if a player picked it up, it flies into them first.</summary>
    public void Remove(int id, long picker)
    {
        if (!_entities.Remove(id, out var e))
            return;
        if (Draw && picker != 0)
            StartFlight(e.Position, e.Quaternion, e.Stack, () => PlayerCenter(picker), sound: true);
        e.QueueFree();
        if (Networked)
            Rpc(MethodName.ItemRemoved, id, picker);
    }

    private void SendPoses()
    {
        var moving = new List<ItemEntity>();
        var settled = new List<ItemEntity>();
        foreach (var e in _entities.Values)
        {
            if (!e.Resting)
            {
                moving.Add(e);
                e.SentResting = false;
            }
            else if (!e.SentResting)
            {
                settled.Add(e);
                e.SentResting = true;
            }
        }
        if (moving.Count > 0)
            Rpc(MethodName.ItemPoses, Ids(moving), Positions(moving), Rotations(moving));
        if (settled.Count > 0)
            Rpc(MethodName.ItemPosesSettled, Ids(settled), Positions(settled), Rotations(settled));
    }

    private static int[] Ids(List<ItemEntity> list) => list.Select(e => e.NetId).ToArray();
    private static Vector3[] Positions(List<ItemEntity> list) => list.Select(e => e.Position).ToArray();
    private static Vector4[] Rotations(List<ItemEntity> list) => list.Select(e => Pack(e.Quaternion)).ToArray();

    /// <summary>When the ground changes, items nearby wake up and fall or settle again.</summary>
    /// <summary>Liquid reaching an item at rest wakes it, so it floats off or sinks.</summary>
    private void OnFluidsChanged(IReadOnlyCollection<BlockPos> changed)
    {
        if (!IsServer || _entities.Count == 0)
            return;
        var cells = changed as ISet<BlockPos> ?? changed.ToHashSet();
        foreach (var e in _entities.Values)
            if (e.Resting && !e.Freeze && cells.Contains(Cells.At(e.Position)))
                e.Wake();
    }

    private void OnRegionChanged(BlockPos min, BlockPos max)
    {
        if (!IsServer || _world is null)
            return;
        var low = Cells.Corner(min);
        var high = Cells.Corner(max) + Vector3.One * Cells.Size;
        foreach (var e in _entities.Values)
        {
            var p = e.Position;
            if (p.X < low.X - 2 || p.X > high.X + 2 || p.Y < low.Y - 2 || p.Y > high.Y + 2 || p.Z < low.Z - 2 || p.Z > high.Z + 2)
                continue;
            // Something placed over an item pushes it up on top of it.
            var cell = Cells.At(p);
            if (_world.IsSolid(cell))
            {
                var top = cell;
                for (var i = 0; i < 64 && _world.IsSolid(top); i++)
                    top = top.Offset(0, 1, 0);
                e.Position = p with { Y = Cells.Corner(top).Y + ItemModel.BlockSize };
            }
            e.Wake();
        }
    }

    // â”€â”€ Server: saving and joining â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    public List<DroppedItemRecord> ToRecords() =>
        _entities.Values.Select(e => new DroppedItemRecord
        {
            Stack = StackRecord.From(e.Stack, _content)!,
            X = e.Position.X, Y = e.Position.Y, Z = e.Position.Z,
            Qx = e.Quaternion.X, Qy = e.Quaternion.Y, Qz = e.Quaternion.Z, Qw = e.Quaternion.W,
            Age = e.Age,
        }).ToList();

    public void Load(IEnumerable<DroppedItemRecord> records)
    {
        foreach (var r in records)
        {
            var stack = r.Stack.ToStack(_content);
            var rotation = new Quaternion(r.Qx, r.Qy, r.Qz, r.Qw);
            if (!rotation.IsNormalized())
                rotation = Quaternion.Identity;
            Spawn(stack, new Vector3((float)r.X, (float)r.Y, (float)r.Z), rotation, Vector3.Zero, Vector3.Zero, 0, r.Age);
        }
    }

    /// <summary>Tells a joining player about every item.</summary>
    public void SendAllTo(long peer)
    {
        foreach (var e in _entities.Values)
            RpcId(peer, MethodName.ItemSpawned, e.NetId, EncodeStack(e.Stack), e.Position, Pack(e.Quaternion), (float)e.Age);
    }

    // â”€â”€ Clients â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ItemSpawned(int id, byte[] stack, Vector3 position, Vector4 rotation, float age)
    {
        if (!Draw)
            return;
        if (_views.Remove(id, out var old))
            old.QueueFree();
        var view = new ItemView { Name = $"ItemView{id}", Age = age };
        view.Model = ItemModel.Build(_content, DecodeStack(stack));
        view.AddChild(view.Model);
        view.SetPose(position, Unpack(rotation), snap: true);
        AddChild(view);
        _views[id] = view;
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void ItemPoses(int[] ids, Vector3[] positions, Vector4[] rotations) => ApplyPoses(ids, positions, rotations);

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ItemPosesSettled(int[] ids, Vector3[] positions, Vector4[] rotations) => ApplyPoses(ids, positions, rotations);

    private void ApplyPoses(int[] ids, Vector3[] positions, Vector4[] rotations)
    {
        var count = Math.Min(ids.Length, Math.Min(positions.Length, rotations.Length));
        for (var i = 0; i < count; i++)
            if (_views.TryGetValue(ids[i], out var view))
                view.SetPose(positions[i], Unpack(rotations[i]));
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ItemStackChanged(int id, byte[] stack)
    {
        if (_views.TryGetValue(id, out var view) && view.Model is not null)
            ItemModel.Fill(view.Model, _content, DecodeStack(stack));
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ItemRemoved(int id, long picker)
    {
        if (!_views.Remove(id, out var view))
            return;
        if (picker != 0 && PlayerCenter(picker) is not null)
        {
            view.FlyTo(() => PlayerCenter(picker));
            PlayPickup(view.Position);
        }
        else
            view.QueueFree();
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ItemMerged(int id, int into)
    {
        if (!_views.Remove(id, out var view))
            return;
        if (!_views.TryGetValue(into, out var target))
        {
            view.QueueFree();
            return;
        }
        var last = target.Position;
        view.FlyTo(() => IsInstanceValid(target) ? last = target.Position : last);
    }

    public override void _Process(double delta)
    {
        foreach (var view in _views.Values)
            if (view.Model is not null)
                view.Model.Visible = !Blinking(view.Age);
    }

    private void StartFlight(Vector3 position, Quaternion rotation, ItemStack stack, Func<Vector3?> target, bool sound)
    {
        var view = new ItemView();
        view.Model = ItemModel.Build(_content, stack);
        view.AddChild(view.Model);
        view.SetPose(position, rotation, snap: true);
        AddChild(view);
        view.FlyTo(target);
        if (sound)
            PlayPickup(position);
    }

    /// <summary>The pickup pop, its pitch varied a little each time so repeats don't grate.</summary>
    private void PlayPickup(Vector3 position) => Sounds.PlayAt(this, position, Sounds.ItemPickup, 0.85f, 1.35f);

    // â”€â”€ Encoding â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    private static Vector4 Pack(Quaternion q) => new(q.X, q.Y, q.Z, q.W);
    private static Quaternion Unpack(Vector4 v) => new Quaternion(v.X, v.Y, v.Z, v.W).Normalized();

    private static byte[] EncodeStack(ItemStack stack)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory))
            InventoryCodec.WriteStack(writer, stack);
        return memory.ToArray();
    }

    private ItemStack DecodeStack(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data));
        return InventoryCodec.ReadStack(reader, _content);
    }
}
