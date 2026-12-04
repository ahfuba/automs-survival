using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class TreeTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    [Fact]
    public void Trees_grow_and_chunks_agree_with_block_queries_across_borders()
    {
        var settings = new WorldSettings { Seed = 99 };
        var generator = new TerrainGenerator(settings, Content);
        var topology = new WorldTopology(settings);
        var logs = new[] { Content.BlockId(BaseBlocks.OakLogId), Content.BlockId(BaseBlocks.PineLogId) };
        var leaves = new[] { Content.BlockId(BaseBlocks.OakLeavesId), Content.BlockId(BaseBlocks.PineLeavesId) };

        var logCount = 0;
        var leafCount = 0;
        for (var cx = -3; cx <= 2; cx++)
        for (var cz = -3; cz <= 2; cz++)
        {
            var surface = generator.SurfaceHeight(cx * 16 + 8, cz * 16 + 8);
            var cy = topology.ChunkOf(new BlockPos(0, surface, 0)).Y;
            for (var dy = 0; dy <= 1; dy++)
            {
                var chunk = generator.Generate(new ChunkPos(cx, cy + dy, cz));
                for (var x = 0; x < 16; x++)
                for (var y = 0; y < 16; y++)
                for (var z = 0; z < 16; z++)
                {
                    var id = chunk.Get(x, y, z);
                    var wx = cx * 16 + x;
                    var wy = (cy + dy) * 16 + y;
                    var wz = cz * 16 + z;
                    Assert.Equal(generator.BlockAt(wx, wy, wz), id);
                    if (logs.Contains(id)) logCount++;
                    if (leaves.Contains(id)) leafCount++;
                }
            }
        }
        Assert.True(logCount > 10, $"only {logCount} log blocks");
        Assert.True(leafCount > logCount, $"only {leafCount} leaf blocks");
    }

    [Fact]
    public void Leaves_drop_nothing_and_logs_drop_themselves()
    {
        Assert.Equal(GameContent.NoItem, Content.DropOf(Content.BlockId(BaseBlocks.OakLeavesId)));
        Assert.Equal(Content.ItemId(BaseBlocks.OakLogId), Content.DropOf(Content.BlockId(BaseBlocks.OakLogId)));
        Assert.Equal(3f, Content.Block(Content.BlockId(BaseBlocks.OakLogId)).BreakSeconds);
    }

    private static VoxelWorld NewWorld() =>
        new(new WorldTopology(new WorldSettings { Seed = 99 }), Content, new TerrainGenerator(new WorldSettings { Seed = 99 }, Content));

    /// <summary>The bottom log of some generated tree, and the tree's trunk height.</summary>
    private static (BlockPos Base, int Trunk) FindTree(VoxelWorld world)
    {
        var felling = new TreeFelling(Content);
        for (var z = -40; z <= 40; z++)
        for (var x = -40; x <= 40; x++)
        {
            var ground = world.Generator.SurfaceHeight(x, z);
            var pos = new BlockPos(x, ground + 1, z);
            if (!felling.IsLog(world.GetBlock(pos)))
                continue;
            var trunk = 0;
            while (felling.IsLog(world.GetBlock(pos with { Y = pos.Y + trunk })))
                trunk++;
            return (pos, trunk);
        }
        throw new InvalidOperationException("no tree near the origin");
    }

    [Fact]
    public void Cutting_the_bottom_log_fells_the_whole_tree_with_its_leaves()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var (bottom, trunk) = FindTree(world);
        var id = world.GetBlock(bottom);
        world.SetBlock(bottom, GameContent.Air);

        var falling = felling.Detached(world, bottom, id);
        var logs = falling.Where(f => felling.IsLog(f.Id)).ToList();
        Assert.Equal(trunk - 1, logs.Count);
        Assert.All(logs, l => Assert.Equal(bottom.X, l.Pos.X));
        Assert.True(falling.Count > logs.Count + 10, $"only {falling.Count - logs.Count} leaves came along");
        Assert.All(falling, f => Assert.Contains(Content.Blocks.Get(f.Id).Id.Path, new[] { "oak_log", "oak_leaves", "pine_log", "pine_leaves" }));
    }

    [Fact]
    public void Cutting_higher_up_leaves_the_stump_standing()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var (bottom, trunk) = FindTree(world);
        var cut = bottom with { Y = bottom.Y + 2 };
        var id = world.GetBlock(cut);
        world.SetBlock(cut, GameContent.Air);

        var logs = felling.Detached(world, cut, id).Where(f => felling.IsLog(f.Id)).ToList();
        Assert.Equal(trunk - 3, logs.Count);
        Assert.All(logs, l => Assert.True(l.Pos.Y > cut.Y));
    }

    [Fact]
    public void Placed_logs_and_cut_leaves_never_fell_anything()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var log = Content.BlockId(BaseBlocks.OakLogId);
        var ground = world.Generator.SurfaceHeight(0, 0);
        for (var y = 1; y <= 4; y++)
            world.SetBlock(new BlockPos(0, ground + y, 0), log);
        var bottom = new BlockPos(0, ground + 1, 0);
        world.SetBlock(bottom, GameContent.Air);
        Assert.Empty(felling.Detached(world, bottom, log));

        var (treeBottom, trunk) = FindTree(world);
        var leaf = treeBottom with { Y = treeBottom.Y + trunk + 1 };
        Assert.Empty(felling.Detached(world, leaf, world.GetBlock(leaf)));
    }

    [Fact]
    public void A_trunk_broken_in_the_middle_splits_into_pieces_and_leaves_are_fragile()
    {
        var blocks = new List<BlockPos>();
        for (var x = 0; x < 8; x++)
            if (x != 3)
                blocks.Add(new BlockPos(x, 0, 0));
        blocks.Add(new BlockPos(4, 1, 1)); // touches x = 4 only at an edge: still the same piece

        var pieces = TreeFelling.Pieces(blocks);
        Assert.Equal(2, pieces.Count);
        Assert.Equal(5, pieces[0].Count);
        Assert.Equal(3, pieces[1].Count);

        var leaves = Content.Block(Content.BlockId(BaseBlocks.OakLeavesId)).Material.ImpactThreshold;
        var log = Content.Block(Content.BlockId(BaseBlocks.OakLogId)).Material.ImpactThreshold;
        Assert.True(leaves < 3f && log > 3 * leaves);
    }
}
