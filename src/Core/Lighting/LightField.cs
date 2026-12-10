using System.Collections.Concurrent;
using Automs.Core.Content;
using Automs.Core.Fluids;
using Automs.Core.World;

namespace Automs.Core.Lighting;

/// <summary>
/// Works out the light in a chunk: sky light falling in from above and spreading into overhangs
/// and caves, and coloured light from glowing blocks and lava, each losing one level per block it
/// travels (and more through leaves, water or tinted glass) — Minecraft-style block light, in
/// red, green and blue so lamps mix their colours.
/// </summary>
/// <remarks>
/// <para>Each chunk is lit on its own from a flood fill over it and a margin of
/// <see cref="Margin"/> cells all round (as far as any light reaches), so its light is the same
/// whatever order chunks load in, and an edit relights just the chunks within that margin
/// (and, for the sky, those below it). Light is drawn, never saved or sent.</para>
/// <para>Where the sky reaches: a column is open at the top of the box if nothing that stops
/// light stands above it in the chunks in memory, and above those the land as generated
/// (<see cref="Generation.TerrainGenerator.SurfaceHeight"/>).</para>
/// </remarks>
public sealed class LightField
{
    /// <summary>How far light reaches, in cells: a level-15 light is gone 15 blocks away.</summary>
    public const int Margin = LightLevels.Max;

    private readonly VoxelWorld _world;
    private readonly int _size, _n;
    private readonly ushort[] _fluidEmit = new ushort[256], _fluidCost = new ushort[256];
    private readonly ConcurrentDictionary<(int X, int Z), short[]> _surface = new();

    public LightField(VoxelWorld world)
    {
        _world = world;
        _size = world.ChunkSize;
        if (Margin > _size)
            throw new InvalidOperationException("The light margin must fit in the neighbouring chunks.");
        _n = _size + 2 * Margin;
        for (var type = 1; type <= Fluid.MaxTypes; type++)
        {
            FluidType kind;
            try { kind = world.Content.FluidType((byte)type); }
            catch (IndexOutOfRangeException) { break; }
            if (kind is null)
                break;
            if (kind.Glows)
            {
                // Glows in its own colour, brightest channel at full.
                var (r, g, b) = kind.Color;
                var top = Math.Max(r, Math.Max(g, b));
                _fluidEmit[type] = LightLevels.Pack(0, (int)(15 * r / top), (int)(15 * g / top), (int)(15 * b / top));
                _fluidCost[type] = LightLevels.Pack(15, 15, 15, 15);
            }
            else
            {
                // Clear-ish: dims light a level a block, reds first (deep water turns blue-green).
                var dim = (int)MathF.Round(kind.Opacity * 2);
                _fluidCost[type] = LightLevels.Pack(dim, dim + 1, dim, Math.Max(0, dim - 1));
            }
        }
    }

    /// <summary>Edge of the light box <see cref="Compute"/> gives: the chunk and one cell all round.</summary>
    public int BoxSize => _size + 2;

    /// <summary>Index into <see cref="Compute"/>'s box: chunk-local cells −1 to size.</summary>
    public int BoxIndex(int x, int y, int z) => (x + 1) + BoxSize * ((y + 1) + BoxSize * (z + 1));

    // Per-thread working arrays: the flood fill touches ~100 000 cells per chunk.
    [ThreadStatic] private static ushort[]? _light, _cost;
    [ThreadStatic] private static int[]? _queue;

