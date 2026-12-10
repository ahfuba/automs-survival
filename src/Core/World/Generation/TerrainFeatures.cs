using Automs.Core.Content;

namespace Automs.Core.World.Generation;

/// <summary>What lies in the rock and on top of it: ore veins, pockets, geodes, boulders and spires.</summary>
/// <remarks>
/// Each kind of feature divides the world into cubes (or squares, for those on the surface), and
/// each cube may hold one, placed and sized by its hash, and always inside its cube. So whether a
/// cell is in one only takes a look at the cube the cell is in.
/// </remarks>
public sealed partial class TerrainGenerator
{
    private const int GeodeCube = 40 * Grid.CellsPerMeter;
    private const int BoulderSquare = 20 * Grid.CellsPerMeter;
    private const int SpireSquare = 56 * Grid.CellsPerMeter;

    private enum Host : byte { Rock, Basalt, Deep, SoilOrRock }

    /// <summary>
    /// One kind of vein or pocket: which block, how big a cube holds at most one, how likely it is
    /// (most likely at <see cref="Peak"/>, fading toward the ends of its depth range), its size and
    /// what it may replace. Earlier kinds win where two meet.
    /// </summary>
    private sealed record VeinKind(ushort Id, int Cube, double Chance, int MinY, int MaxY, int Peak,
        double MinRadius, double MaxRadius, Host Host, ulong Salt);

    private readonly VeinKind[] _veins;
    private bool[] _oreBlock = [];

    /// <summary>
    /// The veins (depths in metres; sea level is 0). Coal near the top, copper around sea level,
    /// iron and zinc in the middle depths, gold deep, sulfur in basalt, lift crystal in the
    /// deepslate. Then gravel and clay pockets.
    /// </summary>
    private VeinKind[] VeinKinds(GameContent content)
    {
        const int m = Grid.CellsPerMeter;
        VeinKind Kind(Ids.ResourceId id, int cube, double chance, int minY, int maxY, int peak, double minR, double maxR, Host host, ulong salt) =>
            new(content.BlockId(id), cube * m, chance, minY * m, maxY * m, peak * m, minR * m, maxR * m, host, salt);
        VeinKind[] kinds =
        [
            Kind(BaseBlocks.CoalOreId, 9, 0.55, -40, 140, 40, 1.1, 2.2, Host.Rock, 0x0C0A1),
            Kind(BaseBlocks.CopperOreId, 10, 0.45, -70, 100, 15, 1.0, 2.1, Host.Rock, 0x0C0FE),
            Kind(BaseBlocks.IronOreId, 10, 0.45, -190, 30, -70, 1.0, 2.0, Host.Rock, 0x01FE0),
            Kind(BaseBlocks.ZincOreId, 12, 0.4, -140, -10, -70, 0.9, 1.9, Host.Rock, 0x021C0),
            Kind(BaseBlocks.GoldOreId, 14, 0.4, -250, -90, -190, 0.8, 1.6, Host.Rock, 0x0601D),
            Kind(BaseBlocks.SulfurOreId, 11, 0.6, -256, -20, -150, 1.1, 2.1, Host.Basalt, 0x05F0A),
            Kind(BaseBlocks.LiftCrystalOreId, 18, 0.35, -250, -165, -220, 0.8, 1.4, Host.Deep, 0x0119F),
            Kind(BaseBlocks.GravelId, 16, 0.3, -160, 90, 0, 2.0, 3.6, Host.Rock, 0x06AE1),
            Kind(BaseBlocks.ClayId, 16, 0.45, -25, 60, 10, 1.8, 3.4, Host.SoilOrRock, 0x0C1A7),
        ];
        _oreBlock = new bool[content.Blocks.Count];
        foreach (var kind in kinds)
            _oreBlock[kind.Id] = true;
        return kinds;
    }

    private bool Hosts(Host host, ushort id) => host switch
    {
        Host.Rock => _rock[id],
        Host.Basalt => id == _basalt,
        Host.Deep => id == _deepslate || id == _basalt,
        _ => _rock[id] || id == _dirt || id == _sand,
    };

    /// <summary>A cell's block after veins: the first kind whose vein takes it, or the block as it was.</summary>
    private ushort Ore(ISource s, ushort id, int x, int y, int z)
    {
        for (var i = 0; i < _veins.Length; i++)
        {
            var kind = _veins[i];
            if (y < kind.MinY - 4 || y > kind.MaxY + 4 || !Hosts(kind.Host, id))
                continue;
            if (s.Vein(i, x, y, z) is { } vein && vein.Contains(x, y, z, _seed))
                return kind.Id;
        }
        return id;
    }

