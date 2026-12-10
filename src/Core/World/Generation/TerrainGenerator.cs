using System.Collections.Concurrent;
using Automs.Core.Content;
using Automs.Core.Fluids;

namespace Automs.Core.World.Generation;

/// <summary>
/// Turns the world seed into terrain. Fully deterministic: the same seed and position always
/// give the same block, on any machine and in any order. That lets clients generate far
/// terrain themselves and lets the server answer "is there ground here?" without loading
/// a chunk. Thread-safe.
/// </summary>
/// <remarks>
/// <para>Works in cells (see <see cref="Grid"/>); shapes and depths are defined in metres, so the
/// landscape keeps its size whatever the grid.</para>
/// <para><b>Shape.</b> A height for each column (continents, hills, mountain ridges, and in places
/// terraces that rise in cliffs), roughened by 3D noise within a band around it: a metre or two
/// on meadows, up to ten in rocky country, where it makes overhangs, ledges and arches. Then
/// carved: big caverns (more and bigger deep down), long winding tunnels (some break the
/// surface as cave mouths) and ravines (narrow, deep cuts that run for hundreds of metres).</para>
/// <para><b>Layers</b> (top to bottom): grass over a few metres of dirt, or sand over sandstone
/// on beaches, or bare rock on cliffs and rocky ground; then rock, in kinds (stone, limestone
/// in beds near the top, granite, marble, basalt deeper down); deepslate below about −160 m;
/// bedrock at the bottom.</para>
/// <para><b>In the rock</b>: ore veins by depth (<see cref="VeinKinds"/>), gravel and clay pockets,
/// quartz geodes in a calcite shell, and in the caves dripstone hanging and standing, and
/// flowstone over limestone floors. <b>On top</b>: boulders, rock spires in rocky country, and
/// trees (<see cref="TreeGenerator"/>).</para>
/// <para><b>Fluids</b>: seas fill every open cell at or below sea level over the ground; lava pools
/// in the caves just above the bedrock. The fluid simulation treats generated sea as a reservoir
/// (<see cref="IsSea"/>).</para>
/// <para>One set of rules (<see cref="TerrainAt"/>) serves a whole chunk and a single cell: a
/// chunk reads its noise and shapes from precomputed patches, a cell computes them, and both
/// give the same answer.</para>
/// </remarks>
public sealed partial class TerrainGenerator
{
    /// <summary>No terrain is ever generated above this height (cells; 200 m), so chunks above it are skipped as empty.</summary>
    public const int MaxTerrainHeight = 600 * Grid.CellsPerMeter;

    /// <summary>
    /// Which generation rules this is: raise it whenever a change moves the land (heights, caves,
    /// what lies where), so worlds saved before it are brought up to date when they are opened
    /// (see <c>WorldSave.UpgradeTerrain</c>). 1: before biomes. 2: biomes.
    /// </summary>
    public const int Version = 4;

    /// <summary>Rock spires rise at most this far over the terrain's ceiling.</summary>
    public const int MaxFormationHeight = 30 * Grid.CellsPerMeter;

    private const int DeepslateLevel = -160 * Grid.CellsPerMeter;
    private const int DeepslateBlend = 8 * Grid.CellsPerMeter;
    private const int BedrockThickness = 4 * Grid.CellsPerMeter;
    private const int BeachHeight = 1 * Grid.CellsPerMeter; // sand up to this far above sea level
    private const int SandstoneDepth = 3 * Grid.CellsPerMeter; // under beach sand
    private const int LavaDepth = 20 * Grid.CellsPerMeter; // caves this close to the bottom hold lava
    private const double WetRoof = 12; // metres of rock kept over caves under water

    private readonly WorldSettings _settings;
    private readonly ulong _seed;
    private readonly PerlinNoise _continents, _hills, _ridges, _detail, _cliffs, _rocky, _ravines, _ravineGate;
    private readonly Lattice _overhang, _cheese, _tunnelA, _tunnelB, _tunnelSize, _rockA, _rockB;

