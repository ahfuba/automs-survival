using System.Collections.Concurrent;

namespace Automs.Core.World.Generation;

/// <summary>
/// The large shape of the land: how high each column is, before the 3D roughness and the caves.
/// </summary>
/// <remarks>
/// <para><b>Continents and oceans.</b> One slow noise says how far inland a place is. Its height
/// follows a curve: the deep ocean floor 55–70 m down, the continental slope, a shelf a few
/// metres to ten deep along every coast, then the coast, lowlands, uplands and, well inland,
/// mountain ridges. About a third of the world is sea, in basins a few kilometres across.</para>
/// <para><b>Coasts</b> wind in bays and headlands. Most are gentle, with a sand beach a metre or two high; where a
/// second noise says so they are sea cliffs instead: the land rises to a plateau 8–18 m over the water right at
/// the shore.</para>
/// <para><b>Rivers</b> run from springs in the hills down to the sea (see <c>Rivers.cs</c>).</para>
/// <para><b>Lakes</b> sit in bowls in the uplands, their level set just under the lowest of the
/// ground around them and a low lip of ground kept all round, so they hold their water.</para>
/// </remarks>
public sealed partial class TerrainGenerator
{
    /// <summary>Lakes: at most one in each square this many metres across.</summary>
    private const int LakeSquare = 384;

    private PerlinNoise _continentsB = null!, _coast = null!, _lakeShape = null!;
    private readonly ConcurrentDictionary<(int, int), Lake?> _lakes = new();

    /// <summary>A lake: its middle and size (metres), its water level (cells) and how deep its middle is (metres).</summary>
    private sealed record Lake(double X, double Z, double Radius, int Level, double Depth);

    private void CreateLandformNoise(long seed)
    {
        _continentsB = new PerlinNoise(Hashing.Derive(seed, 21));
        _coast = new PerlinNoise(Hashing.Derive(seed, 22));
        _lakeShape = new PerlinNoise(Hashing.Derive(seed, 25));
        CreateRiverNoise(seed);
    }

    /// <summary>
    /// How far inland: 0 at the coast, negative out to sea (−1 is well out over the deep ocean),
    /// positive inland (1 is well into the uplands). Roughly a standard score.
    /// </summary>
    private double Inland(double mx, double mz)
    {
        var raw = 0.75 * _continents.Fbm2(mx * 0.0004, mz * 0.0004, 4) + 0.25 * _continentsB.Fbm2(mx * 0.0016, mz * 0.0016, 3);
        // Bays, coves and headlands: a finer ripple that bends the shoreline every hundred metres or so.
        var coves = 0.09 * _coast.Fbm2(mx * 0.007 - 500, mz * 0.007 + 200, 3);
        return raw / 0.135 + 0.45 + coves; // a third of the world under the sea
    }

    /// <summary>The height (metres over sea level) of the land's broad shape, by how far inland.</summary>
    private static double ShapeCurve(double u)
    {
        if (u < 0)
        {
            var t = -u;
            if (t < 0.35) return -1 - 26 * t;                    // shelf: to −10 m
            if (t < 0.75) return -10 - 45 * SmoothStep(0.35, 0.75, t); // the slope: to −55 m
            return -55 - 15 * SmoothStep(0.75, 1.6, t);         // the deep floor
        }
        if (u < 0.05) return 70 * u;                              // the coast: to 3.5 m
        if (u < 0.9) return 3.5 + 12.5 * (u - 0.05) / 0.85;       // lowlands: to 16 m
        if (u < 1.6) return 16 + 18 * (u - 0.9) / 0.7;            // uplands: to 34 m
        return 34 + 12 * (u - 1.6);
    }

    /// <summary>A column's broad height (cells), roughness, rockiness, and any lake it is in or near.</summary>
    private Relief ReliefAt(int x, int z)
    {
        var relief = DryRelief(x, z);
        return WithLakes(x, z, relief);
    }

    /// <summary>The land's broad shape at a column, before rivers and lakes.</summary>
    private readonly record struct LandForm(double Meters, double U, double CliffCoast, double Cliffy, double Mountains);

