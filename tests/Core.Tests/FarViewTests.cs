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

    [Fact]
    public void Far_trees_are_the_real_trees_in_blocks()
    {
        // A tile with forest near spawn, at full size: the very blocks the chunks get.
        var (key, blocks) = Enumerable.Range(0, 16)
            .Select(i => new FarTileKey(1, i % 4 - 2, i / 4 - 2))
            .Select(k => (k, FarView.TreeBlocks(Generator, k, 1)))
            .MaxBy(t => t.Item2.Count);
        Assert.True(blocks.Count > 1000, $"only {blocks.Count} tree blocks");
        int same = 0, checkedCount = 0;
        foreach (var ((x, y, z), id) in blocks)
        {
            if (Generator.SurfaceHeight(x, z) >= y)
                continue; // a trunk's foot reaching into the ground
            checkedCount++;
            var real = Generator.Trees.BlockAt(x, y, z);
            if (real == id || (Generator.Trees.IsLog(real) && !Generator.Trees.IsLog(id)))
                same++; // or another tree's wood through these leaves
        }
        Assert.True(same >= checkedCount * 0.99, $"{same} of {checkedCount}");

        // Coarser: trees of the same kind from a shared set of shapes, standing where the real
        // trees stand, so each big block lies at most one block away from a real tree's blocks.
        foreach (var size in new[] { 2, 4, 8 })
        {
            var coarse = FarView.TreeBlocks(Generator, key, size);
            Assert.NotEmpty(coarse);
            var near = 0;
            foreach (var (x, y, z) in coarse.Keys)
            {
                var any = false;
                for (var dy = -size; dy < 2 * size && !any; dy++)
                for (var dz = -size; dz < 2 * size && !any; dz++)
                for (var dx = -size; dx < 2 * size && !any; dx++)
                    any = blocks.ContainsKey((x * size + dx, y * size + dy, z * size + dz));
                    if (any)
                    near++;
            }
            Assert.True(near >= coarse.Count * 0.95, $"{near} of {coarse.Count} {size} m blocks near real trees");
            Assert.True(coarse.Count < blocks.Count / (size * 1.5), $"{coarse.Count} blocks of {size} m");
        }
    }

    [Fact]
    public void Tree_blocks_grow_with_distance()
    {
        Assert.Equal(1, FarView.TreeBlock(0));
        Assert.Equal(1, FarView.TreeBlock(1));
        Assert.Equal(2, FarView.TreeBlock(2));
        Assert.Equal(4, FarView.TreeBlock(3));
        Assert.Equal(8, FarView.TreeBlock(4));
    }

    private static double Hash(int i, int salt)
    {
        var h = (uint)(i * 73856093) ^ (uint)(salt * 19349663);
        h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
        return (h & 0xFFFFFF) / (double)0x1000000;
    }
}
