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
    public void Worked_cells_are_drawn_nearly_as_cubes_even_in_smooth_materials()
    {
        var size = 4;
        var n = size + 2;
        var samples = SamplesOf(size, BaseBlocks.SandId, (1, 1, 1));
        var worked = new bool[samples.Length];
        worked[2 + 2 * n + 2 * n * n] = true; // the sand block at (1, 1, 1) was placed by a player

        var mesher = new SurfaceNetsMesher(Content);
        var natural = mesher.Mesh(samples, size);
        var placed = mesher.Mesh(samples, size, default, worked);

        static float MaxCornerDistance(MeshData mesh) => mesh.Positions.Max(p =>
            Vector3.Distance(p, new Vector3(MathF.Round(p.X), MathF.Round(p.Y), MathF.Round(p.Z))));
        Assert.True(MaxCornerDistance(placed) < 0.1f);   // close to the cube corners
        Assert.True(MaxCornerDistance(natural) > 0.25f); // natural sand is rounded
    }

    [Fact]
    public void Stone_is_jagged_but_sand_is_not()
    {
        var size = 6;
        var solids = new List<(int, int, int)>();
        for (var z = -1; z <= size; z++)
        for (var x = -1; x <= size; x++)
        for (var y = -1; y <= 1; y++)
            solids.Add((x, y, z));
        var mesher = new SurfaceNetsMesher(Content);

        var sand = mesher.Mesh(SamplesOf(size, BaseBlocks.SandId, solids.ToArray()), size);
        var stone = mesher.Mesh(SamplesOf(size, BaseBlocks.StoneId, solids.ToArray()), size);
        Assert.All(sand.Positions, p => Assert.Equal(2f, p.Y, 3));
        Assert.Contains(stone.Positions, p => MathF.Abs(p.Y - 2f) > 0.05f);
    }

    [Fact]
    public void Higher_priority_materials_blend_onto_neighbor_faces()
    {
        // A flat floor at y = 0: sand for x < 2, dirt from x = 2, and a stone strip at z = 3.
        var size = 4;
        var n = size + 2;
        var samples = new ushort[n * n * n];
        ushort sand = Content.BlockId(BaseBlocks.SandId), dirt = Content.BlockId(BaseBlocks.DirtId), stone = Content.BlockId(BaseBlocks.StoneId);
        for (var z = -1; z <= size; z++)
        for (var x = -1; x <= size; x++)
            samples[(x + 1) + 1 * n + (z + 1) * n * n] = z == 3 ? stone : x < 2 ? sand : dirt;

        var mesh = new SurfaceNetsMesher(Content) { Shaping = 0 }.Mesh(samples, size);

        // Top faces (four vertices each, all at y = 1), keyed by the block under them.
        var tops = new Dictionary<(int, int), (Vector4 Face, Vector4 Corners)>();
        for (var i = 0; i < mesh.Positions.Length; i += 4)
        {
            if (mesh.Normals[i].Y < 0.9f)
                continue;
            var min = Enumerable.Range(i, 4).Select(k => mesh.Positions[k]).Aggregate(Vector3.Min);
            tops[((int)min.X, (int)min.Z)] = (mesh.Faces[i], mesh.Corners[i]);
        }

        var next = tops[(2, 1)]; // dirt right next to sand: sand creeps over its x = 2 edge
        Assert.Equal(dirt, (ushort)next.Face.X);
        Assert.Equal(sand, (ushort)next.Face.Y);
        Assert.Equal(2f, next.Corners.X + next.Corners.Y + next.Corners.Z + next.Corners.W);
        Assert.Equal(-1f, tops[(3, 1)].Face.Y); // one block further: untouched
        Assert.Equal(-1f, tops[(1, 1)].Face.Y); // sand is never covered by dirt
        Assert.Equal(-1f, tops[(2, 3)].Face.Y); // stone keeps hard edges
    }

    [Fact]
    public void Dug_faces_blend_but_placed_blocks_do_not()
    {
        // Sand at x < 2, dirt from x = 2, all at y = 0.
        var size = 4;
        var n = size + 2;
        var samples = new ushort[n * n * n];
        ushort sand = Content.BlockId(BaseBlocks.SandId), dirt = Content.BlockId(BaseBlocks.DirtId);
        for (var z = -1; z <= size; z++)
        for (var x = -1; x <= size; x++)
            samples[(x + 1) + 1 * n + (z + 1) * n * n] = x < 2 ? sand : dirt;
        static int Index(int x, int y, int z, int n) => (x + 1) + (y + 1) * n + (z + 1) * n * n;
        var mesher = new SurfaceNetsMesher(Content) { Shaping = 0 };

        Vector4 TopOf(MeshData mesh, int x, int z)
        {
            for (var i = 0; i < mesh.Positions.Length; i += 4)
            {
                var min = Enumerable.Range(i, 4).Select(k => mesh.Positions[k]).Aggregate(Vector3.Min);
                if (mesh.Normals[i].Y > 0.9f && (int)min.X == x && (int)min.Z == z)
                    return mesh.Faces[i];
            }
            throw new InvalidOperationException("no top face");
        }

        var dug = new bool[samples.Length];
        dug[Index(2, 1, 1, n)] = true; // the air above the dirt was dug out
        var dugFace = TopOf(mesher.Mesh(samples, size, default, dug), 2, 1);
        Assert.Equal(sand, (ushort)dugFace.Y);
        Assert.Equal(0, (int)dugFace.W & 1);

        var placed = new bool[samples.Length];
        placed[Index(2, 0, 1, n)] = true; // the dirt block itself was placed
        var placedFace = TopOf(mesher.Mesh(samples, size, default, placed), 2, 1);
        Assert.Equal(-1f, placedFace.Y);  // no global blending on placed blocks
        Assert.Equal(0, (int)placedFace.W & 1);   // but placed dirt still self-blends
        Assert.Equal(2, (int)placedFace.W / 2);   // and its top projects from above

        ushort stone = Content.BlockId(BaseBlocks.StoneId);
        samples[Index(2, 0, 1, n)] = stone;
        Assert.Equal(1, (int)TopOf(mesher.Mesh(samples, size, default, placed), 2, 1).W & 1); // placed stone keeps its seams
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
        var mesher = new SurfaceNetsMesher(Content) { Shaping = 0 };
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
        var mesh = new SurfaceNetsMesher(Content) { Shaping = 0 }.Mesh(SamplesWith(size, solids.ToArray()), size);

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

        var mesh = new SurfaceNetsMesher(Content).Mesh(SamplesOf(size, BaseBlocks.GrassId, solids.ToArray()), size);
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