    /// <summary>The land before rivers and lakes shape it (metres over the sea, and what made it).</summary>
    private LandForm Land(int x, int z)
    {
        // Shaped in metres.
        double mx = x * (double)Grid.CellSize, mz = z * (double)Grid.CellSize;
        var u = Inland(mx, mz);
        var biome = BiomeAt(x, z);
        double hills = _hills.Fbm2(mx * 0.008, mz * 0.008, 4);
        // Ridges: sharp crests along winding lines, a few hundred metres apart, and for the great
        // ranges slower ones too, so peaks stand over broad shoulders rather than in a comb.
        double ridge = 1 - Math.Abs(_ridges.Fbm2(mx * 0.0025, mz * 0.0025, 5));
        ridge *= ridge;
        double massif = 1 - Math.Abs(_ridges.Fbm2(mx * 0.0009 + 300, mz * 0.0009 - 200, 4) / 0.4);
        massif = Math.Clamp(massif, 0, 1);
        double crest = ridge * (0.45 + 0.55 * massif * biome.Mountains) + 0.35 * massif * massif * biome.Mountains;
        double hilliness = u < 0 ? 0.25 : 0.25 + 0.75 * SmoothStep(0.1, 1.0, u);
        // Biomes raise and roughen the land only inland: every coast keeps its beach or cliffs.
        double inland = SmoothStep(0.15, 1.1, u);
        double meters = ShapeCurve(u) + hills * biome.Hills * hilliness + inland * (biome.Lift + crest * biome.Ridges);
        // Marshes: flat ground a couple of metres over the sea.
        if (biome.Flatten > 0 && u > 0)
            meters += (2.2 + hills * 3 - meters) * biome.Flatten * SmoothStep(0.05, 0.35, u);
        double mountains = biome.Mountains * SmoothStep(60, 220, meters);

        // Sea cliffs: along some coasts the land stands up as a plateau right at the shore.
        double cliffCoast = SmoothStep(0.15, 0.45, _coast.Fbm2(mx * 0.003, mz * 0.003, 3));
        if (cliffCoast > 0)
        {
            var plateau = 8 + 10 * (_coast.Noise2(mx * 0.02 + 70, mz * 0.02) + 1) * 0.5;
            var rise = SmoothStep(-0.03, 0.03, u);
            if (rise > 0)
                meters = Math.Max(meters, cliffCoast * plateau * rise);
        }

        // Slopes break into ledges: short flat shelves with risers of a few metres, not a stair of
        // single steps. On land only: the sea floor stays smooth.
        double ledgy = (0.45 + 0.45 * SmoothStep(-0.3, 0.4, _cliffs.Noise2(mx * 0.006 + 900, mz * 0.006))) * SmoothStep(5, 12, meters);
        if (ledgy > 0)
        {
            double ledge = 2.5 + 1.5 * (_cliffs.Noise2(mx * 0.02 - 400, mz * 0.02) + 1) * 0.5; // 2.5–4 m
            double lt = meters / ledge, lf = Math.Floor(lt);
            meters += ((lf + SmoothStep(0.68, 0.9, lt - lf)) * ledge - meters) * ledgy;
        }

        // In places the land rises in terraces: flat steps with near-vertical cliffs between.
        double cliffy = SmoothStep(0.0, 0.25, _cliffs.Fbm2(mx * 0.0035, mz * 0.0035, 3)) * SmoothStep(0.1, 0.4, u);
        if (cliffy > 0 && meters > 3)
        {
            double step = 5 + 7 * (_cliffs.Noise2(mx * 0.01 + 300, mz * 0.01) + 1) * 0.5; // 5–12 m
            double t = meters / step, floor = Math.Floor(t);
            double terraced = (floor + SmoothStep(0.72, 0.84, t - floor)) * step;
            meters += (terraced - meters) * cliffy;
        }
        return new LandForm(meters, u, cliffCoast, cliffy, mountains);
    }

    /// <summary>The land with its rivers, before lakes are pressed into it.</summary>
    private Relief DryRelief(int x, int z)
    {
        double mx = x * (double)Grid.CellSize, mz = z * (double)Grid.CellSize;
        var land = Land(x, z);
        var u = land.U;
        var river = Rivers(mx, mz, land.Meters);
        var meters = river.Meters;

        // Near the sea, caves stay under the deepest sea floor, so none opens into it from the
        // side; by a river, well under its bed.
        var cavesBelow = u < 0.2 ? -84 : double.MaxValue;
        cavesBelow = Math.Min(cavesBelow, river.CavesBelow);

        double rocky = Math.Max(Math.Max(Math.Max(land.Cliffy, land.CliffCoast * SmoothStep(-0.05, 0.05, u)) * 0.6, land.Mountains * 0.7),
            SmoothStep(0.2, 0.55, _rocky.Fbm2(mx * 0.004, mz * 0.004, 3)));
        // Roughness: knolls, hollows and ledges on any hill, overhangs and arches on rocky ground;
        // little under the sea (a smooth floor of sand) or along the shore, none by a river.
        double amp = (3 + 9 * rocky) * Grid.CellsPerMeter * (0.15 + 0.85 * SmoothStep(-1, 4, meters)) * river.Calm;
        double height = _settings.SeaLevel + meters * Grid.CellsPerMeter;
        var beach = (1 + 1.5 * (1 - land.CliffCoast) * (_coast.Noise2(mx * 0.03, mz * 0.03 - 90) + 1) * 0.5) * Grid.CellsPerMeter;
        var water = double.IsNaN(river.Water) ? double.NaN : _settings.SeaLevel + river.Water * Grid.CellsPerMeter;
        return new Relief(Math.Min(height, MaxTerrainHeight - amp - 1), amp, rocky, water, beach, NearLake: river.Near,
            CavesBelow: cavesBelow == double.MaxValue ? cavesBelow : _settings.SeaLevel + cavesBelow * Grid.CellsPerMeter)
        {
            River = !double.IsNaN(water), RiverDirX = river.DirX, RiverDirZ = river.DirZ, Spring = river.Spring,
        };
    }

