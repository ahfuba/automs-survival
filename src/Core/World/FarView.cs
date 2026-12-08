using Automs.Core.World.Generation;

namespace Automs.Core.World;

/// <summary>One square of far terrain: its detail level and where it is on that level's grid.</summary>
public readonly record struct FarTileKey(int Level, int X, int Z);

/// <summary>
/// The layout of the long view: square tiles of terrain in rings around the viewer, each ring
/// twice as coarse and twice as wide as the one inside it (a clipmap). Detail falls off with
/// distance at the rate things shrink on screen, so every ring looks about as sharp as the next:
/// a quad covers about the same number of pixels near and far.
/// </summary>
/// <remarks>
/// <para>A tile on level <c>L</c> has <see cref="Quads"/> × <see cref="Quads"/> quads of
/// <c>2^L</c> metres. Level 0 has 1 m quads and covers the area of the loaded chunks (it shows
/// while they load and where they're out of reach up or down); each level covers a square of
/// <c>4 × Margin</c> of its tiles around the viewer, minus the middle, which the level inside it
/// covers exactly (regions are kept aligned to even tiles so that this works).</para>
/// <para>Enough levels to reach the far side of the world from anywhere in it: what the eye can
/// see is limited by the world and the haze, not by a draw distance.</para>
/// </remarks>
public sealed class FarView
{
    /// <summary>Quads along a tile's edge.</summary>
    public const int Quads = 32;

    /// <summary>Tiles kept round each level's inner hole on every side.</summary>
    public const int Margin = 2;

    private readonly WorldSettings _settings;

    public FarView(WorldSettings settings, int? levels = null)
    {
        _settings = settings;
        if (levels is { } given)
            Levels = given;
        else
        {
            // Reach the farthest corner of the world from the opposite corner.
            double reach = Math.Sqrt((double)settings.WidthBlocks * settings.WidthBlocks + (double)settings.DepthBlocks * settings.DepthBlocks) * Grid.CellSize;
            var l = 0;
            while (HalfWidth(l) < reach)
                l++;
            Levels = l + 1;
        }
    }

    /// <summary>How many levels of detail there are.</summary>
    public int Levels { get; }

    /// <summary>Metres between samples on a level.</summary>
    public static int Spacing(int level) => 1 << level;

    /// <summary>A tile's edge in metres.</summary>
    public static int TileSize(int level) => Quads << level;

    /// <summary>Roughly how far a level reaches from the viewer (metres).</summary>
    public static double HalfWidth(int level) => 2.0 * Margin * TileSize(level);

    /// <summary>A tile's south-west corner, in metres.</summary>
    public static (int X, int Z) Corner(FarTileKey key) => (key.X * TileSize(key.Level), key.Z * TileSize(key.Level));

    /// <summary>
    /// The tiles to draw for a viewer at (<paramref name="x"/>, <paramref name="z"/>) metres, by
    /// level, finest first. Together they cover each spot once. Tiles wholly outside the world are
    /// left out.
    /// </summary>
    public List<FarTileKey> Tiles(double x, double z)
    {
        var tiles = new List<FarTileKey>();
        // Level 0: a square of 4 × Margin tiles round the viewer, starting on an even tile.
        int size0 = TileSize(0);
        int cx = (int)Math.Floor(x / size0), cz = (int)Math.Floor(z / size0);
        int loX = FloorEven(cx - 2 * Margin), loZ = FloorEven(cz - 2 * Margin);
        int hiX = loX + 4 * Margin - 1, hiZ = loZ + 4 * Margin - 1;
        AddRegion(tiles, 0, loX, loZ, hiX, hiZ, null);
        for (var level = 1; level < Levels; level++)
        {
            // The hole: exactly what the level inside covers (its region is aligned, so it halves evenly).
            var hole = (loX / 2, loZ / 2, (hiX + 1) / 2 - 1, (hiZ + 1) / 2 - 1);
            loX = FloorEven(hole.Item1 - Margin);
            loZ = FloorEven(hole.Item2 - Margin);
            hiX = CeilOdd(hole.Item3 + Margin);
            hiZ = CeilOdd(hole.Item4 + Margin);
            AddRegion(tiles, level, loX, loZ, hiX, hiZ, hole);
        }
        return tiles;
    }

    private void AddRegion(List<FarTileKey> tiles, int level, int loX, int loZ, int hiX, int hiZ, (int, int, int, int)? hole)
    {
        for (var tz = loZ; tz <= hiZ; tz++)
        for (var tx = loX; tx <= hiX; tx++)
        {
            if (hole is var (hx0, hz0, hx1, hz1) && tx >= hx0 && tx <= hx1 && tz >= hz0 && tz <= hz1)
                continue;
            var key = new FarTileKey(level, tx, tz);
            if (InWorld(key))
                tiles.Add(key);
        }
    }

    /// <summary>Whether any of a tile lies inside the world.</summary>
    public bool InWorld(FarTileKey key)
    {
        var (x0, z0) = Corner(key);
        var size = TileSize(key.Level);
        double minX = _settings.MinX * Grid.CellSize, minZ = _settings.MinZ * Grid.CellSize;
        double maxX = minX + _settings.WidthBlocks * Grid.CellSize, maxZ = minZ + _settings.DepthBlocks * Grid.CellSize;
        return z0 + size > minZ && z0 < maxZ && (_settings.WrapEastWest || (x0 + size > minX && x0 < maxX));
    }

    private static int FloorEven(int v) => v & ~1;
    private static int CeilOdd(int v) => v | 1;

    /// <summary>
    /// The samples of one tile: (<see cref="Quads"/> + 3)² of them, one ring past its edges for
    /// working out slopes. Sample (i, j) is at the corner plus (i − 1, j − 1) × spacing.
    /// </summary>
    public static DistantPoint[] Sample(TerrainGenerator generator, FarTileKey key)
    {
        const int n = Quads + 3;
        var (x0, z0) = Corner(key);
        var s = Spacing(key.Level);
        var points = new DistantPoint[n * n];
        for (var j = 0; j < n; j++)
        for (var i = 0; i < n; i++)
        {
            int x = x0 + (i - 1) * s, z = z0 + (j - 1) * s;
            points[i + j * n] = generator.Distant(Cell(x), Cell(z));
        }
        return points;
    }

    private static int Cell(int metres) => metres * Grid.CellsPerMeter;
}
