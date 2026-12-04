using System.Numerics;
using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Meshing;

/// <summary>Triangle mesh data for one chunk, in chunk-local meters. Engine-independent.</summary>
public sealed class MeshData
{
    public static readonly MeshData Empty = new([], [], [], [], [], [], [], []);

    /// <summary>Several meshes as one.</summary>
    public static MeshData Concat(IReadOnlyList<MeshData> parts)
    {
        if (parts.Count == 0)
            return Empty;
        parts = parts.Where(p => !p.IsEmpty).ToList();
        if (parts.Count == 0)
            return Empty;
        if (parts.Count == 1)
            return parts[0];
        var indices = new List<int>();
        var offset = 0;
        foreach (var p in parts)
        {
            indices.AddRange(p.Indices.Select(i => i + offset));
            offset += p.Positions.Length;
        }
        return new MeshData(
            parts.SelectMany(p => p.Positions).ToArray(), parts.SelectMany(p => p.Normals).ToArray(),
            parts.SelectMany(p => p.Colors).ToArray(), parts.SelectMany(p => p.FaceUvs).ToArray(),
            parts.SelectMany(p => p.Faces).ToArray(), parts.SelectMany(p => p.Corners).ToArray(),
            parts.SelectMany(p => p.Textures).ToArray(), indices.ToArray());
    }

    public MeshData(Vector3[] positions, Vector3[] normals, Vector3[] colors, Vector2[] faceUvs,
        Vector4[] faces, Vector4[] corners, Vector2[] textures, int[] indices)
    {
        Textures = textures;
        Positions = positions;
        Normals = normals;
        Colors = colors;
        FaceUvs = faceUvs;
        Faces = faces;
        Corners = corners;
        Indices = indices;
    }

    public Vector3[] Positions { get; }
    public Vector3[] Normals { get; }

    /// <summary>The block's fallback color (sRGB) times its shade, for faces without a texture.</summary>
    public Vector3[] Colors { get; }

    /// <summary>Where the vertex sits on its block face: (0, 0) to (1, 1). Used to place blend edges.</summary>
    public Vector2[] FaceUvs { get; }

    /// <summary>
    /// Per face (same on its four vertices): X = block ID, Y = blend overlay block ID or −1,
    /// Z = shade multiplier, W = the face's facing (see <see cref="SurfaceNetsMesher.FacingCode"/>),
    /// which picks the texture projection for the whole face.
    /// </summary>
    public Vector4[] Faces { get; }

    /// <summary>
    /// Per face: how much the overlay reaches each corner (1 = touches the overlay material),
    /// for face UVs (0, 0), (1, 0), (1, 1), (0, 1) in X, Y, Z, W.
    /// </summary>
    public Vector4[] Corners { get; }

    /// <summary>
    /// Per face: X = which of the block's textures it shows (<see cref="BlockRotations.Top"/>,
    /// Side, Bottom or Front), Y = quarter turns of that texture. Turned blocks (a lying log) need both.
    /// </summary>
    public Vector2[] Textures { get; }

    /// <summary>Triangles, three indices each, clockwise when seen from outside (Godot's front-face order).</summary>
    public int[] Indices { get; }

    public bool IsEmpty => Indices.Length == 0;
}

/// <summary>
/// Builds terrain meshes from the block grid using surface nets. Each block is a sample at its
/// cell center; one vertex sits near every block corner where solid meets air, and a quad is
/// drawn for every block face between solid and air. Mining one block always removes exactly
/// one block, whatever the surface looks like.
/// </summary>
/// <remarks>
/// <para>Each vertex is shaped by the materials that meet there:</para>
/// <list type="bullet">
/// <item>Smoothness pulls it from the exact cube corner toward the smooth surface (sand: fully
/// smooth, stone: mostly blocky).</item>
/// <item>Jaggedness adds a fixed random offset so rock looks rough and broken.</item>
/// <item>Cells a player has dug or placed override both: they are drawn as crisp blocks, so
/// player work stands out from natural terrain.</item>
/// </list>
/// Offsets are hashed from world positions, so neighboring chunks agree on shared vertices.
/// </remarks>
public sealed class SurfaceNetsMesher
{
    /// <summary>
    /// Smoothness for corners touching player-worked cells: exact cubes, so placed blocks fill
    /// their cell and the targeting outline fits them (a bevel made thin pillars look narrower).
    /// </summary>
    public const float WorkedSmoothness = 0f;

