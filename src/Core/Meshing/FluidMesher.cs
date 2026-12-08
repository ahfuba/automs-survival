using System.Numerics;
using Automs.Core.Content;
using Automs.Core.Fluids;
using Automs.Core.World;

namespace Automs.Core.Meshing;

/// <summary>
/// The surfaces of the liquids in one chunk, apart from the terrain: see-through ones (water)
/// and opaque ones (lava) are kept apart, as they're drawn differently.
/// </summary>
/// <remarks>
/// <para>A cell's top sits at the height of its fill, with each corner the average of the cells
/// sharing it, so a stream slopes smoothly down instead of in steps; a cell with the same fluid
/// above is full to the top. Faces against solid blocks or against the same fluid are left out,
/// except the part of a side that stands above a lower neighbour.</para>
/// <para>Per vertex: <see cref="FluidMeshData.Colors"/> carries the fluid's colour and opacity,
/// <see cref="FluidMeshData.Glow"/> whether it glows, and how fast it flows (for the shader to
/// move ripples along).</para>
/// </remarks>
public static class FluidMesher
{
    /// <summary>How low the thinnest film is drawn (fraction of a cell), so a puddle still shows.</summary>
    private const float MinHeight = 0.08f;

    /// <summary>A fluid's top, a hair under the cell's top, so a full cell doesn't fight with the block above.</summary>
    private const float FullHeight = 0.999f;