    /// <summary>Presses any lake near this column into the land: a bowl under its level, and a lip all round.</summary>
    private Relief WithLakes(int x, int z, Relief relief)
    {
        double mx = x * (double)Grid.CellSize, mz = z * (double)Grid.CellSize;
        var sx = (int)Math.Floor(mx / LakeSquare);
        var sz = (int)Math.Floor(mz / LakeSquare);
        for (var dz = -1; dz <= 1; dz++)
        for (var dx = -1; dx <= 1; dx++)
        {
            if (LakeIn(sx + dx, sz + dz) is not { } lake)
                continue;
            var d = Math.Sqrt((mx - lake.X) * (mx - lake.X) + (mz - lake.Z) * (mz - lake.Z));
            if (d > lake.Radius * 1.15 + 28)
                continue;
            // A ragged shore: the radius wobbles with the direction and place.
            var r = lake.Radius * (0.8 + 0.35 * (_lakeShape.Fbm2(mx * 0.03, mz * 0.03, 2) + 1) * 0.5);
            var height = relief.Height;
            var level = lake.Level;
            if (d < r)
            {
                var t = d / r;
                height = Math.Min(height, level - 1 - lake.Depth * Grid.CellsPerMeter * (1 - t * t));
            }
            else
            {
                // The lip: a metre over the water for a few metres out, then easing back to the land.
                var lip = level + 1 - Math.Max(0, d - r - 8) / 10.0 * Grid.CellsPerMeter;
                height = Math.Max(height, lip);
            }
            var calm = SmoothStep(r + 14, r + 26, d); // no roughness at the shore: it would leak
            // Its water only inside the lip; around it, no caves or ravines either.
            return relief with
            {
                Height = height, Amp = relief.Amp * calm, Lake = d < r + 2 ? level : double.NaN, NearLake = true,
                CavesBelow = Math.Min(relief.CavesBelow, level - (lake.Depth + 14) * Grid.CellsPerMeter),
            };
        }
        return relief;
    }

    /// <summary>The lake of one square, if it has one (worked out once).</summary>
    /// <remarks>Looked up before it is worked out: the lambda below is a new object each time it is passed, and this is asked thousands of times a chunk.</remarks>
    private Lake? LakeIn(int sx, int sz) => _lakes.TryGetValue((sx, sz), out var known) ? known : _lakes.GetOrAdd((sx, sz), key =>
    {
        var state = Hash(_seed ^ 0x1A4E, key.Item1, 0, key.Item2);
        if (Unit(ref state) >= 0.6)
            return null;
        var radius = 18 + Unit(ref state) * 34;
        var margin = radius * 1.15 + 30;
        var x = key.Item1 * LakeSquare + margin + Unit(ref state) * (LakeSquare - 2 * margin);
        var z = key.Item2 * LakeSquare + margin + Unit(ref state) * (LakeSquare - 2 * margin);
        var depth = 3 + Unit(ref state) * 7;
        int Cell(double m) => (int)Math.Floor(m / Grid.CellSize);
        var middle = DryRelief(Cell(x), Cell(z));
        if (middle.Height < _settings.SeaLevel + 6 * Grid.CellsPerMeter || middle.Height > _settings.SeaLevel + 70 * Grid.CellsPerMeter || middle.Rocky > 0.6)
            return null; // not by the sea, not on mountains
        if (RiverNear(x, z, radius * 1.15 + 30))
            return null; // rivers have their own way down; a lake across one would overflow
        // The level: just under the lowest ground around it (so it holds), and no more than a few
        // metres under the middle (so it isn't a pit).
        var lowest = middle.Height;
        var highest = middle.Height;
        for (var k = 0; k < 12; k++)
        {
            var a = k * Math.Tau / 12;
            var around = DryRelief(Cell(x + Math.Cos(a) * (radius * 1.15 + 6)), Cell(z + Math.Sin(a) * (radius * 1.15 + 6))).Height;
            lowest = Math.Min(lowest, around);
            highest = Math.Max(highest, around);
        }
        if (highest - lowest > 14 * Grid.CellsPerMeter || lowest < middle.Height - 6 * Grid.CellsPerMeter)
            return null; // on a slope: it would be a dam, not a lake
        if (lowest < _settings.SeaLevel + 4 * Grid.CellsPerMeter)
            return null;
        return new Lake(x, z, radius, (int)Math.Floor(lowest) - 1, depth);
    });
}