    private const float MaxJagOffset = 0.3f;
    private const float ShadeVariation = 0.12f;

    private readonly GameContent _content;
    private readonly CutoutMesher _cutouts;
    private float _shaping = 1f;

    public SurfaceNetsMesher(GameContent content)
    {
        _content = content;
        _cutouts = new CutoutMesher(content);
    }

    /// <summary>
    /// Global multiplier on material shaping: 1 = as each material defines, 0 = everything exact cubes.
    /// For testing and tuning. Safe to change while meshing runs on other threads.
    /// </summary>
    public float Shaping
    {
        get => Volatile.Read(ref _shaping);
        set => Volatile.Write(ref _shaping, Math.Clamp(value, 0f, 1f));
    }

    /// <summary>Meshes one chunk, reading a one-block border from its neighbors.</summary>
    /// <param name="collision">
    /// For collision rather than drawing: see-through blocks (leaves) are meshed with the rest of
    /// their group instead of as separate cubes, so collision gets one closed surface.
    /// </param>
    public MeshData Mesh(VoxelWorld world, ChunkPos pos, bool collision = false)
    {
        var size = world.ChunkSize;
        var n = size + 2;
        var samples = new ushort[n * n * n];
        var worked = Gather(world, pos, samples, out var rotations);
        return Mesh(samples, size, new BlockPos(pos.X * size, pos.Y * size, pos.Z * size), worked, collision, rotations);
    }

    /// <summary>
    /// Meshes a sample block of (size + 2)³ IDs covering chunk-local coordinates −1 to size,
    /// indexed <c>(x + 1) + (y + 1)·n + (z + 1)·n²</c> with n = size + 2.
    /// </summary>
    /// <param name="origin">World position of the chunk's first block, for position-based randomness.</param>
    /// <param name="worked">Same layout as <paramref name="samples"/>: true where a player dug or placed. Null if none.</param>
    /// <param name="collision">See <see cref="Mesh(VoxelWorld, ChunkPos, bool)"/>.</param>
    /// <remarks>
    /// Each mesh group (<see cref="BlockType.MeshGroup"/>) is meshed on its own, with the other
    /// groups' blocks counted as air, so trees keep their own shape where they meet the ground.
    /// See-through blocks (<see cref="BlockType.Cutout"/>) are drawn by <see cref="CutoutMesher"/>
    /// instead, marked for their own material.
    /// </remarks>
    /// <param name="rotations">Same layout as <paramref name="samples"/>: how each block is turned. Null if none is.</param>
    public MeshData Mesh(ushort[] samples, int size, BlockPos origin = default, bool[]? worked = null, bool collision = false, byte[]? rotations = null)
    {
        var cutoutTable = _content.CutoutTable;
        var anyCutout = false;
        if (!collision)
            foreach (var id in samples)
                if (cutoutTable[id])
                {
                    anyCutout = true;
                    break;
                }
        if (anyCutout)
        {
            var cubes = _cutouts.Mesh(samples, size, origin, rotations);
            var rest = new ushort[samples.Length];
            for (var i = 0; i < samples.Length; i++)
                rest[i] = cutoutTable[samples[i]] ? GameContent.Air : samples[i];
            return MeshData.Concat([MeshGroups(rest, size, origin, worked, rotations), cubes]);
        }
        return MeshGroups(samples, size, origin, worked, rotations);
    }

