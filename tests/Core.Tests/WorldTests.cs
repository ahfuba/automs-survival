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
        for (var z = 0; z < 16; z += 5)
        for (var y = 0; y < 16; y += 3)
        for (var x = 0; x < 16; x += 5)
            Assert.Equal(generator.BlockAt(-16 + x, y, 32 + z), chunk.Get(x, y, z));
    }

    [Fact]
    public void Layers_are_in_order()
    {
        var generator = new TerrainGenerator(new WorldSettings { Seed = 1 }, Content);
        var height = generator.SurfaceHeight(10, 10);
        Assert.Equal(GameContent.Air, generator.BlockAt(10, height + 1, 10));
        Assert.True(Content.IsSolid(generator.BlockAt(10, height, 10)));
        Assert.Equal(Content.BlockId(BaseBlocks.StoneId), generator.BlockAt(10, -60, 10));
        Assert.Equal(Content.BlockId(BaseBlocks.DeepslateId), generator.BlockAt(10, -220, 10));
        Assert.Equal(Content.BlockId(BaseBlocks.BedrockId), generator.BlockAt(10, -256, 10));
    }

    [Fact]
    public void High_chunks_are_empty_without_storage()
    {
        var chunk = NewWorld(3).GetOrGenerate(new ChunkPos(0, 20, 0)); // Y 320+
        Assert.True(chunk.IsAllAir);
    }

    [Fact]
    public void Edits_raise_events_and_mark_chunk_modified()
    {
        var world = NewWorld(5);
        var pos = new BlockPos(1, -100, 1);
        BlockPos? changed = null;
        world.BlockChanged += (p, _, _) => changed = p;

        Assert.True(world.SetBlock(pos, GameContent.Air));
        Assert.Equal(pos, changed);
        Assert.True(world.GetOrGenerate(world.Topology.ChunkOf(pos)).IsModified);
        Assert.False(world.TryUnload(world.Topology.ChunkOf(pos)));
    }
}

public class MeshingTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    private static ushort[] SamplesWith(int size, params (int X, int Y, int Z)[] solids)
    {
        var n = size + 2;
        var samples = new ushort[n * n * n];
        var stone = Content.BlockId(BaseBlocks.StoneId);
        foreach (var (x, y, z) in solids)
            samples[(x + 1) + (y + 1) * n + (z + 1) * n * n] = stone;
        return samples;
    }

    [Fact]
    public void Empty_and_full_chunks_have_no_mesh()
    {
        var mesher = new SurfaceNetsMesher(Content);
        Assert.True(mesher.Mesh(SamplesWith(4), 4).IsEmpty);

        var full = SamplesWith(4);
        Array.Fill(full, Content.BlockId(BaseBlocks.StoneId));
        Assert.True(mesher.Mesh(full, 4).IsEmpty);
    }

    [Fact]
    public void Single_block_is_a_closed_shape_with_outward_clockwise_faces()
    {
        var mesh = new SurfaceNetsMesher(Content).Mesh(SamplesWith(4, (1, 1, 1)), 4);

        Assert.Equal(6 * 4, mesh.Positions.Length);   // six flat-shaded quads
        Assert.Equal(6 * 2 * 3, mesh.Indices.Length);

        var center = new Vector3(1.5f, 1.5f, 1.5f);
        for (var i = 0; i < mesh.Indices.Length; i += 3)
        {
            var a = mesh.Positions[mesh.Indices[i]];
            var b = mesh.Positions[mesh.Indices[i + 1]];
            var c = mesh.Positions[mesh.Indices[i + 2]];
            var ccwNormal = Vector3.Cross(b - a, c - a);
            var outward = (a + b + c) / 3 - center;
            // Clockwise from outside means the counter-clockwise normal points inward.
            Assert.True(Vector3.Dot(ccwNormal, outward) < 0, $"Triangle {i / 3} faces the wrong way.");
        }
    }

    [Fact]
    public void Zero_smoothness_gives_an_exact_cube()
    {
        var mesher = new SurfaceNetsMesher(Content) { Smoothness = 0 };
        var mesh = mesher.Mesh(SamplesWith(4, (1, 1, 1)), 4);
        Assert.All(mesh.Positions, p =>
        {
            Assert.Contains(p.X, new[] { 1f, 2f });
            Assert.Contains(p.Y, new[] { 1f, 2f });
            Assert.Contains(p.Z, new[] { 1f, 2f });
        });
    }

    [Fact]
    public void Zero_smoothness_terrain_is_made_of_unit_squares()
    {
        // Random bumpy terrain inside a 6³ chunk.
        var size = 6;
        var random = new Random(3);
        var solids = new List<(int, int, int)>();
        for (var z = -1; z <= size; z++)
        for (var x = -1; x <= size; x++)
        {
            var h = random.Next(0, 4);
            for (var y = -1; y <= h; y++)
                solids.Add((x, y, z));
        }
        var mesh = new SurfaceNetsMesher(Content) { Smoothness = 0 }.Mesh(SamplesWith(size, solids.ToArray()), size);

        for (var q = 0; q < mesh.Positions.Length; q += 4)
        {
            var a = mesh.Positions[q];
            var b = mesh.Positions[q + 1];
            var c = mesh.Positions[q + 2];
            var d = mesh.Positions[q + 3];
            Assert.Equal(1f, Vector3.Distance(a, b), 3);
            Assert.Equal(1f, Vector3.Distance(b, c), 3);
            Assert.Equal(1f, Vector3.Distance(c, d), 3);
            Assert.Equal(1f, Vector3.Distance(d, a), 3);
        }
    }

    [Fact]
    public void Flat_ground_gives_a_flat_surface_at_the_block_tops()
    {
        var size = 4;
        var solids = new List<(int, int, int)>();
        for (var z = -1; z <= size; z++)
        for (var x = -1; x <= size; x++)
        for (var y = -1; y <= 1; y++)
            solids.Add((x, y, z));

        var mesh = new SurfaceNetsMesher(Content).Mesh(SamplesWith(size, solids.ToArray()), size);
        Assert.False(mesh.IsEmpty);
        Assert.All(mesh.Positions, p => Assert.Equal(2f, p.Y, 3)); // top of layer y = 1
        Assert.All(mesh.Normals, nrm => Assert.True(nrm.Y > 0.99f));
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
