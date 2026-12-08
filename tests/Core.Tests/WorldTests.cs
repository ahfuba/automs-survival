using System.Numerics;
using Automs.Core.Content;
using Automs.Core.Meshing;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public class GenerationTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    private static VoxelWorld NewWorld(long seed) =>
        new(new WorldTopology(new WorldSettings { Seed = seed }), Content,
            new TerrainGenerator(new WorldSettings { Seed = seed }, Content));

    [Fact]
    public void Same_seed_gives_identical_chunks()
    {
        var a = NewWorld(42).GetOrGenerate(new ChunkPos(3, 0, -2));
        var b = NewWorld(42).GetOrGenerate(new ChunkPos(3, 0, -2));
        Assert.Equal(a.Cells, b.Cells);
    }

    [Fact]
    public void Chunk_generation_matches_single_block_queries()
    {
        var settings = new WorldSettings { Seed = 7 };
        var generator = new TerrainGenerator(settings, Content);
        var pos = new ChunkPos(-1, 0, 2);
        var chunk = generator.Generate(pos);
        var size = settings.ChunkSize;
        for (var z = 0; z < size; z += 3)
        for (var y = 0; y < size; y += 2)
        for (var x = 0; x < size; x += 3)
            Assert.Equal(generator.BlockAt(-size + x, y, 2 * size + z), chunk.Get(x, y, z));
    }

    [Fact]
    public void Layers_are_in_order()
    {
        var generator = new TerrainGenerator(new WorldSettings { Seed = 1 }, Content);
        var height = generator.SurfaceHeight(10, 10);
        Assert.Equal(GameContent.Air, generator.BlockAt(10, height + 1, 10));
        Assert.True(Content.IsSolid(generator.BlockAt(10, height, 10)));
        Assert.Equal(Content.BlockId(BaseBlocks.BedrockId), generator.BlockAt(10, Grid.Cells(-256), 10));

        // Rock in kinds in the stone layer, deepslate (or basalt) under it.
        var rocks = Content.BlockTags.Get(BaseBlocks.Rocks).Select(e => e.RuntimeId).ToHashSet();
        int Count(int fromY, int toY, ushort id)
        {
            var n = 0;
            for (var x = 0; x < 400; x += 23)
            for (var y = fromY; y <= toY; y += 7)
                n += generator.BlockAt(x, y, x / 2) == id ? 1 : 0;
            return n;
        }
        var deepslate = Content.BlockId(BaseBlocks.DeepslateId);
        var stone = Content.BlockId(BaseBlocks.StoneId);
        Assert.True(Count(-250, -175, deepslate) > Count(-250, -175, stone) * 5);
        Assert.True(Count(-140, -40, stone) > Count(-140, -40, deepslate) * 5);
        var solid = 0;
        for (var y = -150; y < -40; y++)
            solid += rocks.Contains(generator.BlockAt(5, y, 5)) ? 1 : 0;
        Assert.True(solid > 60, $"only {solid} of 110 cells are rock");
    }

    [Fact]
    public void Ground_has_a_grass_cell_over_metres_of_dirt()
    {
        var generator = new TerrainGenerator(new WorldSettings { Seed = 1 }, Content);
        // Find a grassy spot (not beach or bare rock).
        for (var x = 0; x < 4000; x += 37)
        {
            var height = generator.SurfaceHeight(x, 0);
            if (generator.BlockAt(x, height, 0) != Content.BlockId(BaseBlocks.GrassId))
                continue;
            Assert.Equal(Content.BlockId(BaseBlocks.DirtId), generator.BlockAt(x, height - 1, 0));
            if (generator.BlockAt(x, height - Grid.Cells(3), 0) != Content.BlockId(BaseBlocks.DirtId))
                continue; // thin soil (rocky country): look for deeper soil
            return;
        }
        Assert.Fail("No grass found.");
    }

    [Fact]
    public void High_chunks_are_empty_without_storage()
    {
        var chunk = NewWorld(3).GetOrGenerate(new ChunkPos(0, 39, 0)); // 624 m up
        Assert.True(chunk.IsAllAir);
        Assert.Null(chunk.Cells);
    }

    [Fact]
    public void Deep_chunks_are_mostly_deepslate()
    {
        var chunk = NewWorld(3).GetOrGenerate(new ChunkPos(0, -13, 0)); // 208 m down
        var deepslate = Content.BlockId(BaseBlocks.DeepslateId);
        var count = 0;
        for (var i = 0; i < 16 * 16 * 16; i++)
            count += chunk.Get(i) == deepslate ? 1 : 0;
        Assert.True(count > 1500, $"{count} deepslate");
    }

    [Fact]
    public void A_uniform_chunk_unpacks_when_edited()
    {
        var chunk = Chunk.Filled(new ChunkPos(0, 0, 0), 32, 7);
        chunk.Set(1, 2, 3, GameContent.Air);
        Assert.NotNull(chunk.Cells);
        Assert.Equal(GameContent.Air, chunk.Get(1, 2, 3));
        Assert.Equal((ushort)7, chunk.Get(0, 0, 0));
        Assert.True(chunk.IsWorked(1, 2, 3));
    }

    [Fact]
    public void Box_edits_raise_one_region_event()
    {
        var world = NewWorld(5);
        var events = new List<(BlockPos, BlockPos)>();
        world.RegionChanged += (min, max) => events.Add((min, max));
        var glass = Content.BlockId(BaseBlocks.GlassId); // nothing generates glass, so every cell changes
        var changed = world.SetCells(VoxelWorld.Box(new BlockPos(0, -200, 0), new BlockPos(3, -197, 3)), glass);
        Assert.Equal(64, changed.Count);
        Assert.Equal([(new BlockPos(0, -200, 0), new BlockPos(3, -197, 3))], events);
    }

    [Fact]
    public void Edits_raise_events_and_mark_chunk_modified()
    {
        var world = NewWorld(5);
        var pos = new BlockPos(1, -100, 1);
        BlockPos? changed = null;
        world.RegionChanged += (min, max) => changed = min == max ? min : null;

        Assert.True(world.SetBlock(pos, Content.BlockId(BaseBlocks.GlassId)));
        Assert.Equal(pos, changed);
        Assert.True(world.GetOrGenerate(world.Topology.ChunkOf(pos)).IsModified);
        Assert.False(world.TryUnload(world.Topology.ChunkOf(pos)));
    }
}