    private MeshData MeshGroups(ushort[] samples, int size, BlockPos origin, bool[]? worked, byte[]? rotations)
    {
        var groupTable = _content.MeshGroupTable;
        var solidTable = _content.SolidTable;
        var groups = 0UL; // bit per group present (groups above 63 share the last bit; there are two today)
        foreach (var id in samples)
            if (solidTable[id])
                groups |= 1UL << Math.Min((int)groupTable[id], 63);
        if ((groups & (groups - 1)) == 0)
            return MeshGroup(samples, size, origin, worked, rotations);

        var parts = new List<MeshData>();
        var only = new ushort[samples.Length];
        for (var g = 0; g < 64; g++)
        {
            if ((groups & (1UL << g)) == 0)
                continue;
            for (var i = 0; i < samples.Length; i++)
                only[i] = solidTable[samples[i]] && Math.Min((int)groupTable[samples[i]], 63) == g ? samples[i] : GameContent.Air;
            var part = MeshGroup(only, size, origin, worked, rotations);
            if (!part.IsEmpty)
                parts.Add(part);
        }
        return MeshData.Concat(parts);
    }

    private MeshData MeshGroup(ushort[] samples, int size, BlockPos origin, bool[]? worked, byte[]? rotations)
    {
        var solid = _content.SolidTable;
        var smoothTable = _content.SmoothnessTable;
        var jagTable = _content.JaggednessTable;
        var priority = _content.BlendPriorityTable;
        var n = size + 2;
        var shaping = Shaping;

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
        var cellCount = cellsPerAxis * cellsPerAxis * cellsPerAxis;
        var cellVertex = new Vector3[cellCount];
        var cellNormal = new Vector3[cellCount];
        var cellSmooth = new float[cellCount];
        Span<bool> corner = stackalloc bool[8];

        for (var cz = -1; cz < size; cz++)
        for (var cy = -1; cy < size; cy++)
        for (var cx = -1; cx < size; cx++)
        {
            var mask = 0;
            var anyWorked = false;
            float smoothSum = 0, jagSum = 0;
            var solidCount = 0;
            for (var i = 0; i < 8; i++)
            {
                var index = SampleIndex(cx + (i & 1), cy + ((i >> 1) & 1), cz + ((i >> 2) & 1), n);
                var id = samples[index];
                corner[i] = solid[id];
                anyWorked |= worked is not null && worked[index];
                if (!corner[i])
                    continue;
                mask |= 1 << i;
                smoothSum += smoothTable[id];
                jagSum += jagTable[id];
                solidCount++;
            }
            if (mask is 0 or 255)
                continue;

            var smoothness = (anyWorked ? WorkedSmoothness : smoothSum / solidCount) * shaping;
            var jaggedness = (anyWorked ? 0f : jagSum / solidCount) * shaping;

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
            var local = Vector3.Lerp(new Vector3(0.5f), sum / crossings, smoothness);
            if (jaggedness > 0)
            {
                int wx = origin.X + cx, wy = origin.Y + cy, wz = origin.Z + cz;
                local += new Vector3(
                    (float)Hashing.Random01(0, wx, wy, wz, 0x1A6) * 2 - 1,
                    (float)Hashing.Random01(0, wx, wy, wz, 0x2A6) * 2 - 1,
                    (float)Hashing.Random01(0, wx, wy, wz, 0x3A6) * 2 - 1) * (jaggedness * MaxJagOffset);
            }

            // Smooth normal: points from solid corners toward empty ones.
            var normal = Vector3.Zero;
            for (var i = 0; i < 8; i++)
                normal += (CornerOffset(i) - new Vector3(0.5f)) * (corner[i] ? -1f : 1f);

            var cell = CellIndex(cx, cy, cz, cellsPerAxis);
            cellVertex[cell] = new Vector3(cx + 0.5f, cy + 0.5f, cz + 0.5f) + local;
            cellNormal[cell] = normal.LengthSquared() > 1e-6f ? Vector3.Normalize(normal) : Vector3.UnitY;
            cellSmooth[cell] = smoothness;
        }

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var colors = new List<Vector3>();
        var faceUvs = new List<Vector2>();
        var faces = new List<Vector4>();
        var corners = new List<Vector4>();
        var textures = new List<Vector2>();
        var indices = new List<int>();
        var rotationTable = _content.RotationTable;
        Span<int> quad = stackalloc int[4];
        Span<ushort> sources = stackalloc ushort[32];
        Span<int> sourceCount = stackalloc int[4];
        Span<int> blockPos = stackalloc int[3];
        Span<Vector2> quadUv = stackalloc Vector2[4];
        ReadOnlySpan<Vector2> uvOf = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];

