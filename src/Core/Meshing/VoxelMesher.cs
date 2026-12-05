using System.Numerics;
using Automs.Core.Content;
using Automs.Core.World;

namespace Automs.Core.Meshing;

/// <summary>Triangle mesh data for one chunk, in chunk-local metres. Engine-independent.</summary>
public sealed class MeshData
{
    public static readonly MeshData Empty = new([], [], [], [], []);

    public MeshData(Vector3[] positions, Vector3[] normals, Vector4[] faces, Vector2[] textures, int[] indices)
    {
        Positions = positions;
        Normals = normals;
        Faces = faces;
        Textures = textures;
        Indices = indices;
    }

    public Vector3[] Positions { get; }
    public Vector3[] Normals { get; }

    /// <summary>
    /// Per face (same on its four vertices): X = block ID, Y = where its block starts against the
    /// metre grid (<see cref="Grid.Phase"/>, 0–63), Z = shade multiplier,
    /// W = the face's facing (see <see cref="VoxelMesher.FacingCode"/>), plus
    /// <see cref="VoxelMesher.CutoutFacing"/> for see-through faces.
    /// </summary>
    public Vector4[] Faces { get; }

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
/// Draws the cell grid as crisp cubes: a face wherever a solid cell meets an open one, with
/// neighbouring faces of the same block and texture merged into one rectangle (greedy meshing),
/// so a flat 1 m of ground is one quad, not sixteen.
/// </summary>
/// <remarks>
/// See-through blocks (<see cref="BlockType.Cutout"/>, leaves) show every face that no opaque
/// block covers, even between two leaves, so you see into a crown through the holes; their faces
/// are marked for the see-through material. Textures are projected from world position by the
/// shader, so merging never stretches them.
/// </remarks>
public sealed class VoxelMesher
{
    /// <summary>
    /// Added to a face's facing code to mark it for the see-through material
    /// (<see cref="MeshData.Faces"/> W). Renderers put these faces in their own surface.
    /// </summary>
    public const int CutoutFacing = 8;

    private readonly GameContent _content;

    public VoxelMesher(GameContent content) => _content = content;

    /// <summary>Whether a face's facing code (<see cref="MeshData.Faces"/> W) marks it as see-through.</summary>
    public static bool IsCutout(float facing) => facing >= CutoutFacing - 0.5f;

    /// <summary>
    /// The axis a face points along: 0 +X, 1 −X, 2 +Y, 3 −Y, 4 +Z, 5 −Z. Textures are projected
    /// along it for the whole face.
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

    /// <summary>Meshes one chunk, reading a one-cell border from its neighbours. Positions are in metres from the chunk's corner.</summary>
    public MeshData Mesh(VoxelWorld world, ChunkPos pos)
    {
        if (world.ChunkExists(pos) && world.GetOrGenerate(pos).IsAllAir)
            return MeshData.Empty;
        var size = world.ChunkSize;
        var n = size + 2;
        var samples = new ushort[n * n * n];
        Gather(world, pos, samples, out var rotations, out var phases);
        return Mesh(samples, size, rotations, phases: phases);
    }

    /// <summary>
    /// Meshes a sample block of (size + 2)³ IDs covering chunk-local cells −1 to size, indexed
    /// <c>(x + 1) + (y + 1)·n + (z + 1)·n²</c> with n = size + 2. Only cells 0 to size − 1 get faces;
    /// the border is read to hide covered ones.
    /// </summary>
    /// <param name="rotations">Same layout as <paramref name="samples"/>: how each cell's block is turned. Null if none is.</param>
    /// <param name="cellSize">Edge length of a cell in the output, in metres.</param>
    /// <param name="phases">Same layout: where each cell's block starts (<see cref="Grid.Phase"/>). Null if every block lines up with the metre grid.</param>
    public MeshData Mesh(ushort[] samples, int size, byte[]? rotations = null, float cellSize = Grid.CellSize, byte[]? phases = null) =>
        Mesh(samples, size, size, size, rotations, cellSize, phases);