    private readonly ushort _grass, _dirt, _sand, _stone, _deepslate, _bedrock;
    private readonly ushort _granite, _limestone, _basalt, _marble, _sandstone, _gravel, _clay, _snow;
    private readonly ushort _calcite, _flowstone, _dripstone, _quartz;
    private readonly Fluid _water, _lava, _oil, _hotWater, _mud, _brine;
    private readonly bool[] _rock;      // kinds of rock: hosts for ores and geodes
    private readonly bool[] _treeBlock; // logs and leaves: what trees may grow over

    /// <summary>The topmost solid cell of columns already asked about (it takes a little scanning).</summary>
    private readonly ConcurrentDictionary<(int, int), int> _surface = new();

    /// <summary>The world it makes.</summary>
    public WorldSettings Settings => _settings;

    public TerrainGenerator(WorldSettings settings, GameContent content)
    {
        _settings = settings;
        _seed = Hashing.Derive(settings.Seed, 0x7E44A1);
        _continents = new PerlinNoise(Hashing.Derive(settings.Seed, 1));
        _hills = new PerlinNoise(Hashing.Derive(settings.Seed, 2));
        _ridges = new PerlinNoise(Hashing.Derive(settings.Seed, 3));
        _detail = new PerlinNoise(Hashing.Derive(settings.Seed, 4));
        _cliffs = new PerlinNoise(Hashing.Derive(settings.Seed, 6));
        _rocky = new PerlinNoise(Hashing.Derive(settings.Seed, 7));
        _ravines = new PerlinNoise(Hashing.Derive(settings.Seed, 8));
        _ravineGate = new PerlinNoise(Hashing.Derive(settings.Seed, 9));
        CreateLandformNoise(settings.Seed);
        CreateBiomeNoise(settings.Seed, content);

        // 3D shapes, sampled on a lattice (metres in, roughly −1 to 1 out).
        var overhang = new PerlinNoise(Hashing.Derive(settings.Seed, 10));
        var cheese = new PerlinNoise(Hashing.Derive(settings.Seed, 11));
        var tunnelA = new PerlinNoise(Hashing.Derive(settings.Seed, 12));
        var tunnelB = new PerlinNoise(Hashing.Derive(settings.Seed, 13));
        var tunnelSize = new PerlinNoise(Hashing.Derive(settings.Seed, 14));
        var rockA = new PerlinNoise(Hashing.Derive(settings.Seed, 15));
        var rockB = new PerlinNoise(Hashing.Derive(settings.Seed, 16));
        const double m = Grid.CellSize;
        _overhang = new Lattice((x, y, z) => overhang.Fbm3(x * m / 28, y * m / 16, z * m / 28, 2));
        _cheese = new Lattice((x, y, z) => cheese.Fbm3(x * m / 70, y * m / 38, z * m / 70, 2));
        _tunnelA = new Lattice((x, y, z) => tunnelA.Fbm3(x * m / 48, y * m / 32, z * m / 48, 2));
        _tunnelB = new Lattice((x, y, z) => tunnelB.Fbm3(x * m / 48, y * m / 32, z * m / 48, 2));
        _tunnelSize = new Lattice((x, y, z) => tunnelSize.Noise3(x * m / 90, y * m / 60, z * m / 90));
        _rockA = new Lattice((x, y, z) => rockA.Fbm3(x * m / 110, y * m / 45, z * m / 110, 2));
        _rockB = new Lattice((x, y, z) => rockB.Fbm3(x * m / 90, y * m / 70, z * m / 90, 2));

        _grass = content.BlockId(BaseBlocks.GrassId);
        _dirt = content.BlockId(BaseBlocks.DirtId);
        _sand = content.BlockId(BaseBlocks.SandId);
        _stone = content.BlockId(BaseBlocks.StoneId);
        _deepslate = content.BlockId(BaseBlocks.DeepslateId);
        _bedrock = content.BlockId(BaseBlocks.BedrockId);
        _granite = content.BlockId(BaseBlocks.GraniteId);
        _limestone = content.BlockId(BaseBlocks.LimestoneId);
        _basalt = content.BlockId(BaseBlocks.BasaltId);
        _marble = content.BlockId(BaseBlocks.MarbleId);
        _sandstone = content.BlockId(BaseBlocks.SandstoneId);
        _gravel = content.BlockId(BaseBlocks.GravelId);
        _clay = content.BlockId(BaseBlocks.ClayId);
        _snow = content.BlockId(BaseBlocks.SnowId);
        _calcite = content.BlockId(BaseBlocks.CalciteId);
        _flowstone = content.BlockId(BaseBlocks.FlowstoneId);
        _dripstone = content.BlockId(BaseBlocks.DripstoneId);
        _quartz = content.BlockId(BaseBlocks.QuartzCrystalId);
        _water = Fluid.Source(content.FluidId(BaseFluids.WaterId), natural: true);
        _lava = Fluid.Source(content.FluidId(BaseFluids.LavaId), natural: true);
        _oil = Fluid.Source(content.FluidId(BaseFluids.OilId), natural: true);
        _hotWater = Fluid.Source(content.FluidId(BaseFluids.HotWaterId), natural: true);
        _mud = Fluid.Source(content.FluidId(BaseFluids.MudId), natural: true);
        _brine = Fluid.Source(content.FluidId(BaseFluids.BrineId), natural: true);

        _rock = new bool[content.Blocks.Count];
        foreach (var id in new[] { _stone, _deepslate, _granite, _limestone, _basalt, _marble, _sandstone })
            _rock[id] = true;
        _treeBlock = new bool[content.Blocks.Count];
        foreach (var entry in content.BlockTags.Get(BaseBlocks.Logs).Concat(content.BlockTags.Get(BaseBlocks.Leaves)))
            _treeBlock[entry.RuntimeId] = true;

        _veins = VeinKinds(content);
        Trees = new TreeGenerator(settings, content, this);
    }