    /// <summary>A lumpy ellipsoid, ragged at its edges.</summary>
    private readonly record struct Vein(double X, double Y, double Z, double Rx, double Ry, double Rz, ulong Salt)
    {
        public bool Contains(int x, int y, int z, ulong seed)
        {
            double dx = (x + 0.5 - X) / Rx, dy = (y + 0.5 - Y) / Ry, dz = (z + 0.5 - Z) / Rz;
            var d = dx * dx + dy * dy + dz * dz;
            return d < 1 && (d < 0.45 || Hashing.Random01(seed, x, y, z, Salt) < 1.3 - d);
        }
    }

    private Vein? VeinIn(int kindIndex, int cx, int cy, int cz)
    {
        var kind = _veins[kindIndex];
        var size = kind.Cube;
        var middle = (cy + 0.5) * size;
        if (middle < kind.MinY || middle > kind.MaxY)
            return null;
        var state = Hash(_seed ^ kind.Salt, cx, cy, cz);
        var span = Math.Max(kind.Peak - kind.MinY, kind.MaxY - kind.Peak);
        var likely = Math.Clamp(1 - Math.Abs(middle - kind.Peak) / span, 0.3, 1);
        if (Unit(ref state) >= kind.Chance * likely)
            return null;
        var margin = kind.MaxRadius + 0.5;
        double Place(int c, ref ulong st) => c * size + margin + Unit(ref st) * (size - 2 * margin);
        double Radius(ref ulong st) => kind.MinRadius + Unit(ref st) * (kind.MaxRadius - kind.MinRadius);
        return new Vein(Place(cx, ref state), Place(cy, ref state), Place(cz, ref state),
            Radius(ref state), Radius(ref state) * 0.8, Radius(ref state), kind.Salt);
    }

    /// <summary>A hollow ball of quartz in a calcite shell, deep in the rock.</summary>
    private readonly record struct Geode(double X, double Y, double Z, double R)
    {
        /// <summary>0 outside, 1 the calcite shell, 2 the quartz lining, 3 the hollow.</summary>
        public int Layer(int x, int y, int z)
        {
            double dx = x + 0.5 - X, dy = y + 0.5 - Y, dz = z + 0.5 - Z;
            var d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            return d >= R ? 0 : d >= R - 1.2 * Grid.CellsPerMeter ? 1 : d >= R - 2.3 * Grid.CellsPerMeter ? 2 : 3;
        }
    }

    private Geode? GeodeIn(int cx, int cy, int cz)
    {
        var middle = (cy + 0.5) * GeodeCube;
        if (middle < -200 * Grid.CellsPerMeter || middle > -10 * Grid.CellsPerMeter)
            return null;
        var state = Hash(_seed ^ 0x6E0DE, cx, cy, cz);
        if (Unit(ref state) >= 0.2)
            return null;
        var r = (3.6 + Unit(ref state) * 1.6) * Grid.CellsPerMeter;
        var margin = r + 1;
        double Place(int c, ref ulong st) => c * GeodeCube + margin + Unit(ref st) * (GeodeCube - 2 * margin);
        var geode = new Geode(Place(cx, ref state), Place(cy, ref state), Place(cz, ref state), r);
        if (geode.Y + r > ReliefAt((int)geode.X, (int)geode.Z).Height - 12 * Grid.CellsPerMeter)
            return null; // keep well under the surface
        return geode;
    }

    // ---------------------------------------------------------------- on the surface

    /// <summary>A boulder: a rough ellipsoid half sunk into the ground.</summary>
    private readonly record struct Boulder(double X, double Y, double Z, double Rx, double Ry, double Rz, ushort Id)
    {
        public bool Contains(int x, int y, int z, ulong seed)
        {
            double dx = (x + 0.5 - X) / Rx, dy = (y + 0.5 - Y) / Ry, dz = (z + 0.5 - Z) / Rz;
            var d = dx * dx + dy * dy + dz * dz;
            return d < 1 && (d < 0.6 || Hashing.Random01(seed, x, y, z, 0xB01) < 2.2 - 2 * d);
        }
    }

