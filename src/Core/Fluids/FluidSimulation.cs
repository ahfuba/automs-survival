using Automs.Core.Content;
using Automs.Core.World;

namespace Automs.Core.Fluids;

/// <summary>
/// Moves liquids by Minecraft-like rules, with a few additions. Server only; clients are sent
/// the cells that changed.
/// </summary>
/// <remarks>
/// <para><b>Sources and flow.</b> A source block holds still and feeds the flow round it. Flowing
/// liquid falls straight down, and over solid ground (or the surface of a pool) spreads
/// sideways, one level weaker a block (<see cref="FluidType.Reach"/>: water 7 blocks, lava 3),
/// towards the nearest drop if one is within four blocks. Take the source away and the flow
/// dries up behind it.</para>
/// <para><b>Natural and placed water.</b> Seas, lakes and rivers are natural sources and never
/// run out. Water a player places is finite. A flowing cell between two natural sources becomes
/// one (the sea fills a trench dug into its shore); placed water never multiplies.</para>
/// <para><b>Pressure.</b> Placed water finds its level: an open cell joined to placed sources
/// that stand higher takes the highest of them, so a heap settles into a pool and water rises
/// up the far side of a U-bend to the height it started from. Water moves, it's never made.</para>
/// <para><b>Currents</b> come from the flow itself (<see cref="FluidFlow"/>).</para>
/// <para>Only <em>active</em> cells are looked at, at most <see cref="Budget"/> a step. A liquid
/// spreads every <see cref="FluidType.FlowEvery"/> steps. Lava meeting water sets: the block
/// from a lava source, the shallow block from flowing lava.</para>
/// </remarks>
public sealed class FluidSimulation
{
    private static readonly BlockPos[] Sides = [new(1, 0, 0), new(0, 0, 1), new(-1, 0, 0), new(0, 0, -1)];
    private static readonly BlockPos[] Around = [new(0, 1, 0), new(0, -1, 0), new(1, 0, 0), new(-1, 0, 0), new(0, 0, 1), new(0, 0, -1)];

    private const int DropSearch = 4;
    private const int PressureSearch = 512;

    private readonly VoxelWorld _world;
    private readonly GameContent _content;
    private readonly HashSet<BlockPos> _active = [];
    private readonly List<BlockPos> _batch = [];
    private readonly List<BlockPos> _changed = [];
    private readonly HashSet<BlockPos> _changedSet = [];

    public FluidSimulation(VoxelWorld world)
    {
        _world = world;
        _content = world.Content;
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

    /// <summary>How a reaction puts a block in (lava setting into rock).</summary>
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
            _active.Add(Add(pos, d));
    }

    /// <summary>
    /// Pours a bucket into a cell: a source of placed (finite) liquid, if the cell is open and holds
    /// no source already. Returns how much went in (a full bucket, or nothing).
    /// </summary>
    public int Pour(BlockPos pos, byte type, int amount)
    {
        if (amount < Fluid.Full || !Holds(pos, type, out var there) || there.IsSource)
            return 0;
        _changed.Clear();
        _changedSet.Clear();
        Set(pos, Fluid.Source(type));
        _world.RaiseFluids(_changed);
        return Fluid.Full;
    }

    /// <summary>
    /// Fills a bucket from a source at or next to a cell. Placed liquid is used up; natural
    /// liquid never runs out. Flowing liquid can't be scooped up.
    /// </summary>
    public (byte Type, int Taken) Take(BlockPos pos, int amount)
    {
        if (amount < Fluid.Full)
            return (0, 0);
        for (var i = -1; i < Around.Length; i++)
        {
            var at = i < 0 ? pos : Add(pos, Around[i]);
            var fluid = _world.PeekFluid(at);
            if (!fluid.IsSource)
                continue;
            if (!fluid.IsNatural)
            {
                _changed.Clear();
                _changedSet.Clear();
                Set(at, Fluid.None);
                _world.RaiseFluids(_changed);
            }
            return (fluid.Type, Fluid.Full);
        }
        return (0, 0);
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

        _batch.Clear();
        foreach (var pos in _active)
        {
            if (_batch.Count >= Budget)
                break;
            _batch.Add(pos);
        }
        foreach (var pos in _batch)
            _active.Remove(pos);
        // Lowest first, so a column falls before what is beside it spreads.
        _batch.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X != b.X ? a.X.CompareTo(b.X) : a.Z.CompareTo(b.Z));
        foreach (var pos in _batch)
            Update(pos);