    public TreeGenerator Trees { get; }

    /// <summary>
    /// The Y of the topmost solid cell of the terrain in a column (cells in, cell out): the ground
    /// you stand on, under any overhang's top. Boulders, spires and trees are not counted.
    /// </summary>
    public int SurfaceHeight(int x, int z)
    {
        if (_surface.TryGetValue((x, z), out var known))
            return known;
        var source = Point();
        var column = source.Col(x, z);
        var y = (int)Math.Floor(column.Base + column.Amp);
        while (y > _settings.MinY && !(source.Shape(x, y, z) && !source.Carved(x, y, z)))
            y--;
        if (_surface.Count > 400_000)
            _surface.Clear(); // only a cache
        _surface[(x, z)] = y;
        return y;
    }

    /// <summary>The block on top of a column (at <see cref="SurfaceHeight"/>): grass, sand, rock…</summary>
    public ushort SurfaceBlock(int x, int z) => TerrainAt(Point(), x, SurfaceHeight(x, z), z).Id;

    /// <summary>The generated block at one position (ignores player edits).</summary>
    public ushort BlockAt(int x, int y, int z) => CellAt(x, y, z).Id;

    /// <summary>The generated block at one position and its shape (dripstone tapers like a branch).</summary>
    public (ushort Id, byte Shape) CellAt(int x, int y, int z)
    {
        if (y < _settings.MinY || y >= _settings.MaxY)
            return (GameContent.Air, 0);
        var source = Point();
        (ushort Id, byte Shape) cell = y <= MaxTerrainHeight ? TerrainAt(source, x, y, z) : (GameContent.Air, (byte)0);
        if (FormationAt(source, x, y, z, cell.Id) is { } formation)
            return (formation, 0);
        if (cell.Id != GameContent.Air)
            return cell;
        return (Trees.BlockAt(x, y, z), 0);
    }

    /// <summary>The generated fluid in a cell (ignores player edits and flows).</summary>
    public Fluid FluidAt(int x, int y, int z) =>
        CellAt(x, y, z).Id != GameContent.Air ? Fluid.None : FluidRule(Point(), x, y, z);

    /// <summary>
    /// Whether a cell is part of the generated sea: at or below sea level, over the ground. The
    /// sea is a reservoir: taking water out of it barely lowers it, so it is topped up.
    /// </summary>
    public bool IsSea(int x, int y, int z)
    {
        if (y > _settings.SeaLevel)
            return false;
        // Open water over the ground, or a hollow under a ledge of the sea floor (open to the sea too).
        var s = Point();
        return !s.Shape(x, y, z) && (y > SurfaceHeight(x, z) || s.Col(x, z).Base < _settings.SeaLevel);
    }