    /// <summary>A tapering column of rock with a wider cap, standing in rocky country; maybe banded.</summary>
    private readonly record struct Spire(double X, double Z, int Bottom, int Top, double R, double Phase, ushort Id, ushort Band)
    {
        public bool Contains(int x, int y, int z)
        {
            if (y < Bottom || y > Top)
                return false;
            var t = (double)(y - Bottom) / (Top - Bottom);
            var r = t > 0.86 ? R * 0.8 : R * (1 - 0.5 * t) * (1 + 0.15 * Math.Sin(t * 8 + Phase));
            double dx = x + 0.5 - X, dz = z + 0.5 - Z;
            return dx * dx + dz * dz <= r * r;
        }

        public ushort IdAt(int y) => ((y - Bottom) / (3 * Grid.CellsPerMeter)) % 2 == 1 ? Band : Id;
    }

    private Boulder? BoulderIn(int sx, int sz)
    {
        var state = Hash(_seed ^ 0xB0D1, sx, 0, sz);
        var margin = 3.6 * Grid.CellsPerMeter;
        var x = sx * BoulderSquare + margin + Unit(ref state) * (BoulderSquare - 2 * margin);
        var z = sz * BoulderSquare + margin + Unit(ref state) * (BoulderSquare - 2 * margin);
        int cx = (int)Math.Floor(x), cz = (int)Math.Floor(z);
        var relief = ReliefAt(cx, cz);
        if (Unit(ref state) >= 0.05 + 0.3 * relief.Rocky)
            return null;
        var top = SurfaceHeight(cx, cz);
        if (top <= _settings.SeaLevel || !double.IsNaN(relief.Lake))
            return null;
        double rx = (1.3 + Unit(ref state) * 1.7) * Grid.CellsPerMeter, rz = (1.3 + Unit(ref state) * 1.7) * Grid.CellsPerMeter;
        var ry = Math.Min(rx, rz) * (0.7 + Unit(ref state) * 0.3);
        var id = RockAt(Point(), cx, top - 2 * Grid.CellsPerMeter, cz);
        if (id == _stone)
            id = Unit(ref state) switch { < 0.5 => _stone, < 0.75 => _granite, _ => _limestone };
        return new Boulder(x, top + 1 + ry * 0.2, z, rx, ry, rz, id);
    }

    private Spire? SpireIn(int sx, int sz)
    {
        var state = Hash(_seed ^ 0x5B1E, sx, 0, sz);
        var margin = 6 * Grid.CellsPerMeter;
        var x = sx * SpireSquare + margin + Unit(ref state) * (SpireSquare - 2 * margin);
        var z = sz * SpireSquare + margin + Unit(ref state) * (SpireSquare - 2 * margin);
        int cx = (int)Math.Floor(x), cz = (int)Math.Floor(z);
        var relief = ReliefAt(cx, cz);
        if (Unit(ref state) >= 0.55 * SmoothStep(0.45, 0.85, relief.Rocky))
            return null;
        var top = SurfaceHeight(cx, cz);
        if (top <= _settings.SeaLevel + 3 || !double.IsNaN(relief.Lake))
            return null;
        var height = (int)((8 + Unit(ref state) * 18) * Grid.CellsPerMeter);
        var r = (1.8 + Unit(ref state) * 2) * Grid.CellsPerMeter;
        var phase = Unit(ref state) * Math.Tau;
        var id = RockAt(Point(), cx, top - 3 * Grid.CellsPerMeter, cz);
        var band = id;
        if (id == _stone)
            (id, band) = Unit(ref state) switch
            {
                < 0.35 => (_sandstone, _limestone),
                < 0.6 => (_granite, _granite),
                < 0.8 => (_limestone, _limestone),
                _ => (_stone, _stone),
            };
        var highest = MaxTerrainHeight + MaxFormationHeight - 1;
        return new Spire(x, z, top - 2 * Grid.CellsPerMeter, Math.Min(top + height, highest), r, phase, id, band);
    }

    /// <summary>A boulder's or spire's block at a cell, if one is there (they take air and loose soil, not rock).</summary>
    private ushort? FormationAt(ISource s, int x, int y, int z, ushort terrain)
    {
        if (terrain != GameContent.Air && terrain != _grass && terrain != _dirt && terrain != _sand)
            return null;
        if (s.Boulder(x, z) is { } boulder && boulder.Contains(x, y, z, _seed))
            return boulder.Id;
        if (s.Spire(x, z) is { } spire && spire.Contains(x, y, z))
            return spire.IdAt(y);
        return null;
    }

