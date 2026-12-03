using System.Numerics;
using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Meshing;

/// <summary>Triangle mesh data for one chunk, in chunk-local meters. Engine-independent.</summary>
public sealed class MeshData
{
    public static readonly MeshData Empty = new([], [], [], []);

    public MeshData(Vector3[] positions, Vector3[] normals, Vector3[] colors, int[] indices)
    {
        Positions = positions;
        Normals = normals;
        Colors = colors;
        Indices = indices;
    }

    public Vector3[] Positions { get; }
    public Vector3[] Normals { get; }
    public Vector3[] Colors { get; }

    /// <summary>Triangles, three indices each, clockwise when seen from outside (Godot's front-face order).</summary>
    public int[] Indices { get; }

    public bool IsEmpty => Indices.Length == 0;
}

/// <summary>
/// Builds terrain meshes from the block grid using surface nets. Each block is a sample at its
/// cell center; one vertex sits at every block corner where solid meets air, and a quad is
/// drawn for every block face between solid and air.
/// </summary>
/// <remarks>
/// <see cref="Smoothness"/> sets how far each corner vertex is pulled toward the smooth
/// surface: 0 gives exact cubes (Minecraft), 1 gives fully rounded terrain, values between
/// give cubes with softened edges. Faces are shaded flat so individual blocks stay readable.
/// </remarks>
public sealed class SurfaceNetsMesher
{
    private readonly GameContent _content;
    private float _smoothness = 0.3f;

    public SurfaceNetsMesher(GameContent content) => _content = content;

    /// <summary>0 = exact cubes, 1 = fully smooth. Safe to change while meshing runs on other threads.</summary>
    public float Smoothness
    {
        get => Volatile.Read(ref _smoothness);
        set => Volatile.Write(ref _smoothness, Math.Clamp(value, 0f, 1f));
    }

    /// <summary>Meshes one chunk, reading a one-block border from its neighbors.</summary>
    public MeshData Mesh(VoxelWorld world, ChunkPos pos)
    {
        var size = world.ChunkSize;
        var n = size + 2;
        var samples = new ushort[n * n * n];
        Gather(world, pos, samples);
        return Mesh(samples, size, new BlockPos(pos.X * size, pos.Y * size, pos.Z * size));
    }

    /// <summary>
    /// Meshes a sample block of (size + 2)³ IDs covering chunk-local coordinates −1 to size,
    /// indexed <c>(x + 1) + (y + 1)·n + (z + 1)·n²</c> with n = size + 2.
    /// </summary>
    /// <param name="origin">World position of the chunk's first block, used to vary block shading consistently.</param>
    public MeshData Mesh(ushort[] samples, int size, BlockPos origin = default)
    {
        var solid = _content.SolidTable;
        var n = size + 2;
        var smoothness = Smoothness;

        // Quick exit: a chunk that is uniformly solid or uniformly empty has no surface.
        var first = solid[samples[0]];
        var uniform = true;
        foreach (var id in samples)
        {
            if (solid[id] != first)
            {
                uniform = false;
                break;
            }
        }
        if (uniform)
            return MeshData.Empty;

        // Cells sit between samples: cell c spans samples c..c+1 on each axis (c in −1..size−1),
        // and its center c + 1 is a block corner.
        var cellsPerAxis = size + 1;
        var cellVertex = new Vector3[cellsPerAxis * cellsPerAxis * cellsPerAxis];
        Span<bool> corner = stackalloc bool[8];

        for (var cz = -1; cz < size; cz++)
        for (var cy = -1; cy < size; cy++)
        for (var cx = -1; cx < size; cx++)
        {
            var mask = 0;
            for (var i = 0; i < 8; i++)
            {
                corner[i] = solid[samples[SampleIndex(cx + (i & 1), cy + ((i >> 1) & 1), cz + ((i >> 2) & 1), n)]];
                if (corner[i])
                    mask |= 1 << i;
            }
            if (mask is 0 or 255)
                continue;

            // Smooth position: average of the midpoints of edges that cross the surface.
            var sum = Vector3.Zero;
            var crossings = 0;
            for (var axis = 0; axis < 3; axis++)
            {
                var bit = 1 << axis;
                for (var i = 0; i < 8; i++)
                {
                    if ((i & bit) != 0 || corner[i] == corner[i | bit])
                        continue;
                    sum += CornerOffset(i) + Axis(axis) * 0.5f;
                    crossings++;
                }
            }

            // Sample i sits at i + 0.5, so cell c starts at c + 0.5; its block corner is at offset 0.5.
            var cubeCorner = new Vector3(0.5f);
            var smooth = sum / crossings;
            vertexOf(cx, cy, cz) = new Vector3(cx + 0.5f, cy + 0.5f, cz + 0.5f) + Vector3.Lerp(cubeCorner, smooth, smoothness);
        }

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var colors = new List<Vector3>();
        var indices = new List<int>();

        // Quads: one per block face between solid and air. This chunk owns faces whose lower
        // sample is inside it (0..size−1), so neighbors never duplicate faces.
        for (var z = 0; z < size; z++)
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var hereId = samples[SampleIndex(x, y, z, n)];
            var here = solid[hereId];
            for (var axis = 0; axis < 3; axis++)
            {
                var (dx, dy, dz) = axis switch { 0 => (1, 0, 0), 1 => (0, 1, 0), _ => (0, 0, 1) };
                var thereId = samples[SampleIndex(x + dx, y + dy, z + dz, n)];
                if (here == solid[thereId])
                    continue;

                // The four cells around this face, at offsets (du, dv) ∈ {−1, 0} on the other two axes.
                int u = (axis + 1) % 3, v = (axis + 2) % 3;
                var a = At(CellAround(x, y, z, u, v, -1, -1));
                var b = At(CellAround(x, y, z, u, v, 0, -1));
                var c = At(CellAround(x, y, z, u, v, 0, 0));
                var d = At(CellAround(x, y, z, u, v, -1, 0));

                // a→b→c→d runs counter-clockwise seen from +axis. Godot draws clockwise faces,
                // so a face pointing +axis (solid below, air above) uses a→d→c→b.
                var facing = Axis(axis) * (here ? 1f : -1f);
                var normal = Vector3.Cross(c - a, d - b);
                normal = normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : facing;
                if (Vector3.Dot(normal, facing) < 0)
                    normal = -normal;

                var (r, g, bl) = _content.Block(here ? hereId : thereId).Color;
                // Slight per-block brightness variation so individual blocks read even before textures exist.
                var (bx, by, bz) = here ? (x, y, z) : (x + dx, y + dy, z + dz);
                var shade = 0.94f + 0.12f * (float)Hashing.Random01(0, origin.X + bx, origin.Y + by, origin.Z + bz, 0x5AADE);
                var color = new Vector3(r, g, bl) * shade;
                var start = positions.Count;
                if (here)
                {
                    positions.Add(a); positions.Add(d); positions.Add(c); positions.Add(b);
                }
                else
                {
                    positions.Add(a); positions.Add(b); positions.Add(c); positions.Add(d);
                }
                for (var k = 0; k < 4; k++)
                {
                    normals.Add(normal);
                    colors.Add(color);
                }
                indices.Add(start); indices.Add(start + 1); indices.Add(start + 2);
                indices.Add(start); indices.Add(start + 2); indices.Add(start + 3);
            }
        }