        // Quads: one per block face between solid and air. This chunk owns faces whose lower
        // sample is inside it (0..size−1), so neighbors never duplicate faces.
        for (var z = 0; z < size; z++)
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var hereIndex = SampleIndex(x, y, z, n);
            var here = solid[samples[hereIndex]];
            for (var axis = 0; axis < 3; axis++)
            {
                var (dx, dy, dz) = axis switch { 0 => (1, 0, 0), 1 => (0, 1, 0), _ => (0, 0, 1) };
                var thereIndex = SampleIndex(x + dx, y + dy, z + dz, n);
                if (here == solid[samples[thereIndex]])
                    continue;

                // The four cells around this face, at offsets (du, dv) ∈ {−1, 0} on the other two axes.
                // a→b→c→d runs counter-clockwise seen from +axis. Godot draws clockwise faces,
                // so a face pointing +axis (solid below, air above) uses a→d→c→b.
                int u = (axis + 1) % 3, v = (axis + 2) % 3;
                var a = CellAround(x, y, z, u, v, -1, -1, cellsPerAxis);
                var b = CellAround(x, y, z, u, v, 0, -1, cellsPerAxis);
                var c = CellAround(x, y, z, u, v, 0, 0, cellsPerAxis);
                var d = CellAround(x, y, z, u, v, -1, 0, cellsPerAxis);
                // Face UVs follow a→b→c→d whatever the winding.
                if (here)
                {
                    quad[0] = a; quad[1] = d; quad[2] = c; quad[3] = b;
                    quadUv[0] = uvOf[0]; quadUv[1] = uvOf[3]; quadUv[2] = uvOf[2]; quadUv[3] = uvOf[1];
                }
                else
                {
                    quad[0] = a; quad[1] = b; quad[2] = c; quad[3] = d;
                    uvOf.CopyTo(quadUv);
                }

                var facing = Axis(axis) * (here ? 1f : -1f);
                var flat = Vector3.Cross(cellVertex[c] - cellVertex[a], cellVertex[d] - cellVertex[b]);
                flat = flat.LengthSquared() > 1e-8f ? Vector3.Normalize(flat) : facing;
                if (Vector3.Dot(flat, facing) < 0)
                    flat = -flat;

                // Face color: the solid block's color, with per-block variation that shows on
                // blocky surfaces (worked blocks, rock) and fades out on smooth ones (sand).
                var blockIndex = here ? hereIndex : thereIndex;
                var blockId = samples[blockIndex];
                var faceWorked = worked is not null && (worked[hereIndex] || worked[thereIndex]);
                var blockiness = faceWorked ? 1f : 1f - smoothTable[blockId] * shaping;
                var (bx, by, bz) = here ? (x, y, z) : (x + dx, y + dy, z + dz);
                var shade = 1f + ShadeVariation * blockiness *
                    ((float)Hashing.Random01(0, origin.X + bx, origin.Y + by, origin.Z + bz, 0x5AADE) - 0.5f);
                var (r, g, bl) = _content.Block(blockId).Color;
                var color = new Vector3(r, g, bl) * shade;

                // Blending: a higher-priority material next to this face creeps over it from the
                // corners it touches.
                var overlay = -1;
                var weights = Vector4.Zero;
                // Only placed blocks keep hard texture edges; faces dug into natural ground blend as usual.
                var placed = worked is not null && worked[blockIndex];
                if (!placed && priority[blockId] > 0)
                {
                    var outward = here ? 1 : -1;
                    blockPos[0] = bx; blockPos[1] = by; blockPos[2] = bz;
                    for (var i = 0; i < 4; i++)
                    {
                        var count = CornerSources(samples, worked, n, blockPos, axis, u, v, i, outward, solid, sources[(i * 8)..]);
                        sourceCount[i] = count;
                        for (var k = 0; k < count; k++)
                        {
                            var id = sources[i * 8 + k];
                            if (priority[id] > priority[blockId] && (overlay < 0 || priority[id] > priority[overlay]))
                                overlay = id;
                        }
                    }
                    if (overlay >= 0)
                        for (var i = 0; i < 4; i++)
                            if (sources.Slice(i * 8, sourceCount[i]).Contains((ushort)overlay))
                                weights[i] = 1;
                }
                var facingCode = FacingCode(flat);
                var faceInfo = new Vector4(blockId, overlay, shade, facingCode);

                // Which texture, and how turned: by the face's own facing for natural (smoothed)
                // faces; by the grid face for turned blocks, which are always crisp.
                var kind = rotationTable[blockId];
                var (slot, turns) = kind == BlockRotation.None
                    ? (facingCode == 2 ? BlockRotations.Top : facingCode == 3 ? BlockRotations.Bottom : BlockRotations.Side, 0)
                    : BlockRotations.FaceTexture(kind, rotations?[blockIndex] ?? 0, axis * 2 + (here ? 0 : 1));
                var texture = new Vector2(slot, turns);

                var start = positions.Count;
                for (var i = 0; i < 4; i++)
                {
                    var cell = quad[i];
                    positions.Add(cellVertex[cell]);
                    normals.Add(Vector3.Normalize(Vector3.Lerp(flat, cellNormal[cell], cellSmooth[cell])));
                    colors.Add(color);
                    faceUvs.Add(quadUv[i]);
                    faces.Add(faceInfo);
                    corners.Add(weights);
                    textures.Add(texture);
                }
                indices.Add(start); indices.Add(start + 1); indices.Add(start + 2);
                indices.Add(start); indices.Add(start + 2); indices.Add(start + 3);
            }
        }

        return new MeshData(positions.ToArray(), normals.ToArray(), colors.ToArray(), faceUvs.ToArray(),
            faces.ToArray(), corners.ToArray(), textures.ToArray(), indices.ToArray());
    }

    /// <summary>
    /// The blocks that can blend onto one corner of a block face: those around the corner in the
    /// face's own layer whose same side is open, and those in the layer outside it (steps up)
    /// that are open toward the air in front of the face.
    /// Worked cells don't count. Fills <paramref name="found"/> and returns how many.
    /// </summary>
    private static int CornerSources(ushort[] samples, bool[]? worked, int n, ReadOnlySpan<int> block,
        int axis, int u, int v, int corner, int outward, ReadOnlySpan<bool> solid, Span<ushort> found)
    {
        var (du, dv) = corner switch { 0 => (-1, -1), 1 => (0, -1), 2 => (0, 0), _ => (-1, 0) };
        Span<int> p = stackalloc int[3];
        var count = 0;
        for (var layer = 0; layer <= 1; layer++)
        for (var j = 0; j < 4; j++)
        {
            int su = du + (j & 1), sv = dv + (j >> 1); // offset from the block, −1 to 1
            block.CopyTo(p);
            p[axis] += layer * outward;
            p[u] += su;
            p[v] += sv;
            var index = SampleIndex(p[0], p[1], p[2], n);
            var id = samples[index];
            if (!solid[id] || (worked is not null && worked[index]))
                continue;
            // Only blocks whose surface meets ours count; buried ones don't show.
            bool open;
            if (layer == 0)
            {
                p[axis] += outward; // same layer: open on the side our face looks out of
                open = !solid[samples[SampleIndex(p[0], p[1], p[2], n)]];
            }
            else
            {
                // A step up: open toward the air in front of our face.
                open = false;
                if (su != 0)
                    open |= !solid[samples[SampleIndex(p[0] - (u == 0 ? su : 0), p[1] - (u == 1 ? su : 0), p[2] - (u == 2 ? su : 0), n)]];
                if (sv != 0)
                    open |= !solid[samples[SampleIndex(p[0] - (v == 0 ? sv : 0), p[1] - (v == 1 ? sv : 0), p[2] - (v == 2 ? sv : 0), n)]];
            }
            if (open)
                found[count++] = id;
        }
        return count;
    }

    /// <summary>
    /// Copies the chunk and a one-block border from its 26 neighbors into a sample array.
    /// Returns the matching "worked" flags, or null when none of those chunks has player edits.
    /// </summary>
    public static bool[]? Gather(VoxelWorld world, ChunkPos pos, ushort[] samples) => Gather(world, pos, samples, out _);

    /// <summary>As <see cref="Gather(VoxelWorld, ChunkPos, ushort[])"/>, also giving each block's rotation (null when none is turned).</summary>
    public static bool[]? Gather(VoxelWorld world, ChunkPos pos, ushort[] samples, out byte[]? rotations)
    {
        var size = world.ChunkSize;
        var n = size + 2;
        var chunks = new Chunk?[27];
        var bedrock = world.GetBlock(new BlockPos(0, world.Topology.Settings.MinY - 1, 0));
        var anyWorked = false;
        var anyTurned = false;

        for (var dz = -1; dz <= 1; dz++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
        {
            var neighbor = new ChunkPos(pos.X + dx, pos.Y + dy, pos.Z + dz);
            var chunk = world.ChunkExists(neighbor) ? world.GetOrGenerate(neighbor) : null;
            chunks[(dx + 1) + (dy + 1) * 3 + (dz + 1) * 9] = chunk;
            anyWorked |= chunk is { HasWorkedCells: true };
            anyTurned |= chunk is { Rotations: not null };
        }

        var worked = anyWorked ? new bool[samples.Length] : null;
        rotations = anyTurned ? new byte[samples.Length] : null;
        var belowWorld = world.Topology.Settings.MinY;
        for (var z = -1; z <= size; z++)
        for (var y = -1; y <= size; y++)
        for (var x = -1; x <= size; x++)
        {
            int cx = x < 0 ? -1 : x >= size ? 1 : 0;
            int cy = y < 0 ? -1 : y >= size ? 1 : 0;
            int cz = z < 0 ? -1 : z >= size ? 1 : 0;
            var chunk = chunks[(cx + 1) + (cy + 1) * 3 + (cz + 1) * 9];
            var index = SampleIndex(x, y, z, n);
            if (chunk is null)
            {
                samples[index] = (pos.Y + cy) * size < belowWorld ? bedrock : GameContent.Air;
                continue;
            }
            int lx = x - cx * size, ly = y - cy * size, lz = z - cz * size;
            samples[index] = chunk.Get(lx, ly, lz);
            if (worked is not null)
                worked[index] = chunk.IsWorked(lx, ly, lz);
            if (rotations is not null)
                rotations[index] = chunk.GetRotation(lx, ly, lz);
        }
        return worked;
    }

    /// <summary>
    /// The axis a face points along most: 0 +X, 1 −X, 2 +Y, 3 −Y, 4 +Z, 5 −Z. Textures are projected
    /// along it for the whole face, so a face never splits between projections.
    /// </summary>
    public static int FacingCode(Vector3 normal)
    {
        var a = Vector3.Abs(normal);
        if (a.Y >= a.X && a.Y >= a.Z)
            return normal.Y > 0 ? 2 : 3;
        if (a.X >= a.Z)
            return normal.X > 0 ? 0 : 1;
        return normal.Z > 0 ? 4 : 5;
    }

    private static int SampleIndex(int x, int y, int z, int n) => (x + 1) + (y + 1) * n + (z + 1) * n * n;

    private static int CellIndex(int cx, int cy, int cz, int perAxis) =>
        (cx + 1) + (cy + 1) * perAxis + (cz + 1) * perAxis * perAxis;

    private static int CellAround(int x, int y, int z, int u, int v, int du, int dv, int perAxis)
    {
        Span<int> p = [x, y, z];
        p[u] += du;
        p[v] += dv;
        return CellIndex(p[0], p[1], p[2], perAxis);
    }

    private static Vector3 CornerOffset(int i) => new(i & 1, (i >> 1) & 1, (i >> 2) & 1);

    private static Vector3 Axis(int axis) => axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
}