        _world.RaiseFluids(_changed);
        return _changed;
    }

    private void Update(BlockPos pos)
    {
        if (!Loaded(pos, out var solid) || solid)
            return;
        var here = _world.PeekFluid(pos);
        if (!here.IsEmpty && React(pos, here))
            return;
        var type = here.IsEmpty ? IncomingType(pos) : here.Type;
        if (type == 0)
            return;
        var kind = _content.FluidType(type);
        if (Tick % kind.FlowEvery != 0)
        {
            _active.Add(pos); // spreads on a later step
            return;
        }
        if (here.IsSource)
        {
            if (!here.IsNatural)
                SettleDown(pos, here);
            return;
        }
        if (Pressure(pos, type))
            return;
        var next = Desired(pos, type, kind);
        if (next != here)
            Set(pos, next);
    }

    /// <summary>What an open cell that isn't a source should hold, from what feeds it.</summary>
    private Fluid Desired(BlockPos pos, byte type, FluidType kind)
    {
        if (_world.PeekFluid(Add(pos, Around[0])).Type == type)
            return Fluid.Flowing(type, Fluid.MaxFlow, falling: true);

        var step = Math.Max(1, 8 / (kind.Reach + 1));
        int best = 0, natural = 0;
        foreach (var d in Sides)
        {
            var from = Add(pos, d);
            var f = _world.PeekFluid(from);
            if (f.Type != type)
                continue;
            if (f.IsSource && f.IsNatural)
                natural++;
            if (Supported(from, type) && Prefers(from, type, new BlockPos(-d.X, 0, -d.Z)))
                best = Math.Max(best, f.FlowLevel - step);
        }
        if (natural >= 2 && Supported(pos, type))
            return Fluid.Source(type, natural: true);
        return best > 0 ? Fluid.Flowing(type, Math.Min(best, Fluid.MaxFlow)) : Fluid.None;
    }

    /// <summary>Whether what is under a cell holds liquid up: a solid block, a source of the same liquid, or another liquid.</summary>
    private bool Supported(BlockPos pos, byte type)
    {
        var below = Add(pos, Around[1]);
        if (!Loaded(below, out var solid) || solid)
            return true;
        var f = _world.PeekFluid(below);
        return f.Type == type ? f.IsSource : !f.IsEmpty;
    }

    /// <summary>Whether liquid spreading from a cell goes this way: towards the nearest drop, or every way if there is none.</summary>
    private bool Prefers(BlockPos from, byte type, BlockPos towards)
    {
        Span<int> distance = stackalloc int[4];
        var nearest = int.MaxValue;
        for (var i = 0; i < 4; i++)
        {
            distance[i] = DropDistance(Add(from, Sides[i]), type);
            nearest = Math.Min(nearest, distance[i]);
        }
        if (nearest == int.MaxValue)
            return true;
        for (var i = 0; i < 4; i++)
            if (Sides[i] == towards)
                return distance[i] == nearest;
        return false;
    }

    /// <summary>Steps to the nearest open cell with nothing under it (int.MaxValue: none in reach).</summary>
    private int DropDistance(BlockPos start, byte type)
    {
        if (!Open(start, type))
            return int.MaxValue;
        var seen = new HashSet<BlockPos> { start };
        var layer = new List<BlockPos> { start };
        for (var steps = 1; steps <= DropSearch && layer.Count > 0; steps++)
        {
            var next = new List<BlockPos>();
            foreach (var at in layer)
            {
                if (Open(Add(at, Around[1]), type) && _world.PeekFluid(Add(at, Around[1])).IsEmpty)
                    return steps;
                foreach (var d in Sides)
                {
                    var n = Add(at, d);
                    if (seen.Add(n) && Open(n, type))
                        next.Add(n);
                }
            }
            layer = next;
        }
        return int.MaxValue;
    }

    /// <summary>Whether liquid could flow into a cell: loaded, not solid, holding none of another kind and no source.</summary>
    private bool Open(BlockPos pos, byte type)
    {
        if (!Loaded(pos, out var solid) || solid)
            return false;
        var f = _world.PeekFluid(pos);
        return f.IsEmpty || f.Type == type && !f.IsSource;
    }

    private byte IncomingType(BlockPos pos)
    {
        var above = _world.PeekFluid(Add(pos, Around[0]));
        if (!above.IsEmpty)
            return above.Type;
        foreach (var d in Sides)
        {
            var f = _world.PeekFluid(Add(pos, d));
            if (!f.IsEmpty)
                return f.Type;
        }
        var below = _world.PeekFluid(Add(pos, Around[1]));
        return below.IsSource && !below.IsNatural ? below.Type : (byte)0; // may be pushed up into

    }

    // ---------------------------------------------------------------- pressure (placed liquid)

    /// <summary>A placed source with open space under it falls a cell (water doesn't hang in the air).</summary>
    private void SettleDown(BlockPos pos, Fluid source)
    {
        var below = Add(pos, Around[1]);
        if (!Loaded(below, out var solid) || solid)
            return;
        var under = _world.PeekFluid(below);
        if (under.IsSource || !under.IsEmpty && under.Type != source.Type)
            return;
        Set(below, source);
        Set(pos, Fluid.None); // reflows from its neighbours next time
    }

    /// <summary>
    /// An open cell next to placed sources whose water stands higher somewhere takes the highest
    /// source: water finds its level. True if it did.
    /// </summary>
    private bool Pressure(BlockPos pos, byte type)
    {
        if (!Supported(pos, type))
            return false;
        BlockPos? start = null;
        for (var i = 1; i < Around.Length; i++) // not above: a source above pours down anyway
        {
            var n = Add(pos, Around[i]);
            var f = _world.PeekFluid(n);
            if (f.Type == type && f.IsSource && !f.IsNatural)
            {
                start = n;
                break;
            }
        }
        if (start is not { } from)
            return false;

        var seen = new HashSet<BlockPos> { from };
        var queue = new Queue<BlockPos>();
        queue.Enqueue(from);
        BlockPos? top = null;
        while (queue.Count > 0 && seen.Count < PressureSearch)
        {
            var at = queue.Dequeue();
            if (at.Y > pos.Y && (top is null || at.Y > top.Value.Y) && _world.PeekFluid(Add(at, Around[0])).Type != type)
                top = at;
            foreach (var d in Around)
            {
                var n = Add(at, d);
                if (seen.Contains(n))
                    continue;
                var f = _world.PeekFluid(n);
                if (f.Type == type && f.IsSource && !f.IsNatural)
                {
                    seen.Add(n);
                    queue.Enqueue(n);
                }
            }
        }
        if (top is not { } highest)
            return false;
        Set(highest, Fluid.None);
        Set(pos, Fluid.Source(type));
        return true;
    }

    // ---------------------------------------------------------------- reactions

    private bool React(BlockPos pos, Fluid fluid)
    {
        var (other, _, _) = _content.FluidReaction(fluid.Type);
        foreach (var d in Around)
        {
            var next = Add(pos, d);
            var there = _world.PeekFluid(next);
            if (there.IsEmpty || there.Type == fluid.Type)
                continue;
            if (other != 0 && there.Type == other)
            {
                Solidify(pos, fluid);
                return true;
            }
            if (_content.FluidReaction(there.Type).Other == fluid.Type)
                Solidify(next, there);
        }
        return false;
    }

    private void Solidify(BlockPos pos, Fluid fluid)
    {
        var (_, full, shallow) = _content.FluidReaction(fluid.Type);
        Set(pos, Fluid.None);
        SetBlock(pos, fluid.IsSource ? full : shallow);
    }

    // ---------------------------------------------------------------- cells

    private bool Holds(BlockPos pos, byte type, out Fluid there)
    {
        there = Fluid.None;
        if (!Loaded(pos, out var solid) || solid)
            return false;
        there = _world.PeekFluid(pos);
        return there.IsEmpty || there.Type == type;
    }

    private bool Loaded(BlockPos pos, out bool solid)
    {
        solid = false;
        if (!_world.Topology.Contains(pos))
            return false;
        var canonical = _world.Topology.Canonicalize(pos);
        if (!_world.TryGetChunk(_world.Topology.ChunkOf(canonical), out var chunk))
            return false;
        var (x, y, z) = _world.Topology.LocalInChunk(canonical);
        solid = _content.IsSolid(chunk.Get(x, y, z));
        return true;
    }

    private void Set(BlockPos pos, Fluid fluid)
    {
        if (!_world.WriteFluid(pos, fluid))
            return;
        if (_changedSet.Add(pos))
            _changed.Add(pos);
        WakeAround(pos);
    }

    private static BlockPos Add(BlockPos a, BlockPos d) => new(a.X + d.X, a.Y + d.Y, a.Z + d.Z);

    private void OnRegionChanged(BlockPos min, BlockPos max)
    {
        if ((long)(max.X - min.X + 3) * (max.Y - min.Y + 3) * (max.Z - min.Z + 3) > 200_000)
            return;
        for (var y = min.Y - 1; y <= max.Y + 1; y++)
        for (var z = min.Z - 1; z <= max.Z + 1; z++)
        for (var x = min.X - 1; x <= max.X + 1; x++)
            _active.Add(new BlockPos(x, y, z));
    }

    private void OnDisplaced(BlockPos pos, Fluid fluid) => WakeAround(pos);
}