    private Fluid FluidRule(ISource s, int x, int y, int z)
    {
        if (y <= _settings.SeaLevel && !s.Shape(x, y, z) && (y > SurfaceHeight(x, z) || s.Col(x, z).Base < _settings.SeaLevel))
            return _water;
        var lake = s.Col(x, z).Lake;
        if (lake != NoLake && y <= lake && !s.Shape(x, y, z))
            return s.Col(x, z).LakeFluid;
        if (y <= _settings.MinY + LavaDepth && CaveAir(s, x, y, z))
            return _lava;
        if (y <= _settings.MinY + LavaDepth + OilBand && OilPocket(x, y, z) && CaveAir(s, x, y, z))
            return _oil;
        return Fluid.None;
    }

    /// <summary>Oil lies in caves this far over the lava (cells).</summary>
    private const int OilBand = 60 * Grid.CellsPerMeter;

    /// <summary>
    /// Whether a cell is in an oil pocket: the bottom metres of some 32 × 16 × 32 m boxes of the deep
    /// caves, so the oil pools on cave floors.
    /// </summary>
    private bool OilPocket(int x, int y, int z)
    {
        int bx = x >> 5, by = y >> 4, bz = z >> 5;
        return y - (by << 4) < 6 * Grid.CellsPerMeter && Hashing.Random01(_seed, bx, by, bz, 0x011) < 0.08;
    }

    /// <summary>
    /// What a lake holds, by the climate round it (sampled on a 128 m grid, so a lake is one kind):
    /// brine in hot dry country, mud in warm wet lowland, hot springs in some mountain and cold
    /// lakes; water elsewhere and in every river.
    /// </summary>
    private Fluid LakeFluid(int x, int z, bool river)
    {
        if (river)
            return _water;
        int gx = x >> 7, gz = z >> 7;
        var c = ClimateAt((gx << 7) + 64, (gz << 7) + 64);
        var roll = Hashing.Random01(_seed, gx, 0, gz, 0x5A7);
        if (c.Temperature > 0.58 && c.Moisture < 0.4)
            return _brine;
        if (c.Temperature > 0.45 && c.Moisture > 0.68)
            return roll < 0.6 ? _mud : _water;
        if ((c.Ranges > 0.3 || c.Temperature < 0.35) && roll < 0.4)
            return _hotWater;
        return _water;
    }

    public Chunk Generate(ChunkPos pos)
    {
        var size = _settings.ChunkSize;
        var chunk = new Chunk(pos, size);
        int minY = pos.Y * size, maxY = minY + size - 1;
        if (minY > MaxTerrainHeight + MaxFormationHeight + Trees.MaxHeight || maxY < _settings.MinY || minY >= _settings.MaxY)
            return chunk; // all air, nothing to compute

        int baseX = pos.X * size, baseZ = pos.Z * size;
        var source = new ChunkSource(this, baseX, minY, baseZ, size);
        if (minY <= source.Highest)
            FillTerrain(chunk, source, baseX, baseZ, minY, maxY);
        PlaceFormations(chunk, source, baseX, baseZ, minY, maxY);
        PlaceTrees(chunk, baseX, baseZ, minY, maxY);
        if (minY <= Math.Max(_settings.SeaLevel, source.HighestLake))
            PlaceFluids(chunk, source, baseX, baseZ, minY, maxY);
        chunk.CompactAfterGeneration();
        return chunk;
    }

    private void FillTerrain(Chunk chunk, ChunkSource source, int baseX, int baseZ, int minY, int maxY)
    {
        var size = _settings.ChunkSize;
        Span<ushort> cells = default;
        for (var z = 0; z < size; z++)
        for (var x = 0; x < size; x++)
        {
            int wx = baseX + x, wz = baseZ + z;
            var column = source.Col(wx, wz);
            var top = Math.Min(maxY, (int)Math.Floor(column.Base + column.Amp));
            for (var wy = minY; wy <= top; wy++)
            {
                var (id, shape) = TerrainAt(source, wx, wy, wz);
                if (id == GameContent.Air)
                    continue;
                if (cells.IsEmpty)
                    cells = chunk.AllocateForGeneration();
                var index = chunk.Index(x, wy - minY, z);
                cells[index] = id;
                if (shape != 0)
                    chunk.AllocateShapesForGeneration()[index] = shape;
            }
        }
    }

