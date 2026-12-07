using System.Numerics;
using Automs.Core.Content;
using Automs.Core.Meshing;
using Automs.Core.Physics;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class TreeTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    private static VoxelWorld NewWorld() =>
        new(new WorldTopology(new WorldSettings { Seed = 99 }), Content, new TerrainGenerator(new WorldSettings { Seed = 99 }, Content));

    private static int Flat(int dx, int dz) => -1;

    [Theory]
    [InlineData(TreeSpecies.Oak)]
    [InlineData(TreeSpecies.Pine)]
    public void Grown_trees_are_the_same_every_time_and_taper_from_a_whole_block_foot(TreeSpecies species)
    {
        for (ulong seed = 1; seed < 40; seed++)
        {
            var cells = TreeGrowth.Grow(Content, species, seed, Flat);
            Assert.Equal(cells, TreeGrowth.Grow(Content, species, seed, Flat));
            var wood = cells.Where(c => Content.BranchTable[c.Id]).ToDictionary(c => (c.X, c.Y, c.Z));
            Assert.Equal(0, wood[(0, 0, 0)].Shape); // the trunk's foot is a whole block

            // Every piece of wood touches wood at least as thick (roots aside): it all hangs
            // together and tapers outward.
            foreach (var (pos, cell) in wood)
            {
                if (pos.Y == 0)
                    continue;
                var thicker = Enumerable.Range(0, 6).Select(BlockRotations.Vector)
                    .Any(d => wood.TryGetValue((pos.X + d.X, pos.Y + d.Y, pos.Z + d.Z), out var p) && Branches.Width(p.Shape) >= Branches.Width(cell.Shape));
                Assert.True(thicker, $"{species} {seed}: {pos} is thicker than all wood it touches");
                Assert.Equal(BlockRotations.Branch, cell.Rotation); // bark all round
            }
            Assert.Contains(wood.Values, c => Branches.Width(c.Shape) <= 2); // twigs

            // Leaves stay near wood and above the ground.
            var leaves = cells.Where(c => !Content.BranchTable[c.Id]).ToList();
            Assert.True(leaves.Count > wood.Count, $"{species} {seed}: only {leaves.Count} leaves");
            Assert.All(leaves, l => Assert.True(l.Y >= 1));
            Assert.All(leaves, l => Assert.Contains(wood.Keys, w => Math.Abs(w.X - l.X) <= 3 && Math.Abs(w.Y - l.Y) <= 3 && Math.Abs(w.Z - l.Z) <= 3));
            Assert.All(cells, c => Assert.True(Math.Abs(c.X) <= TreeGrowth.MaxRadius && Math.Abs(c.Z) <= TreeGrowth.MaxRadius && c.Y < TreeGrowth.MaxHeight));
        }
    }

    [Fact]
    public void Oaks_are_wide_and_pines_are_tall()
    {
        float Ratio(TreeSpecies species) => Enumerable.Range(1, 20).Average(seed =>
        {
            var cells = TreeGrowth.Grow(Content, species, (ulong)seed, Flat);
            var width = cells.Max(c => c.X) - cells.Min(c => c.X) + 1;
            var height = cells.Max(c => c.Y) + 1;
            return width / (float)height;
        });
        Assert.True(Ratio(TreeSpecies.Oak) > 1f, $"oaks {Ratio(TreeSpecies.Oak):0.00} wide for their height");
        Assert.True(Ratio(TreeSpecies.Pine) < 0.7f, $"pines {Ratio(TreeSpecies.Pine):0.00} wide for their height");
    }

    [Fact]
    public void Trees_grow_and_chunks_agree_with_block_queries_across_borders()
    {
        var settings = new WorldSettings { Seed = 99 };
        var generator = new TerrainGenerator(settings, Content);
        var topology = new WorldTopology(settings);
        var size = settings.ChunkSize;
        var logCount = 0;
        var leafCount = 0;
        var branches = 0;
        for (var cx = -4; cx <= 3; cx++)
        for (var cz = -4; cz <= 3; cz++)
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
                    if (Content.BranchTable[id])
                    {
                        logCount++;
                        if (chunk.GetShape(x, y, z) != 0)
                            branches++;
                    }
                    else if (Content.CutoutTable[id])
                        leafCount++;
                    if ((x + y + z) % 5 == 0) // a sample: single-cell queries are slow
                        Assert.Equal(generator.BlockAt(cx * size + x, (cy + dy) * size + y, cz * size + z), id);
                }
            }
        }
        Assert.True(logCount > 50, $"only {logCount} log cells");
        Assert.True(branches > logCount / 2, $"only {branches} of {logCount} logs are branches");
        Assert.True(leafCount > logCount, $"only {leafCount} leaf cells");
    }

    [Fact]
    public void Leaves_drop_nothing_logs_drop_themselves_and_twigs_drop_sticks()
    {
        var log = Content.BlockId(BaseBlocks.OakLogId);
        Assert.Equal(GameContent.NoItem, Content.DropOf(Content.BlockId(BaseBlocks.OakLeavesId)));
        Assert.Equal(Content.ItemId(BaseBlocks.OakLogId), Content.DropOf(log));
        Assert.Equal(3f, Content.Block(log).BreakSeconds);
        var stick = Content.ItemId(BaseItems.StickId);
        Assert.Equal(1, Brush.Drops(Content, [(log, (byte)2)])[stick]);
        Assert.Equal(1, Brush.Drops(Content, [(log, (byte)6)])[Content.ItemId(BaseBlocks.OakLogId)]);
        // Twigs snap at once; thick wood takes most of a log's time.
        Assert.True(Brush.BreakSeconds(Content, [(log, (byte)1)], null) < 0.3f);
        Assert.True(Brush.BreakSeconds(Content, [(log, (byte)7)], null) > 2f);
    }

    /// <summary>The root cell (trunk foot) of some generated tree.</summary>
    private static BlockPos FindTree(VoxelWorld world)
    {
        for (var z = -100; z <= 100; z++)
        for (var x = -100; x <= 100; x++)
        {
            var pos = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 1, z);
            if (Content.BranchTable[world.GetBlock(pos)] && world.GetShape(pos) == 0 &&
                Content.BranchTable[world.GetBlock(pos.Offset(0, 1, 0))])
                return pos;
        }
        throw new InvalidOperationException("no tree near the origin");
    }

    private static List<(BlockPos Pos, ushort Id)> Cut(VoxelWorld world, BlockPos pos)
    {
        var id = world.GetBlock(pos);
        world.SetBlock(pos, GameContent.Air);
        return [(pos, id)];
    }

    [Fact]
    public void Cutting_the_trunk_fells_the_whole_tree_with_its_leaves()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var foot = FindTree(world);
        var falling = felling.Detached(world, Cut(world, foot));
        var logs = falling.Where(f => felling.IsLog(f.Id)).ToList();
        Assert.True(logs.Count > 10, $"only {logs.Count} logs fell");
        Assert.True(falling.Count - logs.Count > logs.Count, $"only {falling.Count - logs.Count} leaves came along");
        Assert.DoesNotContain(falling, f => f.Pos.Y < foot.Y);
    }

    [Fact]
    public void Cutting_a_limb_drops_only_what_is_beyond_it()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var log = Content.BlockId(BaseBlocks.OakLogId);
        var ground = world.Generator.SurfaceHeight(0, 0);
        var foot = new BlockPos(0, ground + 1, 0);
        // A trunk 6 high with a limb out east at the top.
        for (var y = 0; y < 6; y++)
            world.Write(foot.Offset(0, y, 0), log, worked: false, shape: (byte)(y == 0 ? 0 : 6));
        for (var x = 1; x <= 4; x++)
            world.Write(foot.Offset(x, 5, 0), log, worked: false, shape: 3);
        var falling = felling.Detached(world, Cut(world, foot.Offset(2, 5, 0)));
        Assert.Equal([foot.Offset(3, 5, 0), foot.Offset(4, 5, 0)], falling.Select(f => f.Pos).Order(Comparer<BlockPos>.Create((a, b) => a.X.CompareTo(b.X))));
    }

    [Fact]
    public void Placed_logs_never_fell_anything()
    {
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var log = Content.BlockId(BaseBlocks.OakLogId);
        var ground = world.Generator.SurfaceHeight(0, 0);
        world.SetCells(VoxelWorld.Box(new BlockPos(0, ground + 1, 0), new BlockPos(0, ground + 6, 0)), log);
        Assert.Empty(felling.Detached(world, Cut(world, new BlockPos(0, ground + 1, 0))));
    }

    [Fact]
    public void Grown_trees_stand_apart_so_one_cut_fells_each()
    {
        // Neighbouring trees' crowns never grow into each other, or a cut tree would hang in its neighbour.
        var world = NewWorld();
        var felling = new TreeFelling(Content);
        var feet = new List<BlockPos>();
        for (var z = -120; z <= 120 && feet.Count < 6; z++)
        for (var x = -120; x <= 120 && feet.Count < 6; x++)
        {
            var pos = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 1, z);
            if (Content.BranchTable[world.GetBlock(pos)] && world.GetShape(pos) == 0 && Content.BranchTable[world.GetBlock(pos.Offset(0, 1, 0))])
                feet.Add(pos);
        }
        Assert.True(feet.Count >= 3, $"only {feet.Count} trees found");
        foreach (var foot in feet)
            Assert.True(felling.Detached(world, Cut(world, foot)).Count(f => felling.IsLog(f.Id)) > 5, $"the tree at {foot} stayed up");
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

    // ---- Branch shapes ----

    /// <summary>A world with a horizontal limb (width 4) running east at y = 401, from a whole log at x = 0.</summary>
    private static VoxelWorld Limb()
    {
        var world = NewWorld();
        var log = Content.BlockId(BaseBlocks.OakLogId);
        world.Write(new BlockPos(0, 401, 0), log, worked: false);
        for (var x = 1; x <= 4; x++)
            world.Write(new BlockPos(x, 401, 0), log, worked: false, rotation: 1, shape: 4);
        return world;
    }

    [Fact]
    public void A_branch_is_its_middle_and_arms_to_what_it_joins()
    {
        var world = Limb();
        Span<Box> boxes = stackalloc Box[Branches.MaxBoxes];
        var count = Branches.BoxesAt(new CellReader(world), new BlockPos(4, 401, 0), boxes);
        Assert.Equal(2, count); // middle, and the arm west to the limb (nothing east)
        Assert.Equal(new Vector3(4.25f, 401.25f, 0.25f), boxes[0].Min);
        Assert.Equal(new Vector3(4.75f, 401.75f, 0.75f), boxes[0].Max);
        Assert.Equal(4f, boxes[1].Min.X);

        // Only branches take shapes: a placed stone keeps none.
        world.Write(new BlockPos(9, 401, 0), Content.BlockId(BaseBlocks.StoneId), shape: 3);
        Assert.Equal(0, world.GetShape(new BlockPos(9, 401, 0)));
    }

    [Fact]
    public void A_branch_is_outlined_by_its_beams_not_its_whole_cell()
    {
        var reader = new CellReader(Limb());

        // A middle limb cell runs through both ends, half a metre thick.
        var middle = Branches.BoundsAt(reader, new BlockPos(2, 401, 0));
        Assert.Equal(new Box(new Vector3(2f, 401.25f, 0.25f), new Vector3(3f, 401.75f, 0.75f)), middle);

        // The tip joins only westward, so it stops at its middle's far face.
        var tip = Branches.BoundsAt(reader, new BlockPos(4, 401, 0));
        Assert.Equal(new Box(new Vector3(4f, 401.25f, 0.25f), new Vector3(4.75f, 401.75f, 0.75f)), tip);

        // A whole log is no branch: it keeps the whole-cell outline.
        Assert.Null(Branches.BoundsAt(reader, new BlockPos(0, 401, 0)));
    }

    [Fact]
    public void Players_stand_on_a_limb_and_slip_past_beside_it()
    {
        var world = Limb();
        var grid = new GridCollision(new CellReader(world));
        // Falling onto the limb lands on its top (401.75), not the cell's.
        var onTop = grid.Move(Box.Standing(new Vector3(2.5f, 403f, 0.5f), 0.3f, 1.8f), new Vector3(0, -3, 0));
        Assert.True(onTop.Landed);
        Assert.Equal(-1.25f, onTop.Moved.Y, 3);
        // Falling beside it (in the same cells) misses it.
        var beside = grid.Move(Box.Standing(new Vector3(2.5f, 403f, 0.95f), 0.04f, 0.2f), new Vector3(0, -2, 0));
        Assert.False(beside.HitY);
    }

    [Fact]
    public void Aiming_beside_a_twig_goes_past_it_and_at_it_hits_it()
    {
        var world = Limb();
        var parts = VoxelRaycast.BranchesOf(world);
        bool Solid(BlockPos p) => world.IsSolid(p);
        // Straight down through the limb's cell, beside the limb: no hit there.
        var past = VoxelRaycast.CastMeters(new Vector3(2.5f, 403f, 0.9f), -Vector3.UnitY, 1.9f, Solid, parts);
        Assert.Null(past);
        var hit = VoxelRaycast.CastMeters(new Vector3(2.5f, 403f, 0.5f), -Vector3.UnitY, 3f, Solid, parts);
        Assert.NotNull(hit);
        Assert.Equal(new BlockPos(2, 401, 0), hit.Value.Block);
        Assert.Equal(new BlockPos(0, 1, 0), hit.Value.Face);
        Assert.Equal(1.25f, hit.Value.Distance, 3);
    }

    [Fact]
    public void Branches_are_drawn_thin_and_hide_nothing()
    {
        const int size = 8;
        var n = size + 2;
        int Index(int x, int y, int z) => (x + 1) + (y + 1) * n + (z + 1) * n * n;
        var samples = new ushort[n * n * n];
        var shapes = new byte[n * n * n];
        var log = Content.BlockId(BaseBlocks.OakLogId);
        var stone = Content.BlockId(BaseBlocks.StoneId);
        samples[Index(3, 3, 3)] = log;
        shapes[Index(3, 3, 3)] = 2;
        samples[Index(3, 2, 3)] = stone; // ground under it: a root arm, and the stone's top still shows
        var mesh = new VoxelMesher(Content).Mesh(samples, size, shapes: shapes);
        var wood = Enumerable.Range(0, mesh.Positions.Length).Where(i => mesh.Faces[i].X == log).Select(i => mesh.Positions[i]).ToList();
        Assert.NotEmpty(wood);
        Assert.All(wood, p => Assert.InRange(p.X, 3.375f, 3.625f));
        Assert.Contains(Enumerable.Range(0, mesh.Positions.Length), i => mesh.Faces[i].X == stone && mesh.Normals[i].Y > 0.9f);
    }
}
