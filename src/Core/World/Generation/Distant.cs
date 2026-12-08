namespace Automs.Core.World.Generation;

/// <summary>
/// What the world looks like from far away at one column, for the long view.
/// </summary>
/// <param name="Ground">Height of the ground, in metres (world Y): the land's broad shape, without
/// the metre-scale roughness, caves and overhangs that don't show at a distance.</param>
/// <param name="Block">The block on top (grass, sand, a kind of rock…).</param>
/// <param name="Water">Height of the water's surface in metres (the sea, a lake or a river), or
/// NaN where the ground is dry.</param>
/// <param name="Forest">How much of the ground the tree crowns cover, 0–1.</param>
/// <param name="Pines">Of those trees, the share that are pines, 0–1.</param>
public readonly record struct DistantPoint(float Ground, ushort Block, float Water, float Forest, float Pines);

public sealed partial class TerrainGenerator
{
    /// <summary>
    /// The world at one column as seen from afar (cells in). Follows the same rules as the chunks,
    /// so far terrain lines up with the near terrain when it loads, but skips what can't be seen
    /// from hundreds of metres: a few times cheaper than <see cref="SurfaceHeight"/>, and no cache.
    /// Thread-safe.
    /// </summary>
    public DistantPoint Distant(int x, int z)
    {
        var column = PointColumn(x, z);
        var ground = column.Base;
        ushort block;
        switch (column.Top)
        {
            case Ground.Grass: block = _grass; break;
            case Ground.Sand: block = _sand; break;
            case Ground.Gravel: block = _gravel; break;
            case Ground.Clay: block = _clay; break;
            case Ground.Snow: block = _snow; break;
            default:
                // The kind of rock at the surface, from the same 3D noises the chunks use.
                var y = (int)Math.Floor(ground);
                block = RockAt(new Fixed(column, this), x, y, z);
                break;
        }

        double water = double.NaN;
        if (column.Lake != NoLake && column.Lake > ground)
            water = column.Lake + 1; // the lake's top cell is full
        else if (ground < _settings.SeaLevel)
            water = _settings.SeaLevel + 1;

        float forest = 0, pines = 0;
        if (block == _grass)
            (forest, pines) = Trees.Cover(x, z, (int)Math.Floor(ground) - _settings.SeaLevel);

        return new DistantPoint((float)(ground * Grid.CellSize), block,
            (float)(water * Grid.CellSize), forest, pines);
    }

    /// <summary>A point source with its column already known (saves working it out again).</summary>
    private sealed class Fixed(Column column, TerrainGenerator g) : ISource
    {
        private readonly PointSource _rest = new(g);
        public Column Col(int x, int z) => column;
        public bool Shape(int x, int y, int z) => _rest.Shape(x, y, z);
        public bool Carved(int x, int y, int z) => _rest.Carved(x, y, z);
        public double Overhang(int x, int y, int z) => _rest.Overhang(x, y, z);
        public double Cheese(int x, int y, int z) => _rest.Cheese(x, y, z);
        public double TunnelA(int x, int y, int z) => _rest.TunnelA(x, y, z);
        public double TunnelB(int x, int y, int z) => _rest.TunnelB(x, y, z);
        public double TunnelSize(int x, int y, int z) => _rest.TunnelSize(x, y, z);
        public double RockA(int x, int y, int z) => _rest.RockA(x, y, z);
        public double RockB(int x, int y, int z) => _rest.RockB(x, y, z);
        public Vein? Vein(int kind, int x, int y, int z) => _rest.Vein(kind, x, y, z);
        public Geode? Geode(int x, int y, int z) => _rest.Geode(x, y, z);
        public Boulder? Boulder(int x, int z) => _rest.Boulder(x, z);
        public Spire? Spire(int x, int z) => _rest.Spire(x, z);
    }
}