    /// <summary>
    /// The light of a chunk and the cells one beyond it (<see cref="BoxIndex"/>), packed as
    /// <see cref="LightLevels"/>; cells that stop light read 0. Null where it is all open sky with no
    /// glowing blocks (most chunks above the ground), which the renderer draws fully sky-lit.
    /// </summary>
    public ushort[]? Compute(ChunkPos pos)
    {
        int n = _n, n2 = n * n, volume = n2 * n;
        var light = _light ??= new ushort[volume];
        var cost = _cost ??= new ushort[volume];
        var queue = _queue ??= new int[volume * 2];
        int ox = pos.X * _size - Margin, oy = pos.Y * _size - Margin, oz = pos.Z * _size - Margin;

        var anyCost = Gather(pos, cost, light, out var anyEmit, ox, oy, oz);
        var open = SkyOpen(pos, ox, oy + n, oz);
        var allOpen = true;
        foreach (var o in open)
            allOpen &= o;
        if (!anyCost && !anyEmit && allOpen)
            return null;

        // Sky: straight down from the top of each open column, losing nothing through clear cells.
        int head = 0, tail = 0;
        for (var z = 0; z < n; z++)
        for (var x = 0; x < n; x++)
        {
            if (!open[x + n * z])
                continue;
            var level = LightLevels.Max;
            for (var y = n - 1; y >= 0 && level > 0; y--)
            {
                var i = x + n * (y + n * z);
                var c = LightLevels.Sky(cost[i]);
                if (c >= LightLevels.Max)
                    break;
                if (c > 0)
                    level = Math.Max(0, level - 1 - c);
                if (level <= LightLevels.Sky(light[i]))
                    break;
                light[i] = (ushort)((light[i] & 0x0FFF) | (level << 12));
                queue[tail++] = i;
            }
        }
        // Glowing cells were seeded by Gather.
        for (var i = 0; i < volume; i++)
            if ((light[i] & 0x0FFF) != 0)
                queue[tail++] = i;

        // Spread: every channel loses a level a step, plus what the cell it enters costs.
        Span<int> steps = [1, -1, n, -n, n2, -n2];
        while (head < tail)
        {
            var i = queue[head++];
            if (head == queue.Length)
                head = 0;
            var src = light[i];
            int x = i % n, y = i / n % n, z = i / n2;
            for (var d = 0; d < 6; d++)
            {
                var step = steps[d];
                // Stay in the box.
                if ((d == 0 && x == n - 1) || (d == 1 && x == 0) || (d == 2 && y == n - 1) || (d == 3 && y == 0) || (d == 4 && z == n - 1) || (d == 5 && z == 0))
                    continue;
                var j = i + step;
                var c = cost[j];
                if (c == 0xFFFF)
                    continue; // stops every channel
                var old = light[j];
                int sky = LightLevels.Sky(src) - 1 - LightLevels.Sky(c);
                if (d == 3 && LightLevels.Sky(src) == LightLevels.Max && LightLevels.Sky(c) == 0)
                    sky = LightLevels.Max; // full sky falls without fading
                int r = LightLevels.Red(src) - 1 - LightLevels.Red(c);
                int g = LightLevels.Green(src) - 1 - LightLevels.Green(c);
                int b = LightLevels.Blue(src) - 1 - LightLevels.Blue(c);
                if (sky <= LightLevels.Sky(old) && r <= LightLevels.Red(old) && g <= LightLevels.Green(old) && b <= LightLevels.Blue(old))
                    continue;
                light[j] = LightLevels.Pack(Math.Max(sky, LightLevels.Sky(old)), Math.Max(r, LightLevels.Red(old)),
                    Math.Max(g, LightLevels.Green(old)), Math.Max(b, LightLevels.Blue(old)));
                queue[tail++] = j;
                if (tail == queue.Length)
                    tail = 0;
            }
        }

        // The chunk and one cell round it. Cells that stop light read 0 (they darken the corners
        // where they meet open cells: ambient occlusion for free when the shader blends).
        var box = BoxSize;
        var result = new ushort[box * box * box];
        for (var z = 0; z < box; z++)
        for (var y = 0; y < box; y++)
        for (var x = 0; x < box; x++)
        {
            var i = (x + Margin - 1) + n * ((y + Margin - 1) + n * (z + Margin - 1));
            result[x + box * (y + box * z)] = cost[i] == 0xFFFF ? (ushort)0 : light[i];
        }
        return result;
    }

