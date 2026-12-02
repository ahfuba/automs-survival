using System.Numerics;
using Automs.Core.Content;
using Automs.Core.World;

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
/// Builds smooth terrain from the block grid using surface nets. Each block is a sample at
/// its cell center; one vertex sits in every gap between 8 samples where solid meets air,
/// and quads join those vertices across each solid/air boundary. The result follows the
/// blocks exactly (mining one block removes exactly one block) but has no cube edges.
/// </summary>
public sealed class SurfaceNetsMesher
{
    private readonly GameContent _content;

    public SurfaceNetsMesher(GameContent content) => _content = content;

    /// <summary>Meshes one chunk, reading a one-block border from its neighbors.</summary>
    public MeshData Mesh(VoxelWorld world, ChunkPos pos)
    {
        var size = world.ChunkSize;
        var n = size + 2;
        var samples = new ushort[n * n * n];
        Gather(world, pos, samples);
        return Mesh(samples, size);
    }

    /// <summary>
    /// Meshes a sample block of (size + 2)³ IDs covering chunk-local coordinates −1 to size,
    /// indexed <c>(x + 1) + (y + 1)·n + (z + 1)·n²</c> with n = size + 2.
    /// </summary>
    public MeshData Mesh(ushort[] samples, int size)
    {
        var solid = _content.SolidTable;
        var n = size + 2;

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

        // Cells sit between samples. Cell c spans samples c..c+1 on each axis, for c in −1..size−1.
        var cellsPerAxis = size + 1;
        var vertexOfCell = new int[cellsPerAxis * cellsPerAxis * cellsPerAxis];
        Array.Fill(vertexOfCell, -1);

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var colors = new List<Vector3>();
        var indices = new List<int>();

        Span<bool> corner = stackalloc bool[8];
        Span<ushort> cornerId = stackalloc ushort[8];

        for (var cz = -1; cz < size; cz++)
        for (var cy = -1; cy < size; cy++)
        for (var cx = -1; cx < size; cx++)
        {
            var mask = 0;
            for (var i = 0; i < 8; i++)
            {
                var id = samples[SampleIndex(cx + (i & 1), cy + ((i >> 1) & 1), cz + ((i >> 2) & 1), n)];
                cornerId[i] = id;
                corner[i] = solid[id];
                if (corner[i])
                    mask |= 1 << i;
            }
            if (mask is 0 or 255)
                continue;

            // Vertex: average of the midpoints of edges that cross the surface.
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

            // Normal: points from solid corners toward empty ones.
            var normal = Vector3.Zero;
            for (var i = 0; i < 8; i++)
                normal += (CornerOffset(i) - new Vector3(0.5f)) * (corner[i] ? -1f : 1f);
            normal = normal.LengthSquared() > 1e-6f ? Vector3.Normalize(normal) : Vector3.UnitY;

            // Color: the highest solid corner, so grass shows on top and dirt on the sides below it.
            var colorId = (ushort)0;
            for (var i = 7; i >= 0; i--)
            {
                if (!corner[i])
                    continue;
                if (colorId == 0 || ((i >> 1) & 1) == 1)
                {
                    colorId = cornerId[i];
                    if (((i >> 1) & 1) == 1)
                        break;
                }
            }
            var (r, g, b) = _content.Block(colorId).Color;

            // Sample i sits at the cell center i + 0.5, so cell c starts at c + 0.5.
            vertexOfCell[CellIndex(cx, cy, cz, cellsPerAxis)] = positions.Count;
            positions.Add(new Vector3(cx + 0.5f, cy + 0.5f, cz + 0.5f) + sum / crossings);
            normals.Add(normal);
            colors.Add(new Vector3(r, g, b));
        }

        // Quads: one per sample edge that crosses the surface. This chunk owns edges whose
        // lower sample is inside it (0..size−1), so neighbors never duplicate faces.
        for (var z = 0; z < size; z++)
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var here = solid[samples[SampleIndex(x, y, z, n)]];
            for (var axis = 0; axis < 3; axis++)
            {
                var (dx, dy, dz) = axis switch { 0 => (1, 0, 0), 1 => (0, 1, 0), _ => (0, 0, 1) };
                var there = solid[samples[SampleIndex(x + dx, y + dy, z + dz, n)]];
                if (here == there)
                    continue;

                // The four cells around this edge, at offsets (du, dv) ∈ {−1, 0} on the other two axes.
                int u = (axis + 1) % 3, v = (axis + 2) % 3;
                var a = CellAround(x, y, z, u, v, -1, -1, cellsPerAxis, vertexOfCell);
                var b = CellAround(x, y, z, u, v, 0, -1, cellsPerAxis, vertexOfCell);
                var c = CellAround(x, y, z, u, v, 0, 0, cellsPerAxis, vertexOfCell);
                var d = CellAround(x, y, z, u, v, -1, 0, cellsPerAxis, vertexOfCell);

                // a→b→c→d runs counter-clockwise seen from +axis. Godot draws clockwise faces,
                // so a face pointing +axis (solid below, air above) uses a→d→c→b.
                if (here)
                    AddQuad(indices, a, d, c, b);
                else
                    AddQuad(indices, a, b, c, d);
            }
        }

        return new MeshData(positions.ToArray(), normals.ToArray(), colors.ToArray(), indices.ToArray());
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

    private static int CellAround(int x, int y, int z, int u, int v, int du, int dv, int perAxis, int[] vertexOfCell)
    {
        Span<int> p = [x, y, z];
        p[u] += du;
        p[v] += dv;
        return vertexOfCell[CellIndex(p[0], p[1], p[2], perAxis)];
    }

    private static void AddQuad(List<int> indices, int a, int b, int c, int d)
    {
        indices.Add(a); indices.Add(b); indices.Add(c);
        indices.Add(a); indices.Add(c); indices.Add(d);
    }

    private static Vector3 CornerOffset(int i) => new(i & 1, (i >> 1) & 1, (i >> 2) & 1);

    private static Vector3 Axis(int axis) => axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
}