    public static (FluidMeshData Clear, FluidMeshData Opaque) Mesh(VoxelWorld world, ChunkPos pos)
    {
        var clear = new FluidMeshData();
        var opaque = new FluidMeshData();
        if (!world.TryGetChunk(pos, out var chunk) || chunk.Fluids is null)
            return (clear, opaque);
        var size = chunk.Size;
        var reader = new Reader(world, pos, size);
        var content = world.Content;
        var fluids = chunk.Fluids;
        Span<float> corners = stackalloc float[4];
        for (var z = 0; z < size; z++)
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var fluid = new Fluid(fluids[chunk.Index(x, y, z)]);
            if (fluid.IsEmpty)
                continue;
            var type = content.FluidType(fluid.Type);
            var into = type.Opacity >= 1 ? opaque : clear;
            var color = new Vector4(type.Color.R, type.Color.G, type.Color.B, type.Opacity);
            var glow = type.Glows ? 1f : 0f;
            var origin = new Vector3(x, y, z);
            var covered = reader.Fluid(x, y + 1, z).Type == fluid.Type;

            // Corner heights: (−x −z), (+x −z), (+x +z), (−x +z).
            if (covered)
                corners.Fill(1f);
            else
            {
                corners[0] = Corner(reader, x, y, z, -1, -1, fluid.Type);
                corners[1] = Corner(reader, x, y, z, 1, -1, fluid.Type);
                corners[2] = Corner(reader, x, y, z, 1, 1, fluid.Type);
                corners[3] = Corner(reader, x, y, z, -1, 1, fluid.Type);
            }

            // Which way it runs (for ripples): downhill across the top.
            var flow = new Vector2(corners[0] + corners[3] - corners[1] - corners[2], corners[0] + corners[1] - corners[2] - corners[3]);

            if (!covered && !reader.Solid(x, y + 1, z))
                into.Quad(origin, [new(0, corners[0], 0), new(0, corners[3], 1), new(1, corners[2], 1), new(1, corners[1], 0)],
                    Vector3.UnitY, color, glow, flow);
            if (!reader.Solid(x, y - 1, z) && reader.Fluid(x, y - 1, z).Type != fluid.Type)
                into.Quad(origin, [new(0, 0, 0), new(1, 0, 0), new(1, 0, 1), new(0, 0, 1)], -Vector3.UnitY, color, glow, flow);

            Side(into, reader, origin, x, y, z, 1, 0, corners[1], corners[2], fluid, color, glow, flow);
            Side(into, reader, origin, x, y, z, -1, 0, corners[3], corners[0], fluid, color, glow, flow);
            Side(into, reader, origin, x, y, z, 0, 1, corners[2], corners[3], fluid, color, glow, flow);
            Side(into, reader, origin, x, y, z, 0, -1, corners[0], corners[1], fluid, color, glow, flow);
        }
        return (clear, opaque);
    }

    /// <summary>How high a fluid's top is drawn in a cell (fraction of the cell).</summary>
    public static float Height(Fluid fluid) =>
        fluid.IsEmpty ? 0 : Math.Clamp((float)fluid.Amount / Fluid.Full, MinHeight, FullHeight);

    /// <summary>The height of a top corner: the average over the cells around it that hold the fluid or are open.</summary>
    private static float Corner(Reader reader, int x, int y, int z, int dx, int dz, byte type)
    {
        float sum = 0;
        var count = 0;
        for (var k = 0; k < 4; k++)
        {
            var cx = x + (k & 1) * dx;
            var cz = z + (k >> 1) * dz;
            var there = reader.Fluid(cx, y, cz);
            if (there.Type == type)
            {
                if (reader.Fluid(cx, y + 1, cz).Type == type)
                    return 1f; // the fluid goes on up there: the corner is at the top
                sum += Height(there);
                count++;
            }
            else if (!reader.Solid(cx, y, cz) && there.IsEmpty)
            {
                sum += 0;
                count++;
            }
        }
        return count == 0 ? FullHeight : Math.Clamp(sum / count, MinHeight, FullHeight);
    }

    /// <summary>
    /// A side: from the bottom (or the neighbour's own top, if it holds the same fluid) up to the
    /// two top corners on that side; nothing against a solid block or a neighbour as high.
    /// </summary>
    private static void Side(FluidMeshData into, Reader reader, Vector3 origin, int x, int y, int z, int dx, int dz,
        float a, float b, Fluid fluid, Vector4 color, float glow, Vector2 flow)
    {
        if (reader.Solid(x + dx, y, z + dz))
            return;
        var there = reader.Fluid(x + dx, y, z + dz);
        var floor = 0f;
        if (there.Type == fluid.Type)
        {
            if (reader.Fluid(x + dx, y + 1, z + dz).Type == fluid.Type)
                return;
            floor = Height(there);
            if (floor >= Math.Max(a, b) - 0.01f)
                return;
        }

        // Corners of the face, looking at it from outside: bottom-left, bottom-right, top-right, top-left.
        Vector3 p0, p1;
        if (dx == 1) { p0 = new(1, 0, 0); p1 = new(1, 0, 1); }       // a: z=0, b: z=1
        else if (dx == -1) { p0 = new(0, 0, 1); p1 = new(0, 0, 0); } // a: z=1, b: z=0
        else if (dz == 1) { p0 = new(1, 0, 1); p1 = new(0, 0, 1); }  // a: x=1, b: x=0
        else { p0 = new(0, 0, 0); p1 = new(1, 0, 0); }               // a: x=0, b: x=1
        var fa = Math.Min(floor, a);
        var fb = Math.Min(floor, b);
        into.Quad(origin, [p0 with { Y = fa }, p0 with { Y = a }, p1 with { Y = b }, p1 with { Y = fb }],
            new Vector3(dx, 0, dz), color, glow, flow);
    }

    /// <summary>Cells around a chunk, read without generating anything (unloaded counts as solid).</summary>
    private readonly struct Reader(VoxelWorld world, ChunkPos pos, int size)
    {
        private readonly int _baseX = pos.X * size, _baseY = pos.Y * size, _baseZ = pos.Z * size;

        public Fluid Fluid(int x, int y, int z) => world.PeekFluid(new BlockPos(_baseX + x, _baseY + y, _baseZ + z));

        public bool Solid(int x, int y, int z)
        {
            var at = new BlockPos(_baseX + x, _baseY + y, _baseZ + z);
            if (!world.Topology.Contains(at))
                return true;
            at = world.Topology.Canonicalize(at);
            if (!world.TryGetChunk(world.Topology.ChunkOf(at), out var chunk))
                return true; // not loaded: no face there (redrawn once it is)
            var (lx, ly, lz) = world.Topology.LocalInChunk(at);
            return world.Content.IsSolid(chunk.Get(lx, ly, lz));
        }
    }
}

/// <summary>Triangles of fluid surfaces, in chunk-local metres.</summary>
public sealed class FluidMeshData
{
    public List<Vector3> Positions { get; } = [];
    public List<Vector3> Normals { get; } = [];
    public List<Vector4> Colors { get; } = [];

    /// <summary>Per vertex: X glow (0 or 1), Y and Z which way the surface runs (for moving ripples).</summary>
    public List<Vector3> Glow { get; } = [];

    public List<int> Indices { get; } = [];

    public bool IsEmpty => Indices.Count == 0;

    /// <summary>A quad from four corners in order around it (relative to <paramref name="origin"/>).</summary>
    public void Quad(Vector3 origin, ReadOnlySpan<Vector3> corners, Vector3 normal, Vector4 color, float glow, Vector2 flow)
    {
        var start = Positions.Count;
        foreach (var c in corners)
        {
            Positions.Add(origin + c);
            Normals.Add(normal);
            Colors.Add(color);
            Glow.Add(new Vector3(glow, flow.X, flow.Y));
        }
        Indices.Add(start);
        Indices.Add(start + 1);
        Indices.Add(start + 2);
        Indices.Add(start);
        Indices.Add(start + 2);
        Indices.Add(start + 3);
    }
}
