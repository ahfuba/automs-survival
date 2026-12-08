using Automs.Core.Content;
using Automs.Core.World;

namespace Automs.Core.Fluids;

/// <summary>
/// Moves liquids, conserving them: what flows out of one cell flows into another. Server only;
/// clients are sent the cells that changed.
/// </summary>
/// <remarks>
/// <para>Each step looks only at <em>active</em> cells: ones that changed, or next to a change (a
/// block dug out beside a lake, water poured from a bucket). A cell that moved nothing goes to
/// sleep, so a calm sea or a settled pond costs nothing. At most <see cref="Budget"/> cells are
/// looked at in a step; the rest wait for the next, so one big flood can't stall the server.</para>
/// <para>In a step a liquid first falls into the cell below as far as it has room, then levels
/// out with its lower neighbours on the four sides (sharing what they hold between them). Below
/// <see cref="FluidType.MinSpread"/> it stops spreading on flat ground and stays a puddle, but
/// still runs off any edge; thin water puddles slowly dry up. Thick liquids move only every few
/// steps (<see cref="FluidType.FlowEvery"/>).</para>
/// <para>The generated sea is a reservoir (<see cref="Generation.TerrainGenerator.IsSea"/>): a sea
/// cell that loses water is topped up, so the sea never drains, and digging into it floods.</para>
/// <para>Where two fluids that react meet (lava and water), the reacting one sets into a block,
/// and some of the other boils away. A solid block put into a liquid pushes it out into the
/// cells around (<see cref="VoxelWorld.FluidDisplaced"/>).</para>
/// <para><b>Rivers</b> (<see cref="Generation.TerrainGenerator.RiverAt"/>) flow for real: water runs
/// down their channels from step to step, so a dam holds it back and the river below it runs dry.
/// Only what is loaded is simulated, so the river's ends there stand in for the rest of it: where
/// it comes in from an unloaded chunk, or rises at a spring, it is kept full to its generated
/// level; where it goes out into an unloaded chunk, what stands over that level runs away. Water
/// that reaches the sea joins it (the sea is a reservoir: it doesn't rise).</para>
/// <para>Not yet: pressure (water rising up the other side of a U-bend), currents carried from
/// one step to the next, gases.</para>
/// </remarks>
public sealed class FluidSimulation
{
    /// <summary>Thin puddles lose a litre every this many steps (40 L: half a minute at 20 steps a second).</summary>
    private const int EvaporateEvery = 15;

    /// <summary>What a reaction boils away from the other fluid (litres).</summary>
    private const int Boils = 200;

    private static readonly BlockPos[] Sides = [new(1, 0, 0), new(0, 0, 1), new(-1, 0, 0), new(0, 0, -1)];
    private static readonly BlockPos[] Around = [new(0, 1, 0), new(0, -1, 0), new(1, 0, 0), new(-1, 0, 0), new(0, 0, 1), new(0, 0, -1)];

    private readonly VoxelWorld _world;
    private readonly GameContent _content;
    private readonly byte _water;
    private readonly int _seaLevel;
    private HashSet<BlockPos> _active = [];
    private readonly List<BlockPos> _batch = [];
    private readonly List<BlockPos> _changed = [];
    private readonly HashSet<BlockPos> _changedSet = [];
    private readonly Queue<(BlockPos Pos, Fluid Fluid)> _displaced = new();
    private readonly List<(BlockPos Pos, Fluid Fluid)> _pending = [];

    /// <summary>Where a river enters or leaves what is loaded (or rises): kept full, or drained, every step.</summary>
    private readonly Dictionary<BlockPos, RiverEnd> _riverEnds = [];
    private readonly Dictionary<ChunkPos, List<BlockPos>> _riverEndsByChunk = [];
    private readonly System.Collections.Concurrent.ConcurrentQueue<(ChunkPos Pos, bool Added)> _chunkEvents = new();

    /// <summary>A river's end in what is loaded: fed to its level (where it comes in, or a spring), or drained to it (where it goes out).</summary>
    private readonly record struct RiverEnd(bool Feed, int Level);

    /// <summary>
    /// Where a river comes in: how high it stands there now (cells over its generated level) and
    /// how much it has been taking (litres a step, smoothed). Dammed below, it takes nothing, and
    /// then the river beyond backs up: it rises a cell at a time, filling the reservoir behind the dam.
    /// </summary>
    private sealed class Inlet
    {
        public int Rise;
        public double Intake = 50;
        public int Took;
        public int Quiet;
    }