public class MeshingTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    private static ushort[] SamplesWith(int size, params (int X, int Y, int Z)[] solids) =>
        SamplesOf(size, BaseBlocks.StoneId, solids);

    private static ushort[] SamplesOf(int size, Automs.Core.Ids.ResourceId block, params (int X, int Y, int Z)[] solids)
    {
        var n = size + 2;
        var samples = new ushort[n * n * n];
        var id = Content.BlockId(block);
        foreach (var (x, y, z) in solids)
            samples[(x + 1) + (y + 1) * n + (z + 1) * n * n] = id;
        return samples;
    }

    [Fact]
    public void Empty_and_full_chunks_have_no_mesh()
    {
        var mesher = new VoxelMesher(Content);
        Assert.True(mesher.Mesh(SamplesWith(4), 4).IsEmpty);

        var full = SamplesWith(4);
        Array.Fill(full, Content.BlockId(BaseBlocks.StoneId));
        Assert.True(mesher.Mesh(full, 4).IsEmpty);
    }

    [Fact]
    public void A_box_that_is_not_a_cube_is_meshed_whole()
    {
        // A column 2 × 7 × 3 cells, filling a 2 × 7 × 3 box: six merged quads, spanning it all.
        int sx = 2, sy = 7, sz = 3, nx = sx + 2, ny = sy + 2;
        var samples = new ushort[nx * ny * (sz + 2)];
        var stone = Content.BlockId(BaseBlocks.StoneId);
        for (var z = 0; z < sz; z++)
        for (var y = 0; y < sy; y++)
        for (var x = 0; x < sx; x++)
            samples[(x + 1) + (y + 1) * nx + (z + 1) * nx * ny] = stone;

        var mesh = new VoxelMesher(Content).Mesh(samples, sx, sy, sz, cellSize: 1f);

        Assert.Equal(6 * 4, mesh.Positions.Length);
        Assert.Equal(2f, mesh.Positions.Max(p => p.X));
        Assert.Equal(7f, mesh.Positions.Max(p => p.Y));
        Assert.Equal(3f, mesh.Positions.Max(p => p.Z));
        Assert.Equal(0f, mesh.Positions.Min(p => Math.Min(p.X, Math.Min(p.Y, p.Z))));
    }

    [Fact]
    public void A_single_cell_is_a_metre_cube_with_outward_clockwise_faces()
    {
        var mesh = new VoxelMesher(Content).Mesh(SamplesWith(4, (1, 1, 1)), 4);

        Assert.Equal(6 * 4, mesh.Positions.Length);   // six quads
        Assert.Equal(6 * 2 * 3, mesh.Indices.Length);
        Assert.All(mesh.Positions, p =>
        {
            Assert.Contains(p.X, new[] { 1f, 2f });
            Assert.Contains(p.Y, new[] { 1f, 2f });
            Assert.Contains(p.Z, new[] { 1f, 2f });
        });

        var center = new Vector3(1.5f);
        for (var i = 0; i < mesh.Indices.Length; i += 3)
        {
            var a = mesh.Positions[mesh.Indices[i]];
            var b = mesh.Positions[mesh.Indices[i + 1]];
            var c = mesh.Positions[mesh.Indices[i + 2]];
            var ccwNormal = Vector3.Cross(b - a, c - a);
            var outward = (a + b + c) / 3 - center;
            // Clockwise from outside means the counter-clockwise normal points inward.
            Assert.True(Vector3.Dot(ccwNormal, outward) < 0, $"Triangle {i / 3} faces the wrong way.");
            Assert.True(Vector3.Dot(mesh.Normals[mesh.Indices[i]], outward) > 0);
        }
    }

    [Fact]
    public void A_metre_of_ground_is_one_quad_on_top()
    {
        const int size = 8;
        var cells = new List<(int, int, int)>();
        for (var z = 0; z < 4; z++)
        for (var x = 0; x < 4; x++)
            cells.Add((x, 0, z));
        var mesh = new VoxelMesher(Content).Mesh(SamplesOf(size, BaseBlocks.GrassId, cells.ToArray()), size);
        var tops = Enumerable.Range(0, mesh.Positions.Length / 4).Where(q => mesh.Normals[q * 4].Y > 0.99f).ToList();
        Assert.Single(tops);
        Assert.Equal(6, mesh.Positions.Length / 4); // a 1 m × 1 m × 0.25 m slab: six faces
        Assert.Equal(BlockRotations.Top, (int)mesh.Textures[tops[0] * 4].X);
    }

    [Fact]
    public void Different_blocks_are_not_merged()
    {
        const int size = 8;
        var samples = SamplesOf(size, BaseBlocks.GrassId, (0, 0, 0));
        var n = size + 2;
        samples[2 + 1 * n + 1 * n * n] = Content.BlockId(BaseBlocks.DirtId); // (1, 0, 0)
        var mesh = new VoxelMesher(Content).Mesh(samples, size);
        Assert.Equal(2, Enumerable.Range(0, mesh.Positions.Length / 4).Count(q => mesh.Normals[q * 4].Y > 0.99f));
    }

    [Fact]
    public void Steps_show_their_side_faces()
    {
        // Ground one cell high, then two: the step's riser is drawn.
        const int size = 8;
        var cells = new List<(int, int, int)>();
        for (var x = 0; x < size; x++)
        {
            cells.Add((x, 0, 0));
            if (x >= 4)
                cells.Add((x, 1, 0));
        }
        var mesh = new VoxelMesher(Content).Mesh(SamplesWith(size, cells.ToArray()), size);
        Assert.Contains(Enumerable.Range(0, mesh.Positions.Length), i => mesh.Normals[i].X < -0.99f && mesh.Positions[i].Y > 0.25f);
    }

    [Fact]
    public void Bigger_cells_for_models()
    {
        var mesh = new VoxelMesher(Content).Mesh(SamplesWith(4, (1, 1, 1)), 4, cellSize: 1f);
        Assert.All(mesh.Positions, p => Assert.Contains(p.X, new[] { 1f, 2f }));
    }
}

public class RaycastTests
{
    [Fact]
    public void Hits_the_first_solid_block_and_reports_the_face()
    {
        var hit = VoxelRaycast.Cast(new Vector3(0.5f, 5.5f, 0.5f), -Vector3.UnitY, 10, p => p.Y <= 1);
        Assert.NotNull(hit);
        Assert.Equal(new BlockPos(0, 1, 0), hit.Value.Block);
        Assert.Equal(new BlockPos(0, 2, 0), hit.Value.Adjacent);
    }

    [Fact]
    public void Misses_beyond_max_distance()
    {
        Assert.Null(VoxelRaycast.Cast(new Vector3(0.5f, 50f, 0.5f), -Vector3.UnitY, 10, p => p.Y <= 1));
    }
}
