using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Xunit;

namespace Automs.Core.Tests;

/// <summary>Changes to the world (digging, building, felling) as the long view sees them.</summary>
public class FarEditsTests
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private static readonly WorldSettings Settings = new() { Seed = 20261202 };

    [Fact]
    public void A_felled_tree_a_pit_and_a_hut_show_from_afar()
    {
        var generator = new TerrainGenerator(Settings, Content);
        var world = new VoxelWorld(new WorldTopology(Settings), Content, generator);
        var size = Settings.ChunkSize;

        // A tree near spawn, and the chunk column it stands in.
        (int X, int Ground, int Z, TreeCell[] Cells)? found = null;
        generator.Trees.ForEachTree(-200, -200, 200, 200, (x, ground, z, cells) => found ??= (x, ground, z, cells));
        Assert.NotNull(found);
        var tree = found!.Value;
        int cx = FarColumn.FloorDiv(tree.X, size), cz = FarColumn.FloorDiv(tree.Z, size);
        var before = FarColumn.Summarize(world, cx, cz, tree.Ground, tree.Ground);
        Assert.Contains(before.Blocks, b => b.X == tree.X && b.Y == tree.Ground + 2 && b.Z == tree.Z); // its trunk (the foot is buried)

        // Fell it: every cell of it in this column goes.
        int low = int.MaxValue, high = int.MinValue;
        foreach (var c in tree.Cells)
        {
            var at = new BlockPos(tree.X + c.X, tree.Ground + c.Y, tree.Z + c.Z);
            if (FarColumn.FloorDiv(at.X, size) == cx && FarColumn.FloorDiv(at.Z, size) == cz && world.GetBlock(at) == c.Id)
            {
                world.SetBlock(at, GameContent.Air);
                (low, high) = (Math.Min(low, at.Y), Math.Max(high, at.Y));
            }
        }

        // A pit three deep and a hollow 3×3×3 hut of planks, on open ground (nothing of a tree over it).
        var open = Enumerable.Range(0, size * size).Select(i => (X: cx * size + i % size, Z: cz * size + i / size))
            .Where(p => !before.Blocks.Any(b => Math.Abs(b.X - p.X) <= 2 && Math.Abs(b.Z - p.Z) <= 2) && before.GroundAt(p.X, p.Z) is not null)
            .ToList();
        Assert.True(open.Count > 2, "no open ground in the column");
        var pit = open[0];
        var pitTop = before.GroundAt(pit.X, pit.Z)!.Value.Surface;
        for (var y = pitTop - 3; y < pitTop; y++)
            world.SetBlock(new BlockPos(pit.X, y, pit.Z), GameContent.Air);
        var hut = open.First(p => Math.Abs(p.X - pit.X) > 3 || Math.Abs(p.Z - pit.Z) > 3);
        var floor = before.GroundAt(hut.X, hut.Z)!.Value.Surface;
        var planks = Content.BlockId(BaseBlocks.OakPlanksId);
        var hutCells = new List<BlockPos>();
        for (var dy = 0; dy < 3; dy++)
        for (var dz = -1; dz <= 1; dz++)
        for (var dx = -1; dx <= 1; dx++)
            if (dx != 0 || dy != 1 || dz != 0) // hollow in the middle
            {
                var at = new BlockPos(hut.X + dx, floor + dy, hut.Z + dz);
                if (FarColumn.FloorDiv(at.X, size) == cx && FarColumn.FloorDiv(at.Z, size) == cz && world.GetBlock(at) == GameContent.Air)
                {
                    world.SetBlock(at, planks);
                    hutCells.Add(at);
                }
            }
        low = Math.Min(low, pitTop - 3);
        high = Math.Max(high, floor + 3);

        var after = FarColumn.Summarize(world, cx, cz, low, high);
        Assert.DoesNotContain(after.Blocks, b => b.X == tree.X && b.Y == tree.Ground + 2 && b.Z == tree.Z);
        Assert.Equal(pitTop - 3, after.GroundAt(pit.X, pit.Z)!.Value.Surface);
        Assert.NotEmpty(hutCells);
        foreach (var cell in hutCells)
            Assert.Contains(new FarBlock(cell.X, cell.Y, cell.Z, planks), after.Blocks);
        Assert.Equal(floor, after.GroundAt(hut.X, hut.Z)!.Value.Surface); // the hut stands on the ground, it isn't ground

        // Sent and back again, it's the same.
        Assert.True(FarColumn.Decode(after.Encode()).SameAs(after));

        // The long view draws it so.
        var edits = new FarEdits();
        edits.Set(after);
        var key = new FarTileKey(0, (int)Math.Floor((double)pit.X / FarView.TileSize(0)), (int)Math.Floor((double)pit.Z / FarView.TileSize(0)));
        var points = FarView.Sample(generator, key, edits);
        var (x0, z0) = FarView.Corner(key);
        var n = FarView.Quads + 3;
        var point = points[(pit.X - x0 + 1) + (pit.Z - z0 + 1) * n];
        Assert.Equal((pitTop - 3) * Grid.CellSize, point.Ground);

        var hutKey = new FarTileKey(0, (int)Math.Floor((double)hut.X / FarView.TileSize(0)), (int)Math.Floor((double)hut.Z / FarView.TileSize(0)));
        var blocks = FarView.TreeBlocks(generator, hutKey, 1, edits);
        Assert.Equal(planks, blocks[(hutCells[0].X, hutCells[0].Y, hutCells[0].Z)]);
        var treeKey = new FarTileKey(0, (int)Math.Floor((double)tree.X / FarView.TileSize(0)), (int)Math.Floor((double)tree.Z / FarView.TileSize(0)));
        Assert.False(FarView.TreeBlocks(generator, treeKey, 1, edits).ContainsKey((tree.X, tree.Ground + 2, tree.Z)));
        Assert.True(FarView.TreeBlocks(generator, treeKey, 1).ContainsKey((tree.X, tree.Ground + 2, tree.Z))); // the seed alone still has it
    }
}