    private readonly Dictionary<(int X, int Z), Inlet> _inlets = [];

    /// <summary>How far a dammed river can back up where it comes in (cells).</summary>
    private const int MaxBackwater = 6 * Grid.CellsPerMeter;

    public FluidSimulation(VoxelWorld world)
    {
        _world = world;
        _content = world.Content;
        _water = _content.FluidId(BaseFluids.WaterId);
        _seaLevel = world.Topology.Settings.SeaLevel;
        SetBlock = (pos, id) => _world.SetBlock(pos, id, worked: false);
        _world.RegionChanged += OnRegionChanged;
        _world.FluidDisplaced += OnDisplaced;
        _world.ChunkAdded += OnChunkAdded;
        _world.ChunkRemoved += OnChunkRemoved;
        foreach (var pos in _world.LoadedPositions)
            _chunkEvents.Enqueue((pos, true));
    }

    /// <summary>The most cells looked at in one step.</summary>
    public int Budget { get; set; } = 30_000;

    /// <summary>Steps taken.</summary>
    public long Tick { get; private set; }

    /// <summary>Cells waiting to be looked at.</summary>
    public int ActiveCount => _active.Count;

    /// <summary>Litres that rivers have brought into what is loaded, carried out of it, and poured into the sea.</summary>
    public long RiverIn { get; private set; }
    public long RiverOut { get; private set; }
    public long IntoSea { get; private set; }

    /// <summary>Cells where a river comes into or leaves what is loaded, or rises at a spring.</summary>
    public int RiverEndCount => _riverEnds.Count;

    /// <summary>
    /// How a reaction puts a block in (lava setting into rock). The server sets it for everyone;
    /// by default it just goes into the world.
    /// </summary>
    public Action<BlockPos, ushort> SetBlock { get; set; }

    public void Detach()
    {
        _world.RegionChanged -= OnRegionChanged;
        _world.FluidDisplaced -= OnDisplaced;
        _world.ChunkAdded -= OnChunkAdded;
        _world.ChunkRemoved -= OnChunkRemoved;
    }

    /// <summary>Makes a cell and its six neighbours look again next step.</summary>
    public void WakeAround(BlockPos pos)
    {
        _active.Add(pos);
        foreach (var d in Around)
            _active.Add(new BlockPos(pos.X + d.X, pos.Y + d.Y, pos.Z + d.Z));
    }

    /// <summary>
    /// Adds fluid to a cell as far as it has room (a bucket poured out). Returns how much went in.
    /// </summary>
    public int Pour(BlockPos pos, byte type, int amount)
    {
        if (!Holds(pos, type, out var there))
            return 0;
        var added = Math.Min(amount, Fluid.Full - there.Amount);
        if (added <= 0)
            return 0;
        if (_world.SetFluid(pos, Fluid.Of(type, there.Amount + added)))
            WakeAround(pos);
        return added;
    }

    /// <summary>
    /// Takes up to <paramref name="amount"/> of a fluid from a cell and the connected cells of it
    /// nearest to it (a bucket filled). Returns the fluid and how much was taken.
    /// </summary>
    public (byte Type, int Taken) Take(BlockPos pos, int amount)
    {
        var start = _world.PeekFluid(pos);
        if (start.IsEmpty)
            return (0, 0);
        var type = start.Type;
        var taken = 0;
        var changed = new List<BlockPos>();
        var seen = new HashSet<BlockPos> { pos };
        var queue = new Queue<BlockPos>();
        queue.Enqueue(pos);
        while (queue.Count > 0 && taken < amount && seen.Count < 64)
        {
            var at = queue.Dequeue();
            var fluid = _world.PeekFluid(at);
            if (fluid.Type != type)
                continue;
            var take = Math.Min(fluid.Amount, amount - taken);
            taken += take;
            if (_world.WriteFluid(at, Fluid.Of(type, fluid.Amount - take)))
                changed.Add(at);
            foreach (var d in Around)
            {
                var next = new BlockPos(at.X + d.X, at.Y + d.Y, at.Z + d.Z);
                if (seen.Add(next))
                    queue.Enqueue(next);
            }
        }
        foreach (var at in changed)
            WakeAround(at);
        _world.RaiseFluids(changed);
        return (type, taken);
    }