    private void PlaceFluids(Chunk chunk, ChunkSource source, int baseX, int baseZ, int minY, int maxY)
    {
        var size = _settings.ChunkSize;
        for (var z = 0; z < size; z++)
        for (var x = 0; x < size; x++)
        for (var y = minY; y <= maxY; y++)
        {
            var index = chunk.Index(x, y - minY, z);
            if (chunk.Get(index) != GameContent.Air)
                continue;
            var fluid = FluidRule(source, baseX + x, y, baseZ + z);
            if (!fluid.IsEmpty)
                chunk.AllocateFluidsForGeneration()[index] = fluid.Packed;
        }
    }

    /// <summary>Adds the parts of any trees (rooted here or next door) that fall in this chunk.</summary>
    private void PlaceTrees(Chunk chunk, int baseX, int baseZ, int minY, int maxY)
    {
        var size = _settings.ChunkSize;
        Trees.ForEachBlock(baseX, minY, baseZ, baseX + size - 1, maxY, baseZ + size - 1, (x, y, z, id, rotation, shape) =>
        {
            var cells = chunk.AllocateForGeneration();
            var index = chunk.Index(x - baseX, y - minY, z - baseZ);
            var existing = cells[index];
            if (existing != GameContent.Air && !_treeBlock[existing])
                return; // never carve into terrain
            var result = Trees.Combine(existing, id);
            if (result == existing && existing != GameContent.Air)
                return;
            cells[index] = result;
            if (rotation != 0 || chunk.Rotations is not null)
                chunk.AllocateRotationsForGeneration()[index] = rotation;
            if (shape != 0 || chunk.Shapes is not null)
                chunk.AllocateShapesForGeneration()[index] = shape;
        });
    }

    // ---------------------------------------------------------------- the rules

    /// <summary>What the ground does in one column, worked out once for all its cells.</summary>
    private readonly record struct Column(
        double Base, double Amp, double Rocky, Ground Top, int SoilDepth, int DeepslateTop,
        double RavineNoise, double RavineWidth, double RavineFloor, int Lake, bool NearLake, double CavesBelow, Fluid LakeFluid)
    {
        /// <summary>Under water or by it (the sea, a river or a lake): caves keep well under it.</summary>
        public bool Wet(int seaLevel) => NearLake || Base < seaLevel + 3 * Grid.CellsPerMeter;
    }

    private const int NoLake = int.MinValue;

    private enum Ground : byte { Grass, Sand, Rock, Gravel, Clay, Snow }

    /// <summary>
    /// A column's height (cells), how much 3D roughness it gets, how rocky it is (0–1), the level
    /// of the lake it is in or beside (cells; NaN for none), and how high its beach would reach
    /// over the water (cells). Near the sea, a river or a lake, no cave or ravine is cut above
    /// <see cref="Relief.CavesBelow"/> (cells), so none opens into the water from the side.
    /// </summary>
    private readonly record struct Relief(double Height, double Amp, double Rocky, double Lake, double Beach, bool NearLake = false,
        double CavesBelow = double.MaxValue)
    {
        /// <summary>Whether <see cref="Lake"/> is a river's water, which way it runs, and whether a spring feeds it here.</summary>
        public bool River { get; init; }
        public float RiverDirX { get; init; }
        public float RiverDirZ { get; init; }
        public bool Spring { get; init; }
    }