    /// <summary>Puts the boulders and spires that reach into a chunk over its terrain.</summary>
    private void PlaceFormations(Chunk chunk, ChunkSource source, int baseX, int baseZ, int minY, int maxY)
    {
        var size = _settings.ChunkSize;
        int maxX = baseX + size - 1, maxZ = baseZ + size - 1;
        var boxes = new List<(int X0, int Y0, int Z0, int X1, int Y1, int Z1)>();
        for (var sz = FloorDiv(baseZ, BoulderSquare); sz <= FloorDiv(maxZ, BoulderSquare); sz++)
        for (var sx = FloorDiv(baseX, BoulderSquare); sx <= FloorDiv(maxX, BoulderSquare); sx++)
            if (source.Boulder(sx * BoulderSquare, sz * BoulderSquare) is { } b)
                boxes.Add(((int)(b.X - b.Rx), (int)(b.Y - b.Ry) - 1, (int)(b.Z - b.Rz), (int)(b.X + b.Rx), (int)(b.Y + b.Ry) + 1, (int)(b.Z + b.Rz)));
        for (var sz = FloorDiv(baseZ, SpireSquare); sz <= FloorDiv(maxZ, SpireSquare); sz++)
        for (var sx = FloorDiv(baseX, SpireSquare); sx <= FloorDiv(maxX, SpireSquare); sx++)
            if (source.Spire(sx * SpireSquare, sz * SpireSquare) is { } p)
            {
                var reach = (int)Math.Ceiling(p.R * 1.2);
                boxes.Add(((int)p.X - reach, p.Bottom, (int)p.Z - reach, (int)p.X + reach, p.Top, (int)p.Z + reach));
            }
        if (boxes.Count == 0)
            return;

        // Worked out against the terrain as generated, then written, so none sees another's cells.
        var writes = new Dictionary<int, ushort>();
        foreach (var (x0, y0, z0, x1, y1, z1) in boxes)
        {
            for (var y = Math.Max(y0, minY); y <= Math.Min(y1, maxY); y++)
            for (var z = Math.Max(z0, baseZ); z <= Math.Min(z1, maxZ); z++)
            for (var x = Math.Max(x0, baseX); x <= Math.Min(x1, maxX); x++)
            {
                var index = chunk.Index(x - baseX, y - minY, z - baseZ);
                if (writes.ContainsKey(index))
                    continue;
                if (FormationAt(source, x, y, z, chunk.Get(x - baseX, y - minY, z - baseZ)) is { } id)
                    writes[index] = id;
            }
        }
        if (writes.Count == 0)
            return;
        var cells = chunk.AllocateForGeneration();
        foreach (var (index, id) in writes)
            cells[index] = id;
    }

    private static double Unit(ref ulong state) => (Hashing.SplitMix64(ref state) >> 11) * (1.0 / (1UL << 53));

    // ---------------------------------------------------------------- where the rules read from

    /// <summary>What the rules read: columns, noises and features. A chunk precomputes them; a single cell computes them.</summary>
    private interface ISource
    {
        Column Col(int x, int z);
        bool Shape(int x, int y, int z);
        bool Carved(int x, int y, int z);
        double Overhang(int x, int y, int z);
        double Cheese(int x, int y, int z);
        double TunnelA(int x, int y, int z);
        double TunnelB(int x, int y, int z);
        double TunnelSize(int x, int y, int z);
        double RockA(int x, int y, int z);
        double RockB(int x, int y, int z);
        /// <summary>The vein of a kind in the cube a cell is in, if that cube has one.</summary>
        Vein? Vein(int kind, int x, int y, int z);
        Geode? Geode(int x, int y, int z);
        Boulder? Boulder(int x, int z);
        Spire? Spire(int x, int z);
    }

    [ThreadStatic] private static PointSource? _point;

    /// <summary>This thread's point source for this generator; it only caches its last column, so
    /// sharing it, nested calls included, gives the same answers without a new one per lookup.</summary>
    private PointSource Point()
    {
        var p = _point;
        if (p == null || p.Generator != this)
            _point = p = new PointSource(this);
        return p;
    }

