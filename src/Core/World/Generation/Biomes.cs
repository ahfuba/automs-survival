using Automs.Core.Content;
using Automs.Core.Ids;

namespace Automs.Core.World.Generation;

/// <summary>
/// The biomes at a column, blended: the main one (most of the weight), and the numbers that shape
/// the land and what grows on it, mixed by weight (see <see cref="BiomeType"/>).
/// </summary>
/// <param name="Main">The runtime id of the biome with the most weight.</param>
/// <param name="Mountains">How much of it is mountains (0–1): ridge height over the tallest biome's.</param>
/// <param name="SnowLine">Metres over the sea where snow starts; infinite where no biome here has snow.</param>
public readonly record struct BiomeMix(int Main, double Lift, double Hills, double Ridges, double Flatten,
    double Trees, double Pines, double TreeLine, double SnowLine, double Mountains);

/// <summary>The climate at a column, each 0–1 (and the distance from the world's middle, in metres).</summary>
public readonly record struct Climate(double Temperature, double Moisture, double Ranges, double Distance);

public sealed partial class TerrainGenerator
{
    private PerlinNoise _temperature = null!, _moisture = null!, _rangeLines = null!, _rangePresence = null!;
    private BiomeType[] _biomes = [];
    private ResourceId[] _biomeIds = [];
    private double _tallestRidges = 1;

    private void CreateBiomeNoise(long seed, GameContent content)
    {
        _temperature = new PerlinNoise(Hashing.Derive(seed, 31));
        _moisture = new PerlinNoise(Hashing.Derive(seed, 32));
        _rangeLines = new PerlinNoise(Hashing.Derive(seed, 33));
        _rangePresence = new PerlinNoise(Hashing.Derive(seed, 34));
        _biomes = content.Biomes.Select(e => e.Value).ToArray();
        _biomeIds = content.Biomes.Select(e => e.Id).ToArray();
        _tallestRidges = Math.Max(1, _biomes.Select(b => b.Ridges).DefaultIfEmpty(1).Max());
    }

    /// <summary>The biome registered with a runtime id (see <see cref="BiomeMix.Main"/>).</summary>
    public ResourceId BiomeName(int runtimeId) => _biomeIds[runtimeId];

    /// <summary>
    /// The climate at a column (cells): temperature and moisture vary over several kilometres;
    /// mountain ranges run in long winding chains a few kilometres apart, in some parts of the
    /// world and not others.
    /// </summary>
    public Climate ClimateAt(int x, int z)
    {
        double mx = x * (double)Grid.CellSize, mz = z * (double)Grid.CellSize;
        // Fractal noise here has a spread (standard deviation) of about 0.135: scaled to about 0.2.
        var temperature = Math.Clamp(0.5 + _temperature.Fbm2(mx * 0.00016, mz * 0.00016, 3) * 1.5, 0, 1);
        var moisture = Math.Clamp(0.5 + _moisture.Fbm2(mx * 0.00022 + 40, mz * 0.00022, 3) * 1.5, 0, 1);
        // A range follows a zero line of a slow noise: strongest on its spine, fading over a kilometre or so.
        var line = Math.Abs(_rangeLines.Fbm2(mx * 0.00021, mz * 0.00021 - 70, 3)) / 0.135;
        var presence = SmoothStep(-0.6, 0.4, _rangePresence.Fbm2(mx * 0.0001, mz * 0.0001, 2) / 0.135);
        var ranges = Math.Exp(-line * line / (2 * 0.6 * 0.6)) * presence;
        return new Climate(temperature, moisture, ranges, Math.Sqrt(mx * mx + mz * mz));
    }

    /// <summary>The biomes at a column (cells), blended.</summary>
    public BiomeMix BiomeAt(int x, int z) => Mix(ClimateAt(x, z));

    /// <summary>
    /// Weighs every biome by how well the climate suits it (a bell curve round what it likes, on
    /// temperature, moisture and ranges), and by distance (none nearer the middle than its
    /// <see cref="BiomeType.MinDistance"/>, fully a kilometre further out). Squared, so one biome
    /// mostly wins and the blend between two stays a band a few hundred metres wide.
    /// </summary>
    private BiomeMix Mix(Climate c)
    {
        Span<double> weights = stackalloc double[_biomes.Length];
        double total = 0;
        var main = 0;
        for (var i = 0; i < _biomes.Length; i++)
        {
            var b = _biomes[i];
            double dt = c.Temperature - b.Temperature, dm = c.Moisture - b.Moisture, dr = (c.Ranges - b.Ranges) * 1.6;
            var fit = Math.Exp(-(dt * dt + dm * dm + dr * dr) / (2 * b.Spread * b.Spread));
            var reach = b.MinDistance <= 0 ? 1 : SmoothStep(b.MinDistance, b.MinDistance + 1000, c.Distance);
            if (!double.IsInfinity(b.MaxDistance))
                reach *= 1 - SmoothStep(b.MaxDistance, b.MaxDistance + 2000, c.Distance);
            var w = fit * reach;
            w *= w;
            weights[i] = w;
            total += w;
            if (w > weights[main])
                main = i;
        }
        if (total < 1e-12)
        {
            weights.Clear();
            weights[0] = total = 1; // nothing fits: the first (meadows)
            main = 0;
        }

        double lift = 0, hills = 0, ridges = 0, flatten = 0, trees = 0, pines = 0, treeLine = 0, snow = 0, snowy = 0;
        for (var i = 0; i < _biomes.Length; i++)
        {
            var w = weights[i] / total;
            if (w <= 0)
                continue;
            var b = _biomes[i];
            lift += w * b.Lift;
            hills += w * b.Hills;
            ridges += w * b.Ridges;
            flatten += w * b.Flatten;
            trees += w * b.Trees;
            pines += w * b.Pines;
            treeLine += w * b.TreeLine;
            if (!double.IsInfinity(b.SnowLine))
            {
                snow += w * b.SnowLine;
                snowy += w;
            }
        }
        // Snow where the biomes that have it hold most of the weight; it climbs as they fade.
        var snowLine = snowy < 0.05 ? double.PositiveInfinity : snow / snowy + (1 - snowy) * 400;
        return new BiomeMix(main, lift, hills, ridges, flatten, trees, pines, treeLine, snowLine, ridges / _tallestRidges);
    }
}