        return new MeshData(positions.ToArray(), normals.ToArray(), colors.ToArray(), indices.ToArray());

        ref Vector3 vertexOf(int cx, int cy, int cz) => ref cellVertex[CellIndex(cx, cy, cz, cellsPerAxis)];
        Vector3 At((int X, int Y, int Z) cell) => cellVertex[CellIndex(cell.X, cell.Y, cell.Z, cellsPerAxis)];
    }

    /// <summary>Copies the chunk and a one-block border from its 26 neighbors into a sample array.</summary>
    public static void Gather(VoxelWorld world, ChunkPos pos, ushort[] samples)
    {
        var size = world.ChunkSize;
        var n = size + 2;
        var chunks = new Chunk?[27];
        var bedrock = world.GetBlock(new BlockPos(0, world.Topology.Settings.MinY - 1, 0));

        for (var dz = -1; dz <= 1; dz++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
        {
            var neighbor = new ChunkPos(pos.X + dx, pos.Y + dy, pos.Z + dz);
            chunks[(dx + 1) + (dy + 1) * 3 + (dz + 1) * 9] =
                world.ChunkExists(neighbor) ? world.GetOrGenerate(neighbor) : null;
        }

        var belowWorld = world.Topology.Settings.MinY;
        for (var z = -1; z <= size; z++)
        for (var y = -1; y <= size; y++)
        for (var x = -1; x <= size; x++)
        {
            int cx = x < 0 ? -1 : x >= size ? 1 : 0;
            int cy = y < 0 ? -1 : y >= size ? 1 : 0;
            int cz = z < 0 ? -1 : z >= size ? 1 : 0;
            var chunk = chunks[(cx + 1) + (cy + 1) * 3 + (cz + 1) * 9];
            ushort id;
            if (chunk is not null)
                id = chunk.Get(x - cx * size, y - cy * size, z - cz * size);
            else
                id = (pos.Y + cy) * size < belowWorld ? bedrock : GameContent.Air;
            samples[SampleIndex(x, y, z, n)] = id;
        }
    }

    private static int SampleIndex(int x, int y, int z, int n) => (x + 1) + (y + 1) * n + (z + 1) * n * n;

    private static int CellIndex(int cx, int cy, int cz, int perAxis) =>
        (cx + 1) + (cy + 1) * perAxis + (cz + 1) * perAxis * perAxis;

    private static (int X, int Y, int Z) CellAround(int x, int y, int z, int u, int v, int du, int dv)
    {
        Span<int> p = [x, y, z];
        p[u] += du;
        p[v] += dv;
        return (p[0], p[1], p[2]);
    }

    private static Vector3 CornerOffset(int i) => new(i & 1, (i >> 1) & 1, (i >> 2) & 1);

    private static Vector3 Axis(int axis) => axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
}