    /// <summary>Computes everything for one cell (or a few in one column).</summary>
    private sealed class PointSource(TerrainGenerator g) : ISource
    {
        public TerrainGenerator Generator => g;
        private int _x = int.MinValue, _z;
        private Column _column;

        public Column Col(int x, int z)
        {
            if (x != _x || z != _z)
                (_column, _x, _z) = (g.PointColumn(x, z), x, z);
            return _column;
        }

        public bool Shape(int x, int y, int z) => g.ShapeAt(this, x, y, z);
        public bool Carved(int x, int y, int z) => g.CarvedAt(this, x, y, z);
        public double Overhang(int x, int y, int z) => g._overhang.At(x, y, z);
        public double Cheese(int x, int y, int z) => g._cheese.At(x, y, z);
        public double TunnelA(int x, int y, int z) => g._tunnelA.At(x, y, z);
        public double TunnelB(int x, int y, int z) => g._tunnelB.At(x, y, z);
        public double TunnelSize(int x, int y, int z) => g._tunnelSize.At(x, y, z);
        public double RockA(int x, int y, int z) => g._rockA.At(x, y, z);
        public double RockB(int x, int y, int z) => g._rockB.At(x, y, z);

        public Vein? Vein(int kind, int x, int y, int z)
        {
            var size = g._veins[kind].Cube;
            return g.VeinIn(kind, FloorDiv(x, size), FloorDiv(y, size), FloorDiv(z, size));
        }

        public Geode? Geode(int x, int y, int z) => g.GeodeIn(FloorDiv(x, GeodeCube), FloorDiv(y, GeodeCube), FloorDiv(z, GeodeCube));
        public Boulder? Boulder(int x, int z) => g.BoulderIn(FloorDiv(x, BoulderSquare), FloorDiv(z, BoulderSquare));
        public Spire? Spire(int x, int z) => g.SpireIn(FloorDiv(x, SpireSquare), FloorDiv(z, SpireSquare));
    }

    /// <summary>
    /// A chunk's columns, noise patches and features, worked out once, and the land's shape and
    /// caves remembered cell by cell, over the chunk and a margin above and below it (soil depth
    /// and dripstone look a few cells up and down). Outside that it computes, like a single cell.
    /// </summary>
    private sealed class ChunkSource : ISource
    {
        private const int Below = 8, Above = 16;

        private readonly TerrainGenerator _g;
        private readonly int _x0, _y0, _z0, _size, _height;
        private readonly Column[] _columns;
        private readonly sbyte[] _shape, _carved; // −1 not worked out yet
        private readonly Lattice.Patch _overhang, _cheese, _tunnelA, _tunnelB, _tunnelSize, _rockA, _rockB;
        private readonly Dictionary<(int, int, int, int), Vein?> _veins = [];
        private readonly Dictionary<(int, int, int), Geode?> _geodes = [];
        private readonly Dictionary<(int, int), Boulder?> _boulders = [];
        private readonly Dictionary<(int, int), Spire?> _spires = [];

        public ChunkSource(TerrainGenerator g, int baseX, int minY, int baseZ, int size)
        {
            _g = g;
            (_x0, _y0, _z0, _size) = (baseX, minY - Below, baseZ, size);
            _height = size + Below + Above;

            // Heights two cells around the chunk too, for steepness.
            const int d = 2 * Grid.CellsPerMeter;
            var wide = size + 2 * d;
            var reliefs = new Relief[wide * wide];
            for (var z = 0; z < wide; z++)
            for (var x = 0; x < wide; x++)
                reliefs[x + z * wide] = g.ReliefAt(baseX - d + x, baseZ - d + z);
            _columns = new Column[size * size];
            Highest = double.MinValue;
            HighestLake = int.MinValue;
            for (var z = 0; z < size; z++)
            for (var x = 0; x < size; x++)
            {
                double H(int dx, int dz) => reliefs[x + d + dx + (z + d + dz) * wide].Height;
                var column = g.ColumnAt(baseX + x, baseZ + z, reliefs[x + d + (z + d) * wide], H(d, 0), H(-d, 0), H(0, d), H(0, -d));
                _columns[x + z * size] = column;
                Highest = Math.Max(Highest, column.Base + column.Amp);
                HighestLake = Math.Max(HighestLake, column.Lake);
            }

            _shape = new sbyte[size * size * _height];
            _carved = new sbyte[size * size * _height];
            Array.Fill(_shape, (sbyte)-1);
            Array.Fill(_carved, (sbyte)-1);
            int x1 = baseX + size - 1, y1 = _y0 + _height - 1, z1 = baseZ + size - 1;
            _overhang = g._overhang.Fill(baseX, _y0, baseZ, x1, y1, z1);
            _cheese = g._cheese.Fill(baseX, _y0, baseZ, x1, y1, z1);
            _tunnelA = g._tunnelA.Fill(baseX, _y0, baseZ, x1, y1, z1);
            _tunnelB = g._tunnelB.Fill(baseX, _y0, baseZ, x1, y1, z1);
            _tunnelSize = g._tunnelSize.Fill(baseX, _y0, baseZ, x1, y1, z1);
            _rockA = g._rockA.Fill(baseX, _y0, baseZ, x1, y1, z1);
            _rockB = g._rockB.Fill(baseX, _y0, baseZ, x1, y1, z1);
        }