    /// <summary>
    /// Meshes a box of cells that need not be a cube (a tall felled tree): samples cover cells −1
    /// to size on each axis, indexed <c>(x + 1) + (y + 1)·nx + (z + 1)·nx·ny</c> with nx = sizeX + 2,
    /// ny = sizeY + 2. Otherwise as the cubic version.
    /// </summary>
    public MeshData Mesh(ushort[] samples, int sizeX, int sizeY, int sizeZ, byte[]? rotations = null, float cellSize = Grid.CellSize, byte[]? phases = null)
    {
        var solid = _content.SolidTable;
        var cutout = _content.CutoutTable;
        var rotationTable = _content.RotationTable;
        int nx = sizeX + 2, ny = sizeY + 2;
        Span<int> dims = [sizeX, sizeY, sizeZ];

        // Quick exit: nothing solid, or everything opaque.
        bool anySolid = false, anyOpen = false;
        foreach (var id in samples)
        {
            anySolid |= solid[id];
            anyOpen |= !solid[id] || cutout[id];
            if (anySolid && anyOpen)
                break;
        }
        if (!anySolid || !anyOpen)
            return MeshData.Empty;

        // Working lists reused per thread: meshing runs constantly, and fresh ones each time were
        // a good part of what the garbage collector had to clean up.
        var buffers = _buffers ??= new Buffers();
        buffers.Clear();
        var (positions, normals, faces, textures, indices) = (buffers.Positions, buffers.Normals, buffers.Faces, buffers.Textures, buffers.Indices);
        var mask = buffers.Mask(Math.Max(sizeX * sizeY, Math.Max(sizeY * sizeZ, sizeX * sizeZ))); // per slice: face key + 1, or 0 for no face
        Span<int> p = stackalloc int[3];
        Span<int> q = stackalloc int[3];
        Span<float> c = stackalloc float[3];

        for (var side = 0; side < 6; side++)
        {
            var axis = side / 2;
            var sign = side % 2 == 0 ? 1 : -1; // facing codes: 0 +X, 1 −X, 2 +Y, 3 −Y, 4 +Z, 5 −Z
            int u = (axis + 1) % 3, v = (axis + 2) % 3;
            var normal = Axis(axis) * sign;
            int width = dims[u], height = dims[v];

            for (var layer = 0; layer < dims[axis]; layer++)
            {
                // Which cells in this layer show a face on this side, and what each face looks like.
                var any = false;
                for (var j = 0; j < height; j++)
                for (var i = 0; i < width; i++)
                {
                    p[axis] = layer; p[u] = i; p[v] = j;
                    var index = Index(p[0], p[1], p[2], nx, ny);
                    var id = samples[index];
                    var key = 0;
                    if (solid[id])
                    {
                        p[axis] += sign;
                        var neighbor = samples[Index(p[0], p[1], p[2], nx, ny)];
                        var see = cutout[id];
                        var covered = solid[neighbor] && !cutout[neighbor];
                        if (!covered)
                        {
                            var kind = rotationTable[id];
                            var (slot, turns) = kind == BlockRotation.None
                                ? (side == 2 ? BlockRotations.Top : side == 3 ? BlockRotations.Bottom : BlockRotations.Side, 0)
                                : BlockRotations.FaceTexture(kind, rotations?[index] ?? 0, side);
                            // Faces of blocks that start at different places never merge: each
                            // shows its texture from its own block's corner.
                            var phase = phases?[index] ?? 0;
                            key = 1 + (id | (slot << 16) | (turns << 19) | (see ? 1 << 22 : 0) | (phase << 23));
                            any = true;
                        }
                    }
                    mask[i + j * width] = key;
                }
                if (!any)
                    continue;

                // Greedy: grow each face along u, then along v while the whole row matches.
                for (var j = 0; j < height; j++)
                for (var i = 0; i < width;)
                {
                    var key = mask[i + j * width];
                    if (key == 0)
                    {
                        i++;
                        continue;
                    }
                    var w = 1;
                    while (i + w < width && mask[i + w + j * width] == key)
                        w++;
                    var h = 1;
                    while (j + h < height)
                    {
                        var row = true;
                        for (var k = 0; k < w && row; k++)
                            row = mask[i + k + (j + h) * width] == key;
                        if (!row)
                            break;
                        h++;
                    }
                    for (var dj = 0; dj < h; dj++)
                        Array.Clear(mask, i + (j + dj) * width, w);

                    var bits = key - 1;
                    var id = bits & 0xFFFF;
                    var slot = (bits >> 16) & 7;
                    var turns = (bits >> 19) & 7;
                    var see = (bits >> 22 & 1) != 0;
                    var phaseOf = (bits >> 23) & 63;
                    var faceInfo = new Vector4(id, phaseOf, 1f, side + (see ? CutoutFacing : 0));
                    var texture = new Vector2(slot, turns);

                    // Corners (0,0), (w,0), (w,h), (0,h) in (u, v): counter-clockwise seen from +axis.
                    var start = positions.Count;
                    for (var corner = 0; corner < 4; corner++)
                    {
                        q[axis] = layer + (sign > 0 ? 1 : 0);
                        q[u] = i + (corner is 1 or 2 ? w : 0);
                        q[v] = j + (corner is 2 or 3 ? h : 0);
                        c[0] = q[0] * cellSize; c[1] = q[1] * cellSize; c[2] = q[2] * cellSize;
                        positions.Add(new Vector3(c[0], c[1], c[2]));
                        normals.Add(normal);
                        faces.Add(faceInfo);
                        textures.Add(texture);
                    }
                    // Godot draws clockwise faces.
                    if (sign > 0)
                    {
                        indices.Add(start); indices.Add(start + 3); indices.Add(start + 2);
                        indices.Add(start); indices.Add(start + 2); indices.Add(start + 1);
                    }
                    else
                    {
                        indices.Add(start); indices.Add(start + 1); indices.Add(start + 2);
                        indices.Add(start); indices.Add(start + 2); indices.Add(start + 3);
                    }
                    i += w;
                }
            }
        }

        return new MeshData(positions.ToArray(), normals.ToArray(), faces.ToArray(), textures.ToArray(), indices.ToArray());
    }