    /// <summary>
    /// One step. Returns the cells whose fluid changed (also raised as
    /// <see cref="VoxelWorld.FluidsChanged"/>); the list is reused by the next step.
    /// </summary>
    public IReadOnlyList<BlockPos> Step()
    {
        Tick++;
        _changed.Clear();
        _changedSet.Clear();

        while (_displaced.TryDequeue(out var displaced))
            PutBack(displaced.Pos, displaced.Fluid);
        UpdateRiverEnds();
        foreach (var end in _riverEnds.Keys)
            _active.Add(end);

        // The cells to look at this step: lowest first, so what falls makes room before what's
        // above it moves; across a layer the order flips each step so nothing drifts one way.
        _batch.Clear();
        foreach (var pos in _active)
        {
            if (_batch.Count >= Budget)
                break;
            _batch.Add(pos);
        }
        foreach (var pos in _batch)
            _active.Remove(pos);
        var flip = (Tick & 1) == 0 ? 1 : -1;
        _batch.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X != b.X ? flip * a.X.CompareTo(b.X) : flip * a.Z.CompareTo(b.Z));
        foreach (var pos in _batch)
            Update(pos);

        Backwater();
        _world.RaiseFluids(_changed);
        return _changed;
    }

    /// <summary>Inlets that take no water (the river is dammed below) back up; ones that take plenty settle back.</summary>
    private void Backwater()
    {
        foreach (var inlet in _inlets.Values)
        {
            inlet.Intake = inlet.Intake * 0.98 + inlet.Took * 0.02;
            var took = inlet.Took;
            inlet.Took = 0;
            if (took == 0)
            {
                // Nothing at all for half a minute: it is dammed below.
                if (++inlet.Quiet >= 600 && inlet.Rise < MaxBackwater)
                {
                    inlet.Rise++;
                    inlet.Quiet = 0;
                }
            }
            else
            {
                inlet.Quiet = 0;
                if (inlet.Rise > 0 && inlet.Intake > 30 && Tick % 200 == 0)
                    inlet.Rise--;
            }
        }
    }

    private void Update(BlockPos pos)
    {
        var fluid = _world.PeekFluid(pos);
        if (_riverEnds.Count > 0 && _riverEnds.TryGetValue(pos, out var end) && (fluid.IsEmpty || fluid.Type == _water))
        {
            var inlet = end.Feed ? _inlets.GetValueOrDefault((pos.X, pos.Z)) : null;
            if (end.Feed && pos.Y <= end.Level + (inlet?.Rise ?? 0) && fluid.Amount < Fluid.Full && Holds(pos, _water, out _))
            {
                RiverIn += Fluid.Full - fluid.Amount;
                if (inlet is not null)
                    inlet.Took += Fluid.Full - fluid.Amount;
                Set(pos, fluid = Fluid.Of(_water, Fluid.Full)); // more of the river coming in
            }
            else if (!end.Feed && pos.Y > end.Level && !fluid.IsEmpty)
            {
                RiverOut += fluid.Amount;
                Set(pos, Fluid.None); // running on, out of what is loaded
                return;
            }
        }
        if (fluid.IsEmpty)
        {
            // An emptied cell of the sea fills again.
            if (_world.Generator.IsSea(pos.X, pos.Y, pos.Z) && Holds(pos, _water, out _))
                Set(pos, Fluid.Of(_water, Fluid.Full));
            return;
        }
        var type = fluid.Type;
        if (React(pos, fluid))
            return;
        var kind = _content.FluidType(type);
        if (Tick % kind.FlowEvery != 0)
        {
            _active.Add(pos); // thick: moves on a later step
            return;
        }
        var amount = fluid.Amount;

        // The sea tops itself up.
        if (type == _water && amount < Fluid.Full && _world.Generator.IsSea(pos.X, pos.Y, pos.Z))
        {
            amount = Fluid.Full;
            Set(pos, Fluid.Of(type, amount));
        }

        // Water that comes down onto the sea joins it.
        if (type == _water && pos.Y == _seaLevel + 1 && _world.Generator.IsSea(pos.X, pos.Y - 1, pos.Z)
            && _world.PeekFluid(new BlockPos(pos.X, pos.Y - 1, pos.Z)).Amount >= Fluid.Full)
        {
            IntoSea += amount;
            Set(pos, Fluid.None);
            return;
        }

        // Down, as far as there's room.
        var below = new BlockPos(pos.X, pos.Y - 1, pos.Z);
        if (Holds(below, type, out var under) && under.Amount < Fluid.Full)
        {
            var move = Math.Min(amount, Fluid.Full - under.Amount);
            amount -= move;
            Set(below, Fluid.Of(type, under.Amount + move));
            Set(pos, Fluid.Of(type, amount));
            if (amount == 0)
                return;
        }

        // On top of the same fluid: wait while the layer under it can still spread (it drains
        // from below, as a column of water would), so a tall pour fills a basin from the bottom
        // instead of running over its rim. A layer that is all but full doesn't hold it up: a river
        // whose bed layer has settled a hair under full (drained below a dam that was opened again)
        // would otherwise only seep on through it, by the few litres the bed layer's cells differ.
        if (Holds(below, type, out under) && !under.IsEmpty)
        {
            foreach (var d in Sides)
                if (Holds(new BlockPos(below.X + d.X, below.Y, below.Z + d.Z), type, out var beside) && beside.Amount < Fluid.Full - kind.MinSpread)
                {
                    _active.Add(pos);
                    return;
                }
        }

        // Sideways. Neighbours in a turning order, so nothing always goes the same way first.
        var start = (int)(Tick % 4);
        if (amount < kind.MinSpread)
        {
            // A thin film only runs off an edge, all of it.
            for (var k = 0; k < 4; k++)
            {
                var d = Sides[(start + k) % 4];
                var side = new BlockPos(pos.X + d.X, pos.Y, pos.Z + d.Z);
                if (Holds(side, type, out var there) && there.Amount + amount <= Fluid.Full
                    && Holds(new BlockPos(side.X, side.Y - 1, side.Z), type, out var drop) && drop.Amount < Fluid.Full)
                {
                    Set(side, Fluid.Of(type, there.Amount + amount));
                    Set(pos, Fluid.None);
                    return;
                }
            }
            if (kind.Evaporates && _world.PeekFluid(new BlockPos(pos.X, pos.Y + 1, pos.Z)).IsEmpty)
            {
                // A puddle dries up, slowly.
                if ((Tick + (pos.X * 7 + pos.Z * 13)) % EvaporateEvery == 0)
                    Set(pos, Fluid.Of(type, amount - 1));
                else
                    _active.Add(pos);
            }
            return;
        }

        // Level out with the lower neighbours: share what this cell and they hold evenly.
        Span<int> levels = stackalloc int[4];
        Span<bool> lower = stackalloc bool[4];
        var total = amount;
        var count = 1;
        for (var k = 0; k < 4; k++)
        {
            var d = Sides[(start + k) % 4];
            if (Holds(new BlockPos(pos.X + d.X, pos.Y, pos.Z + d.Z), type, out var there) && there.Amount < amount)
            {
                levels[k] = there.Amount;
                lower[k] = true;
            }
        }
        // Only those below the shared level take part (a nearly full neighbour shouldn't pull the level up).
        for (var changed = true; changed;)
        {
            changed = false;
            total = amount;
            count = 1;
            for (var k = 0; k < 4; k++)
                if (lower[k])
                {
                    total += levels[k];
                    count++;
                }
            var level = total / count;
            for (var k = 0; k < 4; k++)
                if (lower[k] && levels[k] >= level)
                {
                    lower[k] = false;
                    changed = true;
                }
        }
        var share = total / count;
        if (count == 1 || share >= amount)
            return; // level already
        for (var k = 0; k < 4; k++)
        {
            if (!lower[k] || share - levels[k] <= 0)
                continue;
            var d = Sides[(start + k) % 4];
            var side = new BlockPos(pos.X + d.X, pos.Y, pos.Z + d.Z);
            amount -= share - levels[k];
            Set(side, Fluid.Of(type, share));
        }
        Set(pos, Fluid.Of(type, amount));
    }

    /// <summary>
    /// Whether a fluid meeting another sets into a block here (lava touching water). The one with
    /// the reaction sets; the other loses some (boiled off). Returns true if this cell changed.
    /// </summary>
    private bool React(BlockPos pos, Fluid fluid)
    {
        var (other, _, _) = _content.FluidReaction(fluid.Type);
        foreach (var d in Around)
        {
            var next = new BlockPos(pos.X + d.X, pos.Y + d.Y, pos.Z + d.Z);
            var there = _world.PeekFluid(next);
            if (there.IsEmpty || there.Type == fluid.Type)
                continue;
            if (other != 0 && there.Type == other)
            {
                Solidify(pos, fluid);
                Set(next, Fluid.Of(there.Type, there.Amount - Boils));
                return true;
            }
            if (_content.FluidReaction(there.Type).Other == fluid.Type)
            {
                Solidify(next, there);
                Set(pos, Fluid.Of(fluid.Type, fluid.Amount - Boils));
                return true;
            }
        }
        return false;
    }

    private void Solidify(BlockPos pos, Fluid fluid)
    {
        var (_, full, shallow) = _content.FluidReaction(fluid.Type);
        Set(pos, Fluid.None);
        SetBlock(pos, fluid.Amount >= Fluid.Full / 2 ? full : shallow);
    }

    /// <summary>
    /// Fluid pushed out by a block put in its place: into the nearest cells with room, above first
    /// (as it would be squeezed up), then beside, then below.
    /// </summary>
    private void PutBack(BlockPos from, Fluid fluid)
    {
        var left = fluid.Amount;
        var seen = new HashSet<BlockPos> { from };
        var queue = new Queue<BlockPos>();
        queue.Enqueue(from);
        while (queue.Count > 0 && left > 0 && seen.Count < 256)
        {
            var at = queue.Dequeue();
            foreach (var d in Around)
            {
                var next = new BlockPos(at.X + d.X, at.Y + d.Y, at.Z + d.Z);
                if (!seen.Add(next) || !Holds(next, fluid.Type, out var there))
                    continue;
                var put = Math.Min(left, Fluid.Full - there.Amount);
                if (put > 0)
                {
                    Set(next, Fluid.Of(fluid.Type, there.Amount + put));
                    left -= put;
                }
                queue.Enqueue(next);
                if (left == 0)
                    break;
            }
        }
    }

    /// <summary>Whether a cell can take this fluid: loaded, not solid, and empty or holding the same fluid.</summary>
    private bool Holds(BlockPos pos, byte type, out Fluid there)
    {
        there = Fluid.None;
        if (!_world.Topology.Contains(pos))
            return false;
        var canonical = _world.Topology.Canonicalize(pos);
        if (!_world.TryGetChunk(_world.Topology.ChunkOf(canonical), out var chunk))
            return false; // never flow into chunks nobody has loaded
        var (x, y, z) = _world.Topology.LocalInChunk(canonical);
        if (_content.IsSolid(chunk.Get(x, y, z)))
            return false;
        there = chunk.GetFluid(x, y, z);
        return there.IsEmpty || there.Type == type;
    }

    private void Set(BlockPos pos, Fluid fluid)
    {
        if (!_world.WriteFluid(pos, fluid))
            return;
        if (_changedSet.Add(pos))
            _changed.Add(pos);
        WakeAround(pos);
    }

    private void OnRegionChanged(BlockPos min, BlockPos max)
    {
        // Something dug or built: fluids next to it may move now.
        if ((long)(max.X - min.X + 3) * (max.Y - min.Y + 3) * (max.Z - min.Z + 3) > 200_000)
            return; // a huge edit (not something players do near water); leave it
        for (var y = min.Y - 1; y <= max.Y + 1; y++)
        for (var z = min.Z - 1; z <= max.Z + 1; z++)
        for (var x = min.X - 1; x <= max.X + 1; x++)
        {
            var pos = new BlockPos(x, y, z);
            if (!_world.PeekFluid(pos).IsEmpty || (x >= min.X && x <= max.X && y >= min.Y && y <= max.Y && z >= min.Z && z <= max.Z))
                _active.Add(pos);
        }
    }

    private void OnDisplaced(BlockPos pos, Fluid fluid) => _displaced.Enqueue((pos, fluid));

    private void OnChunkAdded(ChunkPos pos) => _chunkEvents.Enqueue((pos, true));

    private void OnChunkRemoved(ChunkPos pos) => _chunkEvents.Enqueue((pos, false));

    /// <summary>
    /// After chunks came or went: where rivers now enter and leave what is loaded, around them;
    /// and the rivers in a chunk that came start to flow.
    /// </summary>
    private void UpdateRiverEnds()
    {
        if (_chunkEvents.IsEmpty)
            return;
        var touched = new HashSet<ChunkPos>();
        var added = new HashSet<ChunkPos>();
        while (_chunkEvents.TryDequeue(out var e))
        {
            touched.Add(e.Pos);
            touched.Add(e.Pos with { X = e.Pos.X + 1 });
            touched.Add(e.Pos with { X = e.Pos.X - 1 });
            touched.Add(e.Pos with { Z = e.Pos.Z + 1 });
            touched.Add(e.Pos with { Z = e.Pos.Z - 1 });
            touched.Add(e.Pos with { Y = e.Pos.Y + 1 });
            touched.Add(e.Pos with { Y = e.Pos.Y - 1 });
            if (e.Added)
                added.Add(e.Pos);
            else
                added.Remove(e.Pos);
        }
        foreach (var chunk in touched)
        {
            if (_riverEndsByChunk.Remove(chunk, out var old))
                foreach (var cell in old)
                {
                    _riverEnds.Remove(cell);
                    _inlets.Remove((cell.X, cell.Z));
                }
            if (_world.TryGetChunk(chunk, out _))
                FindRiverEnds(chunk, added.Contains(chunk));
        }
    }

    private static readonly (int X, int Z)[] Sides2 = [(1, 0), (-1, 0), (0, 1), (0, -1)];

    private bool Loaded(int x, int y, int z) =>
        _world.TryGetChunk(_world.Topology.ChunkOf(_world.Topology.Canonicalize(new BlockPos(x, y, z))), out _);

    private void FindRiverEnds(ChunkPos chunk, bool wake)
    {
        var size = _world.ChunkSize;
        int x0 = chunk.X * size, y0 = chunk.Y * size, z0 = chunk.Z * size;
        var generator = _world.Generator;
        if (!generator.RiversNear(x0 + size / 2, z0 + size / 2, size))
            return;
        List<BlockPos>? ends = null;
        for (var z = z0; z < z0 + size; z++)
        for (var x = x0; x < x0 + size; x++)
        {
            var edge = x == x0 || z == z0 || x == x0 + size - 1 || z == z0 + size - 1;
            if (!edge && !wake && !generator.RiversNear(x, z, 0))
                continue;
            if (generator.RiverAt(x, z) is not { } river)
                continue;
            if (river.Level + 2 < y0 - size || river.Bed + 1 >= y0 + size)
                continue; // not in this chunk's layer, or the one under it
            if (wake && river.Level >= y0 && river.Level < y0 + size)
                WakeAround(new BlockPos(x, river.Level, z));

            // Which way the loaded part ends here, if it does: coming from unloaded chunks (beside
            // it upstream, or above it, where its surface is) feeds it; going on into unloaded ones
            // (beside it downstream, or under it) drains it. A spring always feeds it.
            var feed = river.Spring || river.Level >= y0 + size && !Loaded(x, river.Level, z);
            var drain = river.Level < y0 && !Loaded(x, y0 - 1, z);
            if (edge && river.Level >= y0)
                foreach (var (dx, dz) in Sides2)
                {
                    int nx = x + dx, nz = z + dz;
                    if (nx >= x0 && nx < x0 + size && nz >= z0 && nz < z0 + size || Loaded(nx, Math.Min(river.Level, y0 + size - 1), nz))
                        continue;
                    var along = dx * river.DirX + dz * river.DirZ;
                    if (along < -0.25f)
                        feed = true;
                    else if (along > 0.25f)
                        drain = true;
                }
            if (!feed && !drain)
                continue;
            int from = feed ? river.Bed + 1 : river.Level + 1, to = feed ? river.Level + MaxBackwater : river.Level + 2;
            if (feed)
                _inlets.TryAdd((x, z), new Inlet());
            if (!feed)
                from = Math.Max(from, y0); // under a chunk that isn't loaded: its bottom layer
            for (var y = Math.Max(from, y0); y <= Math.Min(to, y0 + size - 1); y++)
            {
                var cell = new BlockPos(x, y, z);
                _riverEnds[cell] = new RiverEnd(feed, river.Level);
                (ends ??= []).Add(cell);
            }
        }
        if (ends is not null)
            _riverEndsByChunk[chunk] = ends;
    }
}
