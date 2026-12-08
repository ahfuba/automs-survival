using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Xunit;

namespace Automs.Core.Tests;

public class FarViewTests
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private static readonly WorldSettings Settings = new() { Seed = 20261202 };
    private static readonly TerrainGenerator Generator = new(Settings, Content);

    [Fact]
    public void The_view_reaches_across_the_whole_world()
    {
        var view = new FarView(Settings);
        var diagonal = Math.Sqrt(2) * Settings.WidthBlocks * Grid.CellSize;
        Assert.True(FarView.HalfWidth(view.Levels - 1) >= diagonal);
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(-37.5, 811.2)]
    [InlineData(5000.3, -6100.9)]
    [InlineData(-8191.0, -8191.0)]
    [InlineData(1023.9, 63.99)]
    public void Tiles_cover_every_spot_in_the_world_once(double x, double z)
    {
        var view = new FarView(Settings);
        var tiles = view.Tiles(x, z).ToHashSet();
        Assert.Equal(tiles.Count, view.Tiles(x, z).Count); // no tile twice
        // The tile under the viewer is the finest.
        Assert.Contains(new FarTileKey(0, (int)Math.Floor(x / FarView.TileSize(0)), (int)Math.Floor(z / FarView.TileSize(0))), tiles);

        double min = Settings.MinX * Grid.CellSize, max = min + Settings.WidthBlocks * Grid.CellSize;
        for (var pz = min + 3.5; pz < max; pz += 41)
        for (var px = min + 1.5; px < max; px += 41)
        {
            var covering = 0;
            for (var level = 0; level < view.Levels; level++)
            {
                var size = FarView.TileSize(level);
                if (tiles.Contains(new FarTileKey(level, (int)Math.Floor(px / size), (int)Math.Floor(pz / size))))
                    covering++;
            }
            Assert.True(covering == 1, $"({px}, {pz}) is covered by {covering} tiles");
        }
    }

    [Fact]
    public void Detail_falls_off_with_distance()
    {
        var view = new FarView(Settings);
        foreach (var tile in view.Tiles(0, 0))
        {
            var (x0, z0) = FarView.Corner(tile);
            var size = FarView.TileSize(tile.Level);
            // Nearest point of the tile to the viewer.
            var dx = Math.Max(0, Math.Max(x0, -(x0 + size)));
            var dz = Math.Max(0, Math.Max(z0, -(z0 + size)));
            var distance = Math.Max(dx, dz);
            // Quads no bigger than a sixtieth of the distance (about ten pixels on a full HD screen).
            if (tile.Level > 0)
                Assert.True(FarView.Spacing(tile.Level) <= distance / 60.0 + 1e-9, $"{tile} at {distance} m");
        }
    }

    [Fact]
    public void Far_terrain_follows_the_real_ground()
    {
        int near = 0, same = 0, count = 0;
        for (var i = 0; i < 400; i++)
        {
            int x = (int)(Hash(i, 1) * 12000) - 6000, z = (int)(Hash(i, 2) * 12000) - 6000;
            var far = Generator.Distant(x, z);
            var top = Generator.SurfaceHeight(x, z) + 1; // the top of the topmost solid cell
            count++;
            if (Math.Abs(far.Ground - top) <= 6)
                near++;
            if (far.Block == Generator.SurfaceBlock(x, z))
                same++;
            if (top <= Settings.SeaLevel - 2)
                Assert.Equal(Settings.SeaLevel + 1, far.Water);
        }
        Assert.True(near >= count * 0.95, $"{near} of {count} within 6 m");
        Assert.True(same >= count * 0.8, $"{same} of {count} with the same top block");
    }

    [Fact]
    public void Forests_only_on_grass()
    {
        var grass = Content.BlockId(BaseBlocks.GrassId);
        var forested = 0;
        for (var i = 0; i < 400; i++)
        {
            int x = (int)(Hash(i, 3) * 12000) - 6000, z = (int)(Hash(i, 4) * 12000) - 6000;
            var far = Generator.Distant(x, z);
            if (far.Forest > 0)
            {
                forested++;
                Assert.Equal(grass, far.Block);
            }
        }
        Assert.True(forested > 20);
    }

    private static double Hash(int i, int salt)
    {
        var h = (uint)(i * 73856093) ^ (uint)(salt * 19349663);
        h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
        return (h & 0xFFFFFF) / (double)0x1000000;
    }
}
