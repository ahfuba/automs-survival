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
    /// Per face (same on its four vertices): X = block ID, Y = unused (0), Z = shade multiplier,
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
/// <para>Branches (<see cref="Branches"/>) are drawn as their boxes instead, bark along each arm,
/// and never hide a neighbour's face.</para>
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
        Gather(world, pos, samples, out var rotations, out var shapes);
        return Mesh(samples, size, rotations, shapes: shapes);
    }

    /// <summary>
    /// Meshes a sample block of (size + 2)³ IDs covering chunk-local cells −1 to size, indexed
    /// <c>(x + 1) + (y + 1)·n + (z + 1)·n²</c> with n = size + 2. Only cells 0 to size − 1 get faces;
    /// the border is read to hide covered ones.
    /// </summary>
    /// <param name="rotations">Same layout as <paramref name="samples"/>: how each cell's block is turned. Null if none is.</param>
    /// <param name="cellSize">Edge length of a cell in the output, in metres.</param>
    /// <param name="shapes">Same layout: each cell's shape (branch thickness, <see cref="Branches"/>). Null if every cell is a whole block.</param>
    public MeshData Mesh(ushort[] samples, int size, byte[]? rotations = null, float cellSize = Grid.CellSize, byte[]? shapes = null) =>
        Mesh(samples, size, size, size, rotations, cellSize, shapes);

    /// <summary>
    /// Meshes a box of cells that need not be a cube (a tall felled tree): samples cover cells −1
    /// to size on each axis, indexed <c>(x + 1) + (y + 1)·nx + (z + 1)·nx·ny</c> with nx = sizeX + 2,
    /// ny = sizeY + 2. Otherwise as the cubic version.
    /// </summary>
    public MeshData Mesh(ushort[] samples, int sizeX, int sizeY, int sizeZ, byte[]? rotations = null, float cellSize = Grid.CellSize, byte[]? shapes = null)
    {
        var solid = _content.SolidTable;
        var cutout = _content.CutoutTable;
        var rotationTable = _content.RotationTable;
        var branchTable = _content.BranchTable;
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
        if (!anySolid || (!anyOpen && shapes is null))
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
                    if (solid[id] && !(shapes is not null && Branches.IsBranch(branchTable, id, shapes[index])))
                    {
                        p[axis] += sign;
                        var neighborIndex = Index(p[0], p[1], p[2], nx, ny);
                        var neighbor = samples[neighborIndex];
                        var see = cutout[id];
                        var covered = solid[neighbor] && !cutout[neighbor] &&
                            !(shapes is not null && Branches.IsBranch(branchTable, neighbor, shapes[neighborIndex]));
                        if (!covered)
                        {
                            var kind = rotationTable[id];
                            var (slot, turns) = kind == BlockRotation.None
                                ? (side == 2 ? BlockRotations.Top : side == 3 ? BlockRotations.Bottom : BlockRotations.Side, 0)
                                : BlockRotations.FaceTexture(kind, rotations?[index] ?? 0, side);
                            key = 1 + (id | (slot << 16) | (turns << 19) | (see ? 1 << 22 : 0));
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
                    var faceInfo = new Vector4(id, 0, 1f, side + (see ? CutoutFacing : 0));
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
                    AddIndices(indices, start, sign);
                    i += w;
                }
            }
        }

        if (shapes is not null)
            MeshBranches(samples, shapes, sizeX, sizeY, sizeZ, rotations, cellSize, buffers);

        return new MeshData(positions.ToArray(), normals.ToArray(), faces.ToArray(), textures.ToArray(), indices.ToArray());
    }

    /// <summary>Godot draws clockwise faces: the two triangles of a quad whose corners go counter-clockwise seen from +axis.</summary>
    private static void AddIndices(List<int> indices, int start, int sign)
    {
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
    }

    /// <summary>
    /// The branch cells as their boxes (<see cref="Branches.Boxes"/>): every face but where an arm
    /// joins the middle at its full width, and an arm's end (it meets the next branch or the ground).
    /// Bark runs along each arm; the middle follows the cell's own rotation (toward its parent).
    /// </summary>
    private void MeshBranches(ushort[] samples, byte[] shapes, int sizeX, int sizeY, int sizeZ, byte[]? rotations, float cellSize, Buffers buffers)
    {
        var branchTable = _content.BranchTable;
        var rotationTable = _content.RotationTable;
        int nx = sizeX + 2, ny = sizeY + 2;
        Span<int> arms = stackalloc int[6];
        Span<Physics.Box> boxes = stackalloc Physics.Box[Branches.MaxBoxes];
        Span<int> boxSide = stackalloc int[Branches.MaxBoxes]; // -1 for the middle, else the arm's side
        for (var z = 0; z < sizeZ; z++)
        for (var y = 0; y < sizeY; y++)
        for (var x = 0; x < sizeX; x++)
        {
            var index = Index(x, y, z, nx, ny);
            var id = samples[index];
            if (!Branches.IsBranch(branchTable, id, shapes[index]))
                continue;
            var width = Branches.Width(shapes[index]);
            var count = 1;
            boxSide[0] = -1;
            for (var side = 0; side < 6; side++)
            {
                var (dx, dy, dz) = BlockRotations.Vector(side);
                var next = Index(x + dx, y + dy, z + dz, nx, ny);
                arms[side] = Branches.Arm(_content, side, width, samples[next], shapes[next]);
                if (arms[side] > 0)
                    boxSide[count++] = side;
            }
            Branches.Boxes(width, arms, boxes);
            var kind = rotationTable[id];
            var corner = new Vector3(x, y, z);
            for (var b = 0; b < count; b++)
            {
                var box = boxes[b];
                var armSide = boxSide[b];
                // Bark along the arm; the middle as the cell is turned.
                var rotation = armSide < 0 ? (byte)(rotations?[index] ?? 0) : BlockRotations.Pointing(kind, armSide);
                for (var side = 0; side < 6; side++)
                {
                    if (armSide < 0 && arms[side] >= width)
                        continue; // a full-width arm carries on from here
                    if (armSide >= 0 && (side == armSide || side == BlockRotations.Opposite(armSide)))
                        continue; // the arm's ends: inside the middle, and against the next branch or ground
                    var (slot, turns) = BlockRotations.FaceTexture(kind, rotation, side);
                    AddBox(buffers, box, side, (corner, cellSize), new Vector4(id, 0, 1f, side), new Vector2(slot, turns));
                }
            }
        }
    }

    /// <summary>One face of a box (in cells from <paramref name="at"/>'s corner) as a quad.</summary>
    private static void AddBox(Buffers buffers, Physics.Box box, int side, (Vector3 Corner, float CellSize) at, Vector4 faceInfo, Vector2 texture)
    {
        var axis = side / 2;
        var sign = side % 2 == 0 ? 1 : -1;
        int u = (axis + 1) % 3, v = (axis + 2) % 3;
        var normal = Axis(axis) * sign;
        var start = buffers.Positions.Count;
        Span<float> q = stackalloc float[3];
        for (var corner = 0; corner < 4; corner++)
        {
            q[axis] = Get(sign > 0 ? box.Max : box.Min, axis);
            q[u] = Get(corner is 1 or 2 ? box.Max : box.Min, u);
            q[v] = Get(corner is 2 or 3 ? box.Max : box.Min, v);
            buffers.Positions.Add((new Vector3(q[0], q[1], q[2]) + at.Corner) * at.CellSize);
            buffers.Normals.Add(normal);
            buffers.Faces.Add(faceInfo);
            buffers.Textures.Add(texture);
        }
        AddIndices(buffers.Indices, start, sign);
    }

    private static float Get(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    /// <summary>
    /// Copies the chunk and a one-cell border from its 26 neighbours into a sample array, with each
    /// cell's rotation (null when none is turned). Below the world reads as bedrock, missing chunks as air.
    /// </summary>
    public static void Gather(VoxelWorld world, ChunkPos pos, ushort[] samples, out byte[]? rotations, out byte[]? shapes)
    {
        var size = world.ChunkSize;
        var n = size + 2;
        var chunks = new Chunk?[27];
        var bedrock = world.GetBlock(new BlockPos(0, world.Topology.Settings.MinY - 1, 0));
        var anyTurned = false;
        var anyShaped = false;

        for (var dz = -1; dz <= 1; dz++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
        {
            var neighbor = new ChunkPos(pos.X + dx, pos.Y + dy, pos.Z + dz);
            var chunk = world.ChunkExists(neighbor) ? world.GetOrGenerate(neighbor) : null;
            chunks[(dx + 1) + (dy + 1) * 3 + (dz + 1) * 9] = chunk;
            anyTurned |= chunk is { Rotations: not null };
            anyShaped |= chunk is { Shapes: not null };
        }

        rotations = anyTurned ? new byte[samples.Length] : null;
        shapes = anyShaped ? new byte[samples.Length] : null;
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
                if (shapes is not null)
                    shapes[index] = chunk.GetShape(lx, ly, lz);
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
