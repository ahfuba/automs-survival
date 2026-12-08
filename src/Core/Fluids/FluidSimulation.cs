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
    private HashSet<BlockPos> _active = [];
    private readonly List<BlockPos> _batch = [];
    private readonly List<BlockPos> _changed = [];
    private readonly HashSet<BlockPos> _changedSet = [];
    private readonly Queue<(BlockPos Pos, Fluid Fluid)> _displaced = new();
    private readonly List<(BlockPos Pos, Fluid Fluid)> _pending = [];

    public FluidSimulation(VoxelWorld world)
    {
        _world = world;
        _content = world.Content;
        _water = _content.FluidId(BaseFluids.WaterId);
        SetBlock = (pos, id) => _world.SetBlock(pos, id, worked: false);
        _world.RegionChanged += OnRegionChanged;
        _world.FluidDisplaced += OnDisplaced;
    }

    /// <summary>The most cells looked at in one step.</summary>
    public int Budget { get; set; } = 30_000;

    /// <summary>Steps taken.</summary>
    public long Tick { get; private set; }

    /// <summary>Cells waiting to be looked at.</summary>
    public int ActiveCount => _active.Count;

    /// <summary>
    /// How a reaction puts a block in (lava setting into rock). The server sets it for everyone;
    /// by default it just goes into the world.
    /// </summary>
    public Action<BlockPos, ushort> SetBlock { get; set; }

    public void Detach()
    {
        _world.RegionChanged -= OnRegionChanged;
        _world.FluidDisplaced -= OnDisplaced;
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

        _world.RaiseFluids(_changed);
        return _changed;
    }

    private void Update(BlockPos pos)
    {
        var fluid = _world.PeekFluid(pos);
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
        // instead of running over its rim.
        if (Holds(below, type, out under) && !under.IsEmpty)
        {
            foreach (var d in Sides)
                if (Holds(new BlockPos(below.X + d.X, below.Y, below.Z + d.Z), type, out var beside) && beside.Amount < Fluid.Full)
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
}