    /// <summary>Fills the cost of every cell in the box and seeds glowing cells; clears the light.</summary>
    private bool Gather(ChunkPos pos, ushort[] cost, ushort[] light, out bool anyEmit, int ox, int oy, int oz)
    {
        var content = _world.Content;
        var costTable = content.LightCostTable;
        var emitTable = content.LightEmitTable;
        int n = _n, size = _size;
        var anyCost = false;
        anyEmit = false;
        Array.Clear(light);
        for (var dz = -1; dz <= 1; dz++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
        {
            var at = new ChunkPos(pos.X + dx, pos.Y + dy, pos.Z + dz);
            var chunk = _world.ChunkExists(at) ? _world.GetOrGenerate(at) : null;
            // The part of this chunk inside the box, in box coordinates.
            int bx0 = Math.Max(0, at.X * size - ox), bx1 = Math.Min(n, at.X * size + size - ox);
            int by0 = Math.Max(0, at.Y * size - oy), by1 = Math.Min(n, at.Y * size + size - oy);
            int bz0 = Math.Max(0, at.Z * size - oz), bz1 = Math.Min(n, at.Z * size + size - oz);
            var uniform = chunk?.Uniform;
            var fluids = chunk?.Fluids;
            var shapes = chunk?.Shapes;
            for (var bz = bz0; bz < bz1; bz++)
            for (var bx = bx0; bx < bx1; bx++)
            {
                int lx = bx + ox - at.X * size, lz = bz + oz - at.Z * size;
                var ground = chunk is null ? SurfaceAt(bx + ox, bz + oz) : 0;
                for (var by = by0; by < by1; by++)
                {
                    var i = bx + n * (by + n * bz);
                    ushort c, e = 0;
                    if (chunk is null)
                        c = by + oy <= ground ? (ushort)0xFFFF : (ushort)0; // not in memory: the land as generated
                    else
                    {
                        var ly = by + oy - at.Y * size;
                        var index = chunk.Index(lx, ly, lz);
                        var id = uniform ?? chunk.Get(index);
                        c = costTable[id];
                        e = emitTable[id];
                        if (shapes is not null && shapes[index] != 0 && c == 0xFFFF)
                            c = LightLevels.Pack(1, 1, 1, 1); // a branch thinner than a block
                        if (fluids is not null && fluids[index] != 0)
                        {
                            var fluid = new Fluid(fluids[index]);
                            if (fluid.Amount * 2 >= Fluid.Full || _fluidEmit[fluid.Type] != 0)
                            {
                                c = LightLevels.Max4(c, _fluidCost[fluid.Type]);
                                e = LightLevels.Max4(e, _fluidEmit[fluid.Type]);
                            }
                        }
                    }
                    cost[i] = c;
                    anyCost |= c != 0;
                    if (e != 0)
                    {
                        light[i] = e;
                        anyEmit = true;
                    }
                }
            }
        }
        return anyCost;
    }

    /// <summary>Per column of the box (x + n·z): whether the open sky reaches its top (world y = top).</summary>
    private bool[] SkyOpen(ChunkPos pos, int ox, int top, int oz)
    {
        int n = _n, size = _size;
        var open = new bool[n * n];
        var costTable = _world.Content.LightCostTable;
        var maxY = _world.Topology.Settings.MaxY;
        var firstAbove = FloorDiv(top + size - 1, size); // the first chunk wholly above the box
        for (var dz = -1; dz <= 1; dz++)
        for (var dx = -1; dx <= 1; dx++)
        {
            int cx = pos.X + dx, cz = pos.Z + dz;
            int bx0 = Math.Max(0, cx * size - ox), bx1 = Math.Min(n, cx * size + size - ox);
            int bz0 = Math.Max(0, cz * size - oz), bz1 = Math.Min(n, cz * size + size - oz);
            if (bx0 >= bx1 || bz0 >= bz1)
                continue;
            // Start open; anything in memory above the box that stops light closes a column.
            var colOpen = new bool[size * size];
            Array.Fill(colOpen, true);
            // The box's top lies inside the chunk below firstAbove: cells of it above the box count too.
            var cy = firstAbove - 1;
            var fromY = top - cy * size;
            var missingAt = int.MaxValue;
            for (; cy * size < maxY; cy++, fromY = 0)
            {
                var at = new ChunkPos(cx, cy, cz);
                if (!_world.ChunkExists(at))
                {
                    missingAt = cy * size;
                    break;
                }
                var chunk = _world.GetOrGenerate(at);
                if (chunk.IsAllAir)
                    continue;
                var tops = chunk.SkyTops(costTable);
                for (var c = 0; c < tops.Length; c++)
                    if (tops[c] > fromY)
                        colOpen[c] = false;
            }
            for (var bz = bz0; bz < bz1; bz++)
            for (var bx = bx0; bx < bx1; bx++)
            {
                int lx = bx + ox - cx * size, lz = bz + oz - cz * size;
                var isOpen = colOpen[lx + size * lz];
                if (isOpen && missingAt != int.MaxValue)
                    isOpen = SurfaceAt(bx + ox, bz + oz) < missingAt; // above what is in memory: the land as generated
                open[bx + n * bz] = isOpen;
            }
        }
        return open;
    }

    /// <summary>The generated land's top cell in a column, cached per chunk column.</summary>
    private int SurfaceAt(int x, int z)
    {
        int cx = FloorDiv(x, _size), cz = FloorDiv(z, _size);
        if (!_surface.TryGetValue((cx, cz), out var heights))
        {
            heights = new short[_size * _size];
            for (var lz = 0; lz < _size; lz++)
            for (var lx = 0; lx < _size; lx++)
                heights[lx + _size * lz] = (short)_world.Generator.SurfaceHeight(cx * _size + lx, cz * _size + lz);
            if (_surface.Count > 8192)
                _surface.Clear(); // only a cache
            _surface[(cx, cz)] = heights;
        }
        return heights[x - cx * _size + _size * (z - cz * _size)];
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
}