    /// <summary>A column, given its relief and its neighbours' heights two cells off each way (for steepness).</summary>
    private Column ColumnAt(int x, int z, Relief here, double east, double west, double south, double north)
    {
        double mx = x * (double)Grid.CellSize, mz = z * (double)Grid.CellSize;
        var steep = Math.Max(Math.Abs(east - west), Math.Abs(south - north)) > 4.5 * Grid.CellsPerMeter;
        var lake = double.IsNaN(here.Lake) ? NoLake : (int)here.Lake;
        var water = lake != NoLake ? lake : _settings.SeaLevel;
        Ground top;
        if (here.Height < water - 6 * Grid.CellsPerMeter)
        {
            // Deeper water: sand, with beds of gravel and of clay.
            var bed = _detail.Noise2(mx * 0.02 + 210, mz * 0.02);
            top = bed > 0.3 ? Ground.Gravel : bed < -0.3 ? Ground.Clay : Ground.Sand;
        }
        else if (here.Height <= water + (lake != NoLake ? Grid.CellsPerMeter : here.Beach) && !(steep && here.Height > water + Grid.CellsPerMeter))
            top = lake != NoLake && _detail.Noise2(mx * 0.05, mz * 0.05 + 40) > 0.35 ? Ground.Clay : Ground.Sand;
        else
        {
            top = steep || here.Rocky > 0.72 ? Ground.Rock : Ground.Grass;
            // Snow on the open ground of high mountains (cliffs stay bare), its edge wandering.
            var snowLine = BiomeAt(x, z).SnowLine;
            if (!double.IsInfinity(snowLine) && !(steep && here.Rocky > 0.5)
                && here.Height - _settings.SeaLevel > (snowLine + 18 * _detail.Noise2(mx * 0.02 - 300, mz * 0.02)) * Grid.CellsPerMeter)
                top = Ground.Snow;
        }
        var soil = (int)((3 + (_detail.Noise2(mx * 0.1, mz * 0.1) + 1) * 1.5) * Grid.CellsPerMeter);
        if (here.Rocky > 0.5)
            soil = Math.Max(1, soil / 3); // thin soil in rocky country
        var deepslateTop = DeepslateLevel + (int)(_detail.Noise2(mx * 0.03 + 500, mz * 0.03) * 6 * Grid.CellsPerMeter);

        // Ravines follow the zero line of a slow noise, where a second noise lets them through.
        var ravine = _ravines.Fbm2(mx * 0.004, mz * 0.004, 2);
        var gate = _ravineGate.Noise2(mx * 0.0025 + 77, mz * 0.0025);
        // Not under water or at the shore: they'd let the water in.
        var width = 0.013 * SmoothStep(0.3, 0.45, gate) * SmoothStep(_settings.SeaLevel + 4 * Grid.CellsPerMeter, _settings.SeaLevel + 12 * Grid.CellsPerMeter, here.Height)
            * (here.NearLake ? 0 : 1);
        var depth = (26 + 24 * (_ravineGate.Noise2(mx * 0.012, mz * 0.012 + 50) + 1) * 0.5) * Grid.CellsPerMeter;
        return new Column(here.Height, here.Amp, here.Rocky, top, soil, deepslateTop, ravine, width, here.Height - depth, lake, here.NearLake, here.CavesBelow,
            lake != NoLake ? LakeFluid(x, z, here.River) : Fluid.None);
    }

    private Column PointColumn(int x, int z)
    {
        const int d = 2 * Grid.CellsPerMeter;
        return ColumnAt(x, z, ReliefAt(x, z), ReliefAt(x + d, z).Height, ReliefAt(x - d, z).Height,
            ReliefAt(x, z + d).Height, ReliefAt(x, z - d).Height);
    }

    /// <summary>Whether the land's shape (before caves) fills a cell.</summary>
    private bool ShapeAt(ISource s, int x, int y, int z)
    {
        if (y < _settings.MinY)
            return true;
        var c = s.Col(x, z);
        if (y < c.Base - c.Amp)
            return true;
        if (y > c.Base + c.Amp)
            return false;
        return y <= c.Base + c.Amp * s.Overhang(x, y, z);
    }