    /// <summary>
    /// Copies the chunk and a one-cell border from its 26 neighbours into a sample array, with each
    /// cell's rotation (null when none is turned). Below the world reads as bedrock, missing chunks as air.
    /// </summary>
    public static void Gather(VoxelWorld world, ChunkPos pos, ushort[] samples, out byte[]? rotations, out byte[]? phases)
    {
        var size = world.ChunkSize;
        var n = size + 2;
        var chunks = new Chunk?[27];
        var bedrock = world.GetBlock(new BlockPos(0, world.Topology.Settings.MinY - 1, 0));
        var anyTurned = false;
        var anyShifted = false;

        for (var dz = -1; dz <= 1; dz++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
        {
            var neighbor = new ChunkPos(pos.X + dx, pos.Y + dy, pos.Z + dz);
            var chunk = world.ChunkExists(neighbor) ? world.GetOrGenerate(neighbor) : null;
            chunks[(dx + 1) + (dy + 1) * 3 + (dz + 1) * 9] = chunk;
            anyTurned |= chunk is { Rotations: not null };
            anyShifted |= chunk is { Phases: not null };
        }

        rotations = anyTurned ? new byte[samples.Length] : null;
        phases = anyShifted ? new byte[samples.Length] : null;
        var belowWorld = world.Topology.Settings.MinY;
        for (var z = -1; z <= size; z++)
        for (var y = -1; y <= size; y++)
        {
            int cy = y < 0 ? -1 : y >= size ? 1 : 0;
            int cz = z < 0 ? -1 : z >= size ? 1 : 0;
            for (var x = -1; x <= size; x++)
            {
                int cx = x < 0 ? -1 : x >= size ? 1 : 0;
                var chunk = chunks[(cx + 1) + (cy + 1) * 3 + (cz + 1) * 9];
                var index = Index(x, y, z, n, n);
                if (chunk is null)
                {
                    samples[index] = (pos.Y + cy) * size < belowWorld ? bedrock : GameContent.Air;
                    continue;
                }
                int lx = x - cx * size, ly = y - cy * size, lz = z - cz * size;
                samples[index] = chunk.Get(lx, ly, lz);
                if (rotations is not null)
                    rotations[index] = chunk.GetRotation(lx, ly, lz);
                if (phases is not null)
                    phases[index] = chunk.GetPhase(lx, ly, lz);
            }
        }
    }

    [ThreadStatic]
    private static Buffers? _buffers;

    /// <summary>A thread's working lists for <see cref="Mesh(ushort[], int, int, int, byte[], float, byte[])"/>.</summary>
    private sealed class Buffers
    {
        public readonly List<Vector3> Positions = [], Normals = [];
        public readonly List<Vector4> Faces = [];
        public readonly List<Vector2> Textures = [];
        public readonly List<int> Indices = [];
        private int[] _mask = [];

        /// <summary>A cleared slice mask of at least <paramref name="size"/>.</summary>
        public int[] Mask(int size)
        {
            if (_mask.Length < size)
                _mask = new int[size];
            else
                Array.Clear(_mask);
            return _mask;
        }

        public void Clear()
        {
            Positions.Clear();
            Normals.Clear();
            Faces.Clear();
            Textures.Clear();
            Indices.Clear();
        }
    }

    private static int Index(int x, int y, int z, int nx, int ny) => (x + 1) + (y + 1) * nx + (z + 1) * nx * ny;

    private static Vector3 Axis(int axis) => axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
}
