using System.Numerics;
using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Meshing;

/// <summary>
/// Draws <see cref="BlockType.Cutout"/> blocks (leaves) as crisp cubes for a see-through material:
/// the texture's transparent pixels become holes. Every face is drawn unless an opaque solid block
/// covers it, including faces between two leaf blocks, so you see into the crown through the holes.
/// </summary>
public sealed class CutoutMesher
{
    /// <summary>
    /// Added to a face's facing code to mark it for the see-through material
    /// (<see cref="MeshData.Faces"/> W). Renderers put these faces in their own surface.
    /// </summary>
    public const int CutoutFacing = 8;

    private const float ShadeVariation = 0.12f;

    private readonly GameContent _content;

    public CutoutMesher(GameContent content) => _content = content;

    /// <summary>Whether a face's facing code (<see cref="MeshData.Faces"/> W) marks it as see-through.</summary>
    public static bool IsCutout(float facing) => facing >= CutoutFacing - 0.5f;

    /// <summary>
    /// Cubes for the cutout blocks in a sample block laid out like
    /// <see cref="SurfaceNetsMesher.Mesh(ushort[], int, BlockPos, bool[], bool)"/>'s. Only blocks at
    /// chunk-local 0 to size − 1 are drawn; the border is read to hide covered faces.
    /// </summary>
    public MeshData Mesh(ushort[] samples, int size, BlockPos origin, byte[]? rotations = null)
    {
        var cutout = _content.CutoutTable;
        var solid = _content.SolidTable;
        var n = size + 2;

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var colors = new List<Vector3>();
        var faceUvs = new List<Vector2>();
        var faces = new List<Vector4>();
        var corners = new List<Vector4>();
        var textures = new List<Vector2>();
        var indices = new List<int>();
        var rotationTable = _content.RotationTable;
        ReadOnlySpan<Vector2> uvs = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];

        for (var z = 0; z < size; z++)
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var id = samples[Index(x, y, z, n)];
            if (!cutout[id])
                continue;
            var (r, g, b) = _content.Block(id).Color;
            var shade = 1f + ShadeVariation * ((float)Hashing.Random01(0, origin.X + x, origin.Y + y, origin.Z + z, 0x5AADE) - 0.5f);
            var color = new Vector3(r, g, b) * shade;

            for (var side = 0; side < 6; side++)
            {
                var axis = side / 2;
                var sign = side % 2 == 0 ? 1 : -1; // facing codes: 0 +X, 1 −X, 2 +Y, 3 −Y, 4 +Z, 5 −Z
                Span<int> p = [x, y, z];
                p[axis] += sign;
                var neighbor = samples[Index(p[0], p[1], p[2], n)];
                if (solid[neighbor] && !cutout[neighbor])
                    continue; // covered by an opaque block

                // The face's four corners, counter-clockwise seen from outside, then flipped to
                // Godot's clockwise order.
                int u = (axis + 1) % 3, v = (axis + 2) % 3;
                var start = positions.Count;
                var normal = Axis(axis) * sign;
                var faceInfo = new Vector4(id, -1, shade, SurfaceNetsMesher.FacingCode(normal) + CutoutFacing);
                var (slot, turns) = BlockRotations.FaceTexture(rotationTable[id], rotations?[Index(x, y, z, n)] ?? 0, side);
                var texture = new Vector2(slot, turns);
                for (var i = 0; i < 4; i++)
                {
                    Span<float> c = [x, y, z];
                    c[axis] += sign > 0 ? 1 : 0;
                    c[u] += uvs[i].X;
                    c[v] += uvs[i].Y;
                    positions.Add(new Vector3(c[0], c[1], c[2]));
                    normals.Add(normal);
                    colors.Add(color);
                    faceUvs.Add(uvs[i]);
                    faces.Add(faceInfo);
                    corners.Add(Vector4.Zero);
                    textures.Add(texture);
                }
                // a→b→c→d runs counter-clockwise seen from +axis (u × v = axis).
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
        }

        return new MeshData(positions.ToArray(), normals.ToArray(), colors.ToArray(), faceUvs.ToArray(),
            faces.ToArray(), corners.ToArray(), textures.ToArray(), indices.ToArray());
    }

    private static int Index(int x, int y, int z, int n) => (x + 1) + (y + 1) * n + (z + 1) * n * n;

    private static Vector3 Axis(int axis) => axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
}