    /// <summary>Whether a cave, tunnel or ravine runs through a cell.</summary>
    private bool CarvedAt(ISource s, int x, int y, int z)
    {
        if (y <= _settings.MinY + 2 * BedrockThickness)
            return false;
        var c = s.Col(x, z);
        if (y > c.CavesBelow)
            return false;
        var below = (c.Base - y) * Grid.CellSize; // metres under the column's height

        // Ravines: narrow V cuts, widest at the top.
        if (c.RavineWidth > 0 && y >= c.RavineFloor)
        {
            var up = (y - c.RavineFloor) / Math.Max(1, c.Base + c.Amp - c.RavineFloor);
            if (Math.Abs(c.RavineNoise) < c.RavineWidth * Math.Sqrt(Math.Min(up, 1)))
                return true;
        }

        // Under water, a thick roof of rock: caves never open into the sea floor or a lake bed.
        if (c.Wet(_settings.SeaLevel) && below < WetRoof)
            return false;

        // Caverns: big open chambers, rare near the surface (they'd leave it hollow), larger deep down.
        var limit = 0.38 + Math.Max(0, 18 - below) * 0.04 - (y < c.DeepslateTop ? 0.07 : 0);
        if (s.Cheese(x, y, z) > limit)
            return true;

        // Tunnels: where two noises are both near zero, a winding tube. Where one comes up to the
        // surface it opens as a cave mouth, but only if it carries on below (no shallow pits all
        // over the meadows where a tube just grazes the top).
        if (!Tube(s, x, y, z))
            return false;
        return below >= 3 * Grid.CellsPerMeter || Tube(s, x, y - 3 * Grid.CellsPerMeter, z);
    }

    private static bool Tube(ISource s, int x, int y, int z)
    {
        var width = 0.08 * SmoothStep(-0.25, 0.45, s.TunnelSize(x, y, z));
        if (width <= 0)
            return false;
        double a = s.TunnelA(x, y, z), b = s.TunnelB(x, y, z);
        return a * a + b * b < width * width;
    }

    private bool CaveSolid(ISource s, int x, int y, int z) => s.Shape(x, y, z) && !s.Carved(x, y, z);

    /// <summary>Air inside the land: a cave, tunnel or ravine (not open sky).</summary>
    private bool CaveAir(ISource s, int x, int y, int z) => s.Shape(x, y, z) && s.Carved(x, y, z);

    /// <summary>The terrain's block at one cell, before boulders, spires and trees.</summary>
    private (ushort Id, byte Shape) TerrainAt(ISource s, int x, int y, int z)
    {
        if (y < _settings.MinY || y >= _settings.MaxY)
            return (GameContent.Air, 0);
        var fromBottom = y - _settings.MinY;
        if (fromBottom == 0 || (fromBottom < BedrockThickness &&
            Hashing.Random01(_seed, x, y, z, 0xBED) < 1.0 - (double)fromBottom / BedrockThickness))
            return (_bedrock, 0);
        if (!s.Shape(x, y, z))
            return (GameContent.Air, 0);
        if (s.Carved(x, y, z))
            return Dripstone(s, x, y, z);

        var id = Material(s, x, y, z);
        if (id == _limestone && CaveAir(s, x, y + 1, z) && Hashing.Random01(_seed, x, y, z, 0xF10) < 0.8)
            id = _flowstone; // limestone cave floors are coated
        id = Ore(s, id, x, y, z);
        if (_rock[id] || _oreBlock[id])
        {
            switch (s.Geode(x, y, z)?.Layer(x, y, z))
            {
                case 3: return (GameContent.Air, 0);
                case 2: return (_quartz, 0);
                case 1: return (_calcite, 0);
            }
        }
        return (id, 0);
    }

    /// <summary>Soil, sand or rock: what a solid cell of the land is made of.</summary>
    private ushort Material(ISource s, int x, int y, int z)
    {
        var c = s.Col(x, z);
        if (c.Top != Ground.Rock)
        {
            // How deep under the land's top this cell lies (caves don't count: no grass on cave floors).
            var limit = c.SoilDepth + (c.Top == Ground.Sand ? SandstoneDepth : 0);
            var over = 0;
            while (over <= limit && s.Shape(x, y + over + 1, z))
                over++;
            if (c.Top == Ground.Grass)
            {
                if (over == 0)
                    return _grass;
                if (over <= c.SoilDepth)
                    return _dirt;
            }
            else if (c.Top == Ground.Snow)
            {
                if (over <= Grid.CellsPerMeter)
                    return _snow; // a couple of metres of it, on rock
            }
            else
            {
                if (over <= c.SoilDepth)
                    return c.Top switch { Ground.Gravel => _gravel, Ground.Clay => _clay, _ => _sand };
                if (over <= limit && c.Top == Ground.Sand)
                    return _sandstone;
            }
        }
        return RockAt(s, x, y, z);
    }

