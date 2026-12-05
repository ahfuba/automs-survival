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
        const int size = 32;

        var logCount = 0;
        var leafCount = 0;
        for (var cx = -2; cx <= 1; cx++)
        for (var cz = -2; cz <= 1; cz++)
        {
            var surface = generator.SurfaceHeight(cx * size + size / 2, cz * size + size / 2);
            var cy = topology.ChunkOf(new BlockPos(0, surface, 0)).Y;
            for (var dy = 0; dy <= 2; dy++)
            {
                var chunk = generator.Generate(new ChunkPos(cx, cy + dy, cz));
                for (var x = 0; x < size; x++)
                for (var y = 0; y < size; y++)
                for (var z = 0; z < size; z++)
                {
                    var id = chunk.Get(x, y, z);
                    if (logs.Contains(id)) logCount++;
                    if (leaves.Contains(id)) leafCount++;
                    if ((x + y + z) % 7 == 0) // a sample: single-cell queries are slow
                        Assert.Equal(generator.BlockAt(cx * size + x, (cy + dy) * size + y, cz * size + z), id);
                }
            }
        }
        Assert.True(logCount > 10 * Grid.CellsPerBlock, $"only {logCount} log cells");
        Assert.True(leafCount > logCount, $"only {leafCount} leaf cells");
    }

    [Fact]
    public void Tree_blocks_are_whole_metres_of_cells()
    {
        // Every generated log or leaf comes in 4 × 4 × 4 cells, lined up on its tree's root.
        var world = NewWorld();
        var (bottom, trunk) = FindTree(world);
        Assert.Equal(0, trunk % Grid.BlockCells);
        var felling = new TreeFelling(Content);
        var x0 = bottom.X;
        while (felling.IsLog(world.GetBlock(bottom with { X = x0 - 1 })))
            x0--;
        var z0 = bottom.Z;
        while (felling.IsLog(world.GetBlock(bottom with { Z = z0 - 1 })))
            z0--;
        for (var dz = 0; dz < Grid.BlockCells; dz++)
        for (var dx = 0; dx < Grid.BlockCells; dx++)
            Assert.True(felling.IsLog(world.GetBlock(new BlockPos(x0 + dx, bottom.Y + Grid.BlockCells, z0 + dz))));
        Assert.False(felling.IsLog(world.GetBlock(new BlockPos(x0 + Grid.BlockCells, bottom.Y + Grid.BlockCells, z0))));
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

    /// <summary>A bottom log cell of some generated tree, and how many log cells its column has.</summary>
    private static (BlockPos Base, int Trunk) FindTree(VoxelWorld world)
    {
        var felling = new TreeFelling(Content);
        for (var z = -160; z <= 160; z++)
        for (var x = -160; x <= 160; x++)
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

    /// <summary>Breaks the log cells of the 1 m around a trunk at height <paramref name="y"/> (what a tool does), returning them.</summary>
    private static List<(BlockPos Pos, ushort Id)> CutTrunk(VoxelWorld world, BlockPos trunk, int y)
    {
        var felling = new TreeFelling(Content);
        var removed = new List<(BlockPos, ushort)>();
        foreach (var p in VoxelWorld.Box(new BlockPos(trunk.X - 3, y, trunk.Z - 3), new BlockPos(trunk.X + 3, y + 3, trunk.Z + 3)))
        {
            var id = world.GetBlock(p);
            if (!felling.IsLog(id))
                continue;
            removed.Add((p, id));
            world.SetBlock(p, GameContent.Air);
        }
        return removed;
    }

    /// <summary>The natural log cells of a trunk from height <paramref name="fromY"/> up.</summary>
    private static int LogsAbove(VoxelWorld world, BlockPos trunk, int fromY)
    {
        var felling = new TreeFelling(Content);
        return VoxelWorld.Box(new BlockPos(trunk.X - 3, fromY, trunk.Z - 3), new BlockPos(trunk.X + 3, fromY + 80, trunk.Z + 3))
            .Count(p => felling.IsLog(world.GetBlock(p)));
    }

    [Fact]
    public void Cutting_the_bottom_log_fells_the_whole_tree_with_its_leaves()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var (bottom, _) = FindTree(world);
        var logsAbove = LogsAbove(world, bottom, bottom.Y + 4);
        var removed = CutTrunk(world, bottom, bottom.Y);
        Assert.NotEmpty(removed); // up to 64 cells (the ground may cover part of the base)

        var falling = felling.Detached(world, removed);
        var logs = falling.Where(f => felling.IsLog(f.Id)).ToList();
        Assert.Equal(logsAbove, logs.Count);
        Assert.All(logs, l => Assert.InRange(l.Pos.X, bottom.X - 3, bottom.X + 3));
        Assert.True(falling.Count > logs.Count + 10 * Grid.CellsPerBlock, $"only {falling.Count - logs.Count} leaf cells came along");
        Assert.All(falling, f => Assert.Contains(Content.Blocks.Get(f.Id).Id.Path, new[] { "oak_log", "oak_leaves", "pine_log", "pine_leaves" }));
    }

    [Fact]
    public void Grown_trees_stand_apart_and_one_chop_through_the_trunk_fells_each()
    {
        // With the real designs, branches of neighbouring trees must never grow into each other,
        // or a cut tree stays hanging from its neighbour.
        var content = GameContent.CreateBase();
        content.TreeDesigns = TreeGrowth.All().Select(d => d.Design with { Name = d.Name }).ToList();
        var settings = new WorldSettings { Seed = 99 };
        var world = new VoxelWorld(new WorldTopology(settings), content, new TerrainGenerator(settings, content));
        var felling = new TreeFelling(content);

        var bases = new List<BlockPos>();
        for (var z = -200; z <= 200 && bases.Count < 6; z += 3)
        for (var x = -200; x <= 200 && bases.Count < 6; x += 3)
        {
            var at = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 8, z);
            if (!felling.IsLog(world.GetBlock(at)) || bases.Any(b => Math.Abs(b.X - x) < 24 && Math.Abs(b.Z - z) < 24))
                continue;
            // The middle of the trunk at this height.
            var trunk = VoxelWorld.Box(at.Offset(-6, 0, -6), at.Offset(6, 0, 6)).Where(p => felling.IsLog(world.GetBlock(p))).ToList();
            bases.Add(new BlockPos((int)trunk.Average(p => p.X), at.Y, (int)trunk.Average(p => p.Z)));
        }
        Assert.True(bases.Count >= 3, $"only {bases.Count} trees found");

        foreach (var trunk in bases)
        {
            // One 1 m chop into the middle of the trunk: the rest of it snaps (it's thicker than that).
            var removed = VoxelWorld.Box(trunk.Offset(-2, -2, -2), trunk.Offset(1, 1, 1))
                .Select(p => (Pos: p, Id: world.GetBlock(p))).Where(c => felling.IsLog(c.Id)).ToList();
            world.SetCells(removed.Select(c => c.Pos), GameContent.Air);
            var hinge = felling.Hinge(world, removed);
            var snapped = hinge.Select(p => (Pos: p, Id: world.GetBlock(p))).ToList();
            world.SetCells(hinge, GameContent.Air);
            var falling = felling.Detached(world, [.. removed, .. snapped]);
            Assert.True(falling.Count(f => felling.IsLog(f.Id)) > 100, $"the tree at {trunk} stayed up");
        }
    }

    [Fact]
    public void A_cut_through_less_than_half_a_trunk_holds()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var log = Content.BlockId(BaseBlocks.OakLogId);
        var ground = world.Generator.SurfaceHeight(0, 0);
        // A natural trunk 8 cells across.
        foreach (var p in VoxelWorld.Box(new BlockPos(0, ground + 1, 0), new BlockPos(7, ground + 40, 7)))
            world.Write(p, log, worked: false);
        var nick = VoxelWorld.Box(new BlockPos(0, ground + 10, 0), new BlockPos(2, ground + 13, 7)).Select(p => (Pos: p, Id: log)).ToList();
        world.SetCells(nick.Select(n => n.Pos), GameContent.Air);
        Assert.Empty(felling.Hinge(world, nick)); // 3 of 8 across: it holds
        var deeper = VoxelWorld.Box(new BlockPos(3, ground + 10, 0), new BlockPos(4, ground + 13, 7)).Select(p => (Pos: p, Id: log)).ToList();
        world.SetCells(deeper.Select(n => n.Pos), GameContent.Air);
        Assert.Equal(3 * 8 * 4, felling.Hinge(world, deeper).Count); // 5 of 8 cut in all, so the last 3 snap
    }

    [Fact]
    public void Cutting_higher_up_leaves_the_stump_standing()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var (bottom, _) = FindTree(world);
        var cutY = bottom.Y + 2 * Grid.BlockCells;
        var logsAbove = LogsAbove(world, bottom, cutY + 4);
        var removed = CutTrunk(world, bottom, cutY);

        var logs = felling.Detached(world, removed).Where(f => felling.IsLog(f.Id)).ToList();
        Assert.Equal(logsAbove, logs.Count);
        Assert.All(logs, l => Assert.True(l.Pos.Y > cutY + 3));
        Assert.True(felling.IsLog(world.GetBlock(bottom)));
    }

    [Fact]
    public void Placed_logs_and_cut_leaves_never_fell_anything()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var log = Content.BlockId(BaseBlocks.OakLogId);
        var ground = world.Generator.SurfaceHeight(0, 0);
        world.SetCells(VoxelWorld.Box(new BlockPos(0, ground + 1, 0), new BlockPos(3, ground + 16, 3)), log);
        var cut = VoxelWorld.Box(new BlockPos(0, ground + 1, 0), new BlockPos(3, ground + 4, 3)).Select(p => (p, log)).ToList();
        world.SetCells(cut.Select(c => c.p), GameContent.Air);
        Assert.Empty(felling.Detached(world, cut));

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
