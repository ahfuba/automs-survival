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

    [Fact]
    public void Capturing_a_tree_takes_its_logs_and_leaves_from_the_trunk_base()
    {
        var world = NewWorld(Content);
        var felling = new TreeFelling(Content);
        BlockPos? found = null;
        for (var z = -40; z <= 40 && found is null; z++)
        for (var x = -40; x <= 40 && found is null; x++)
        {
            var pos = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 1, z);
            if (felling.IsLog(world.GetBlock(pos)))
                found = pos;
        }
        var bottom = found ?? throw new InvalidOperationException("no tree near the origin");

        // Aim at a leaf high up: the capture still finds the whole tree and its base.
        var top = bottom;
        while (felling.IsLog(world.GetBlock(top with { Y = top.Y + 1 })))
            top = top with { Y = top.Y + 1 };
        var design = TreeDesign.Capture(world, top with { Y = top.Y + 1 }, out var problem);

        Assert.NotNull(design);
        Assert.Null(problem);
        Assert.Contains(new TreeDesignBlock(0, 0, 0, Log), design.Blocks);
        Assert.Contains(design.Blocks, b => b.Block == Leaves);
        Assert.DoesNotContain(design.Blocks, b => b.Y < 0);
        Assert.Equal(TreeDesign.Oak, design.Grows);
        Assert.All(design.Blocks, b => Assert.Equal(world.GetBlock(new BlockPos(bottom.X + b.X, bottom.Y + b.Y, bottom.Z + b.Z)), Content.BlockId(b.Block)));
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
        Assert.True(world.Generator.Trees.MaxRadius >= 3);
        var leaves = content.BlockId(Leaves);
        var felling = new TreeFelling(content);

        var trees = 0;
        for (var z = -40; z <= 40; z++)
        for (var x = -40; x <= 40; x++)
        {
            var bottom = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 1, z);
            if (!felling.IsLog(world.GetBlock(bottom)))
                continue;
            trees++;
            // Five logs high, a leaf right on top, and the odd leaf three out in one of four directions.
            for (var y = 0; y < 5; y++)
                Assert.True(felling.IsLog(world.GetBlock(bottom with { Y = bottom.Y + y })));
            Assert.Equal(leaves, world.GetBlock(bottom with { Y = bottom.Y + 5 }));
            var at = bottom.Y + 4;
            // (Unless the ground is in the way there: trees never dig into it.)
            var odd = new[] { (3, 0), (-3, 0), (0, 3), (0, -3) }.Count(d => world.GetBlock(new BlockPos(x + d.Item1, at, z + d.Item2)) != GameContent.Air);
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

        var mesher = new SurfaceNetsMesher(Content);
        var mesh = mesher.Mesh(samples, size);
        var leafQuads = mesh.Faces.Count(f => (ushort)f.X == leaves) / 4;
        Assert.Equal(6 + 6 - 1, leafQuads);
        Assert.All(mesh.Faces.Where(f => (ushort)f.X == leaves), f => Assert.True(CutoutMesher.IsCutout(f.W)));
        Assert.All(mesh.Faces.Where(f => (ushort)f.X == log), f => Assert.False(CutoutMesher.IsCutout(f.W)));
        // The log's top shows through the leaves now (it's drawn by the ordinary pass).
        Assert.Equal(6, mesh.Faces.Count(f => (ushort)f.X == log) / 4);

        // Collision: leaves are ordinary blocks, one closed surface with the log.
        var collision = mesher.Mesh(samples, size, collision: true);
        Assert.DoesNotContain(collision.Faces, f => CutoutMesher.IsCutout(f.W));
        Assert.Equal(4 + 5, collision.Faces.Count(f => (ushort)f.X == leaves) / 4);
    }
}