    /// <summary>The kind of rock at a cell: big bodies of each, from two slow 3D noises and the depth.</summary>
    private ushort RockAt(ISource s, int x, int y, int z)
    {
        var c = s.Col(x, z);
        var b = s.RockB(x, y, z);
        var deep = y < c.DeepslateTop - DeepslateBlend
            || (y <= c.DeepslateTop + DeepslateBlend
                && Hashing.Random01(_seed, x, y, z, 0xDEE9) < (c.DeepslateTop + DeepslateBlend - y) / (2.0 * DeepslateBlend));
        if (deep)
            return b > 0.4 ? _basalt : _deepslate;
        if (b > 0.36 && y < -30 * Grid.CellsPerMeter)
            return _basalt;
        var a = s.RockA(x, y, z);
        if (a + 0.1 * Math.Sin(y * Grid.CellSize * 0.55) > 0.27 && y > -120 * Grid.CellsPerMeter)
            return _limestone; // in beds
        if (a < -0.33)
            return _granite;
        if (b < -0.4 && a > -0.15)
            return _marble;
        return _stone;
    }

    /// <summary>
    /// Dripstone in a cave cell, if a stalactite hangs or a stalagmite stands through it. They taper
    /// (shaped like branches), need room to hang (twice their length of open cave below them), and
    /// never grow in neighbouring columns, so two never join up. Commoner in limestone.
    /// </summary>
    private (ushort Id, byte Shape) Dripstone(ISource s, int x, int y, int z)
    {
        if (!DripColumn(x, z))
            return (GameContent.Air, 0);
        for (var k = 1; k <= 4; k++)
        {
            if (CaveSolid(s, x, y + k, z))
            {
                var length = DripLength(s, x, y + k, z, 0xD41);
                if (length >= k && Open(s, x, y + k - 1, z, -1, 2 * length + 1))
                    return (_dripstone, StalactiteWidth[length][k - 1]);
                break;
            }
            if (!CaveAir(s, x, y + k, z))
                break;
        }
        for (var k = 1; k <= 4; k++)
        {
            if (CaveSolid(s, x, y - k, z))
            {
                var length = DripLength(s, x, y - k, z, 0xD42);
                if (length >= k && Open(s, x, y - k + 1, z, 1, 2 * length + 1))
                    return (_dripstone, StalagmiteWidth[length][k - 1]);
                break;
            }
            if (!CaveAir(s, x, y - k, z))
                break;
        }
        return (GameContent.Air, 0);
    }

    // Widths in eighths of a metre from the rock outward (0: a whole block, where a stalactite hangs on).
    private static readonly byte[][] StalactiteWidth = [[], [], [0, 3], [0, 5, 2], [0, 6, 4, 2]];
    private static readonly byte[][] StalagmiteWidth = [[], [], [5, 2], [6, 4, 2], [7, 5, 3, 2]];

    private bool DripColumn(int x, int z)
    {
        bool Picked(int px, int pz) => Hashing.Random01(_seed, px, 0, pz, 0xD40) < 0.12;
        return Picked(x, z) && !Picked(x + 1, z) && !Picked(x - 1, z) && !Picked(x, z + 1) && !Picked(x, z - 1);
    }

    /// <summary>How long a spike grows from a rock cell (2–4), or 0 for none.</summary>
    private int DripLength(ISource s, int x, int y, int z, ulong salt)
    {
        var rock = Material(s, x, y, z);
        if (!_rock[rock])
            return 0; // not from soil
        var chance = rock == _limestone ? 0.6 : 0.22;
        if (Hashing.Random01(_seed, x, y, z, salt) >= chance)
            return 0;
        return 2 + (int)(Hashing.Random01(_seed, x, y, z, salt + 1) * 3);
    }

    /// <summary>Whether <paramref name="count"/> cells from <paramref name="y"/> on (going <paramref name="step"/>) are all cave.</summary>
    private bool Open(ISource s, int x, int y, int z, int step, int count)
    {
        for (var i = 0; i < count; i++)
            if (!CaveAir(s, x, y + i * step, z))
                return false;
        return true;
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    private static ulong Hash(ulong seed, int x, int y, int z)
    {
        var state = seed ^ ((ulong)(uint)x * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL) ^ ((ulong)(uint)z * 0x165667B19E3779F9UL);
        return Hashing.SplitMix64(ref state);
    }
}
