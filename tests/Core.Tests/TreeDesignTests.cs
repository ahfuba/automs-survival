using Automs.Core.Content;
using Automs.Core.Ids;
using Automs.Core.Meshing;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class TreeDesignTests
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private static readonly ResourceId Log = BaseBlocks.OakLogId;
    private static readonly ResourceId Leaves = BaseBlocks.OakLeavesId;

    private static VoxelWorld NewWorld(GameContent content) =>
        new(new WorldTopology(new WorldSettings { Seed = 99 }), content, new TerrainGenerator(new WorldSettings { Seed = 99 }, content));

    /// <summary>A five-log trunk, a cross of leaves on top, and one odd leaf three blocks out (to see turns).</summary>
    private static TreeDesign Plus()
    {
        var blocks = new List<TreeDesignBlock>();
        for (var y = 0; y < 5; y++)
            blocks.Add(new(0, y, 0, Log));
        blocks.AddRange([new(1, 4, 0, Leaves), new(-1, 4, 0, Leaves), new(0, 4, 1, Leaves), new(0, 4, -1, Leaves), new(0, 5, 0, Leaves), new(3, 4, 0, Leaves)]);
        return new TreeDesign("plus", TreeDesign.Oak, blocks);
    }

    [Fact]
    public void A_design_survives_saving_and_loading()
    {
        var design = Plus();
        var loaded = TreeDesign.Parse("plus", design.ToJson());
        Assert.Equal(design.Grows, loaded.Grows);
        Assert.Equal(design.Blocks.OrderBy(b => (b.X, b.Y, b.Z)), loaded.Blocks.OrderBy(b => (b.X, b.Y, b.Z)));
        Assert.Equal(TreeDesign.Fingerprint([design]), TreeDesign.Fingerprint([loaded]));
        Assert.NotEqual(TreeDesign.Fingerprint([design]), TreeDesign.Fingerprint([design with { Grows = TreeDesign.Pine }]));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"grows\": \"palm\", \"blocks\": {}}")]
    [InlineData("{\"blocks\": {\"base:oak_log\": [[0, 0]]}}")]
    [InlineData("{\"grows\": \"oak\"}")]
    public void Broken_design_files_are_refused(string json) =>
        Assert.Throws<FormatException>(() => TreeDesign.Parse("bad", json));

    /// <summary>Builds a design's blocks as 4 × 4 × 4 cells rooted at <paramref name="root"/>.</summary>
    private static void Build(VoxelWorld world, TreeDesign design, BlockPos root)
    {
        const int b = Grid.BlockCells;
        foreach (var block in design.Blocks)
        {
            var min = new BlockPos(root.X + block.X * b, root.Y + block.Y * b, root.Z + block.Z * b);
            world.SetCells(VoxelWorld.Box(min, new BlockPos(min.X + b - 1, min.Y + b - 1, min.Z + b - 1)), world.Content.BlockId(block.Block), worked: false, block.Rotation);
        }
    }

    [Fact]
    public void Capturing_a_tree_built_off_the_metre_grid_gives_back_its_cells()
    {
        var world = NewWorld(Content);
        // A trunk with a branch and a crown (all connected), rooted 2 and 3 cells off any 1 m line, up in the air.
        var blocks = new List<TreeDesignBlock>();
        for (var y = 0; y < 5; y++)
            blocks.Add(new(0, y, 0, Log));
        blocks.Add(new(1, 3, 0, Log, 1));
        blocks.AddRange([new(1, 4, 0, Leaves), new(-1, 4, 0, Leaves), new(0, 4, 1, Leaves), new(0, 4, -1, Leaves), new(0, 5, 0, Leaves), new(2, 4, 0, Leaves)]);
        var built = new TreeDesign("", TreeDesign.Oak, blocks);
        Build(world, built, new BlockPos(2, 1600, -5));

        // Aim at a leaf high up: the capture still finds the whole tree and its base.
        var design = TreeDesign.Capture(world, new BlockPos(3, 1600 + 5 * 4 + 1, -4), out var problem);

        Assert.Null(problem);
        Assert.NotNull(design);
        Assert.Equal(TreeDesign.Oak, design.Grows);
        Assert.Equal(TreeDesign.CellScale, design.Scale);
        // Every cell, counted from the middle of the trunk's bottom layer (x 2–5, z −5 to −2).
        Assert.Equal(built.Blocks.Count * Grid.CellsPerBlock, design.Blocks.Count);
        var anchor = new BlockPos(3, 1600, -4);
        Assert.All(design.Blocks, b =>
        {
            var pos = new BlockPos(anchor.X + b.X, anchor.Y + b.Y, anchor.Z + b.Z);
            Assert.Equal(world.GetBlock(pos), Content.BlockId(b.Block));
            Assert.Equal(world.GetRotation(pos), b.Rotation);
        });
        Assert.Contains(new TreeDesignBlock(0, 0, 0, Log), design.Blocks);
    }

    [Fact]
    public void A_design_in_cells_survives_saving_and_loading_and_grows_cell_for_cell()
    {
        var blocks = new List<TreeDesignBlock>();
        for (var y = 0; y < 20; y++)
            blocks.Add(new(0, y, 0, Log));
        blocks.Add(new(1, 12, 0, Log, BlockRotations.Branch));
        blocks.Add(new(5, 20, 0, Leaves)); // five cells out: shows which way it was turned
        var design = new TreeDesign("thin", TreeDesign.Oak, blocks, TreeDesign.CellScale);
        var loaded = TreeDesign.Parse("thin", design.ToJson());
        Assert.Equal(TreeDesign.CellScale, loaded.Scale);
        Assert.Equal(design.Blocks.OrderBy(b => (b.X, b.Y, b.Z)), loaded.Blocks.OrderBy(b => (b.X, b.Y, b.Z)));

        var content = GameContent.CreateBase();
        content.TreeDesigns = [loaded];
        var world = NewWorld(content);
        var log = content.BlockId(Log);
        var trees = 0;
        for (var z = -160; z <= 160; z++)
        for (var x = -160; x <= 160; x++)
        {
            var bottom = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 1, z);
            if (world.GetBlock(bottom) != log)
                continue;
            trees++;
            // One cell thin: nothing beside it at the trunk's foot.
            Assert.NotEqual(log, world.GetBlock(bottom with { X = x + 1 }));
            Assert.NotEqual(log, world.GetBlock(bottom with { X = x - 1 }));
            // The branch keeps bark all round whichever way the tree is turned.
            var branch = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) }
                .Select(d => new BlockPos(x + d.Item1, bottom.Y + 12, z + d.Item2)).Single(p => world.GetBlock(p) == log);
            Assert.Equal(BlockRotations.Branch, world.GetRotation(branch));
            Assert.Equal(content.BlockId(Leaves), world.GetBlock(new BlockPos(x + (branch.X - x) * 5, bottom.Y + 20, z + (branch.Z - z) * 5)));
        }
        Assert.True(trees > 3, $"only {trees} trees");
    }

    [Fact]
    public void Grown_designs_are_the_same_every_time_stand_on_the_ground_and_keep_their_leaves_near_wood()
    {
        var first = TreeGrowth.All().ToList();
        var again = TreeGrowth.All().ToList();
        Assert.Equal(first.Select(d => d.Design.ToJson()), again.Select(d => d.Design.ToJson()));
        foreach (var (name, design) in first)
        {
            Assert.Equal(TreeDesign.CellScale, design.Scale);
            Assert.DoesNotContain(design.Blocks, b => b.Y < 0);
            var logs = design.Blocks.Where(b => b.Block == BaseBlocks.OakLogId || b.Block == BaseBlocks.PineLogId).ToList();
            Assert.Contains(logs, b => (b.X, b.Y, b.Z) == (0, 0, 0));
            Assert.True(logs.Count < TreeFelling.MaxLogs, $"{name}: too many logs to fell");
            // Every leaf close enough to the wood to come down with the tree.
            var wood = logs.Select(b => (b.X, b.Y, b.Z)).ToHashSet();
            var reach = TreeFelling.LeafReach;
            foreach (var leaf in design.Blocks.Where(b => b.Block == BaseBlocks.OakLeavesId || b.Block == BaseBlocks.PineLeavesId).Where((_, i) => i % 37 == 0))
                Assert.True(wood.Any(w => Math.Abs(w.X - leaf.X) <= reach && Math.Abs(w.Y - leaf.Y) <= reach && Math.Abs(w.Z - leaf.Z) <= reach), $"{name}: a leaf at {leaf} is far from the wood");
        }
    }

    [Fact]
    public void Capturing_a_generated_tree_takes_its_logs_and_leaves_from_the_trunk_base()
    {
        var world = NewWorld(Content);
        var felling = new TreeFelling(Content);
        BlockPos? found = null;
        for (var z = -160; z <= 160 && found is null; z++)
        for (var x = -160; x <= 160 && found is null; x++)
        {
            var pos = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 1, z);
            if (felling.IsLog(world.GetBlock(pos)))
                found = pos;
        }
        var bottom = found ?? throw new InvalidOperationException("no tree near the origin");
        var top = bottom;
        while (felling.IsLog(world.GetBlock(top with { Y = top.Y + 1 })))
            top = top with { Y = top.Y + 1 };
        var design = TreeDesign.Capture(world, top with { Y = top.Y + 1 }, out var problem);

        Assert.NotNull(design);
        Assert.Null(problem);
        Assert.Contains(new TreeDesignBlock(0, 0, 0, Log), design.Blocks);
        Assert.Contains(design.Blocks, b => b.Block == Leaves);
        Assert.DoesNotContain(design.Blocks, b => b.Y < 0);
        // The trunk, straight up from the base: 4–6 m (less where the ground covers its foot).
        var trunk = design.Blocks.Count(b => b.X == 0 && b.Z == 0 && b.Block == Log);
        Assert.InRange(trunk, 3 * Grid.BlockCells, 6 * Grid.BlockCells);
    }

    [Fact]
    public void Capturing_needs_a_tree()
    {
        var world = NewWorld(Content);
        var ground = new BlockPos(0, world.Generator.SurfaceHeight(0, 0), 0);
        Assert.Null(TreeDesign.Capture(world, ground, out var problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public void The_world_grows_saved_designs_instead_of_the_built_in_trees()
    {
        var content = GameContent.CreateBase();
        content.TreeDesigns = [Plus()];
        var world = NewWorld(content);
        Assert.True(world.Generator.Trees.MaxRadius >= 3 * Grid.BlockCells);
        var leaves = content.BlockId(Leaves);
        var felling = new TreeFelling(content);

        var trees = 0;
        var seen = new HashSet<BlockPos>();
        for (var z = -160; z <= 160; z++)
        for (var x = -160; x <= 160; x++)
        {
            var bottom = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 1, z);
            if (!felling.IsLog(world.GetBlock(bottom)))
                continue;
            // Five metres of logs (less where the ground covers the base), then the leaf on top.
            var top = bottom;
            while (felling.IsLog(world.GetBlock(top with { Y = top.Y + 1 })))
                top = top with { Y = top.Y + 1 };
            Assert.InRange(top.Y - bottom.Y + 1, 1, 5 * Grid.BlockCells);
            Assert.Equal(leaves, world.GetBlock(top with { Y = top.Y + 1 }));
            if (seen.Add(top with { X = top.X & ~31, Z = top.Z & ~31 }))
                trees++;
            // The odd leaf: three metres out in one of four directions.
            var at = top.Y;
            const int o = 3 * Grid.BlockCells;
            // (Unless the ground is in the way there: trees never dig into it.)
            var odd = new[] { (o, 0), (-o, 0), (0, o), (0, -o) }.Count(d => world.GetBlock(new BlockPos(x + d.Item1, at, z + d.Item2)) != GameContent.Air);
            Assert.True(odd >= 1, $"tree at {bottom} has no odd leaf");
        }
        Assert.True(trees > 3, $"only {trees} trees");
    }

    [Fact]
    public void Leaves_are_see_through_cubes_with_every_face_but_those_against_opaque_blocks()
    {
        const int size = 16;
        var n = size + 2;
        int Index(int x, int y, int z) => (x + 1) + (y + 1) * n + (z + 1) * n * n;
        var samples = new ushort[n * n * n];
        var leaves = Content.BlockId(Leaves);
        var log = Content.BlockId(Log);
        samples[Index(5, 5, 5)] = leaves;
        samples[Index(6, 5, 5)] = leaves; // two leaves side by side: the faces between them both show
        samples[Index(5, 4, 5)] = log;    // a log under one: that face is covered

        var mesher = new VoxelMesher(Content);
        var mesh = mesher.Mesh(samples, size);
        // The faces between the two leaves both show (+X and −X twice); tops, fronts and backs merge; the log covers one bottom.
        var leafQuads = mesh.Faces.Count(f => (ushort)f.X == leaves) / 4;
        Assert.Equal(2 + 2 + 1 + 1 + 1 + 1, leafQuads);
        Assert.All(mesh.Faces.Where(f => (ushort)f.X == leaves), f => Assert.True(VoxelMesher.IsCutout(f.W)));
        Assert.All(mesh.Faces.Where(f => (ushort)f.X == log), f => Assert.False(VoxelMesher.IsCutout(f.W)));
        // The log's top shows through the leaves.
        Assert.Equal(6, mesh.Faces.Count(f => (ushort)f.X == log) / 4);
    }
}