        /// <summary>The highest any of the chunk's columns can reach (cells).</summary>
        public double Highest { get; }

        /// <summary>The highest lake level among its columns (cells), or <see cref="NoLake"/>.</summary>
        public int HighestLake { get; }

        public Column Col(int x, int z)
        {
            int i = x - _x0, k = z - _z0;
            return (uint)i < (uint)_size && (uint)k < (uint)_size ? _columns[i + k * _size] : _g.PointColumn(x, z);
        }

        private int Index(int x, int y, int z)
        {
            int i = x - _x0, j = y - _y0, k = z - _z0;
            return (uint)i < (uint)_size && (uint)j < (uint)_height && (uint)k < (uint)_size ? i + _size * (k + _size * j) : -1;
        }

        public bool Shape(int x, int y, int z)
        {
            var index = Index(x, y, z);
            if (index < 0)
                return _g.ShapeAt(this, x, y, z);
            if (_shape[index] < 0)
                _shape[index] = (sbyte)(_g.ShapeAt(this, x, y, z) ? 1 : 0);
            return _shape[index] == 1;
        }

        public bool Carved(int x, int y, int z)
        {
            var index = Index(x, y, z);
            if (index < 0)
                return _g.CarvedAt(this, x, y, z);
            if (_carved[index] < 0)
                _carved[index] = (sbyte)(_g.CarvedAt(this, x, y, z) ? 1 : 0);
            return _carved[index] == 1;
        }

        public double Overhang(int x, int y, int z) => _overhang.At(x, y, z);
        public double Cheese(int x, int y, int z) => _cheese.At(x, y, z);
        public double TunnelA(int x, int y, int z) => _tunnelA.At(x, y, z);
        public double TunnelB(int x, int y, int z) => _tunnelB.At(x, y, z);
        public double TunnelSize(int x, int y, int z) => _tunnelSize.At(x, y, z);
        public double RockA(int x, int y, int z) => _rockA.At(x, y, z);
        public double RockB(int x, int y, int z) => _rockB.At(x, y, z);

        public Vein? Vein(int kind, int x, int y, int z)
        {
            var size = _g._veins[kind].Cube;
            var key = (kind, FloorDiv(x, size), FloorDiv(y, size), FloorDiv(z, size));
            if (!_veins.TryGetValue(key, out var vein))
                _veins[key] = vein = _g.VeinIn(kind, key.Item2, key.Item3, key.Item4);
            return vein;
        }

        public Geode? Geode(int x, int y, int z)
        {
            var key = (FloorDiv(x, GeodeCube), FloorDiv(y, GeodeCube), FloorDiv(z, GeodeCube));
            if (!_geodes.TryGetValue(key, out var geode))
                _geodes[key] = geode = _g.GeodeIn(key.Item1, key.Item2, key.Item3);
            return geode;
        }

        public Boulder? Boulder(int x, int z)
        {
            var key = (FloorDiv(x, BoulderSquare), FloorDiv(z, BoulderSquare));
            if (!_boulders.TryGetValue(key, out var boulder))
                _boulders[key] = boulder = _g.BoulderIn(key.Item1, key.Item2);
            return boulder;
        }

        public Spire? Spire(int x, int z)
        {
            var key = (FloorDiv(x, SpireSquare), FloorDiv(z, SpireSquare));
            if (!_spires.TryGetValue(key, out var spire))
                _spires[key] = spire = _g.SpireIn(key.Item1, key.Item2);
            return spire;
        }
    }
}
