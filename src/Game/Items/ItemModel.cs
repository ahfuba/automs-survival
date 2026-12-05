using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Items;

/// <summary>
/// The small, low-detail look of an item in the world: block items are little cubes, other items
/// are thin tiles (to become the pixel-art icon with depth once textures exist). Bigger stacks
/// show as a small pile of up to four pieces.
/// </summary>
public static class ItemModel
{
    public const float BlockSize = 0.25f;

    private static readonly Dictionary<int, Mesh> Cache = [];

    // Where the extra pieces of a pile sit, and how they are turned.
    private static readonly (Vector3 Offset, Vector3 Rotation)[] Pile =
    [
        (Vector3.Zero, Vector3.Zero),
        (new Vector3(0.07f, 0.06f, 0.05f), new Vector3(0.3f, 0.7f, 0.1f)),
        (new Vector3(-0.06f, 0.1f, -0.04f), new Vector3(-0.2f, 1.9f, 0.3f)),
        (new Vector3(0.03f, 0.15f, -0.07f), new Vector3(0.5f, 2.8f, -0.2f)),
    ];

    public static bool IsBlock(GameContent content, int item) => content.BlockOf(item) >= 0;

    /// <summary>Size of one piece, which is also the physics box.</summary>
    public static Vector3 Size(GameContent content, int item) =>
        IsBlock(content, item) ? new Vector3(BlockSize, BlockSize, BlockSize) : new Vector3(0.32f, 0.32f, 0.05f);

    /// <summary>How many pieces a stack of this size shows.</summary>
    public static int Pieces(int count) => count <= 1 ? 1 : count <= 16 ? 2 : count <= 32 ? 3 : 4;

    /// <summary>
    /// How a stack looks: how many pieces, and how big each is. Material (counted in cells) shows
    /// its volume: under a cubic metre one smaller cube, sized by how much there is; a metre or
    /// more, a pile of full-size ones.
    /// </summary>
    public static (int Pieces, float Scale) Shape(GameContent content, ItemStack stack)
    {
        var unit = stack.Unit(content);
        if (unit <= 1)
            return (Pieces(stack.Count), Pieces(stack.Count) > 1 ? 0.85f : 1f);
        if (stack.Count < unit)
        {
            // Rounded to eighths so a stack's look only changes now and then.
            var scale = MathF.Max(0.35f, MathF.Cbrt((float)stack.Count / unit));
            return (1, MathF.Round(scale * 8) / 8);
        }
        var pieces = Pieces(stack.Count / unit);
        return (pieces, pieces > 1 ? 0.85f : 1f);
    }

    public static Node3D Build(GameContent content, ItemStack stack)
    {
        var root = new Node3D { Name = "Model" };
        Fill(root, content, stack);
        return root;
    }

    /// <summary>Replaces a model's pieces to match a stack.</summary>
    public static void Fill(Node3D root, GameContent content, ItemStack stack)
    {
        foreach (var child in root.GetChildren())
            child.QueueFree();
        if (stack.IsEmpty)
            return;
        var mesh = Look(content, stack.Item);
        var (pieces, scale) = Shape(content, stack);
        // A small piece sits on the bottom of the (full-size) physics box, not floating in its middle.
        var drop = new Vector3(0, -Size(content, stack.Item).Y * (1 - scale) / 2, 0);
        for (var i = 0; i < pieces; i++)
            root.AddChild(new MeshInstance3D
            {
                Mesh = mesh,
                Position = Pile[i].Offset + drop,
                Rotation = Pile[i].Rotation,
                Scale = Vector3.One * scale,
            });
    }

    /// <summary>
    /// Builds every item's model ahead, while the world loads: the first one built (its
    /// materials, textures and code run for the first time) took about 40 ms, which landed on the
    /// frame a tree was felled and its logs dropped.
    /// </summary>
    public static void Prewarm(GameContent content)
    {
        for (var item = 0; content.IsItem(item); item++)
            Look(content, item);
    }

    private static Mesh Look(GameContent content, int item)
    {
        if (Cache.TryGetValue(item, out var mesh))
            return mesh;
        var (r, g, b) = content.Item(item).Color;
        var color = new Color(r, g, b);
        if (IsBlock(content, item))
        {
            var atlas = BlockTextureAtlas.For(content);
            var block = (ushort)content.BlockOf(item);
            mesh = Cube(BlockSize, [atlas.Face(block, 0), atlas.Face(block, 1), atlas.Face(block, 2)], color);
        }
        else
        {
            mesh = new BoxMesh { Size = Size(content, item), Material = Plain(null, color) };
        }
        Cache[item] = mesh;
        return mesh;
    }

    /// <summary>A cube with its top, sides and bottom as separate surfaces, each with its own texture.</summary>
    private static ArrayMesh Cube(float size, Texture2D?[] faces, Color color)
    {
        var h = size / 2;
        var mesh = new ArrayMesh();
        // Each face: normal, then the texture's right and down directions on it.
        (Vector3 Normal, Vector3 Right, Vector3 Down)[][] groups =
        [
            [(Vector3.Up, Vector3.Right, Vector3.Back)],
            [
                (Vector3.Back, Vector3.Right, Vector3.Down), (Vector3.Forward, Vector3.Left, Vector3.Down),
                (Vector3.Right, Vector3.Forward, Vector3.Down), (Vector3.Left, Vector3.Back, Vector3.Down),
            ],
            [(Vector3.Down, Vector3.Right, Vector3.Forward)],
        ];
        for (var g = 0; g < 3; g++)
        {
            var tool = new SurfaceTool();
            tool.Begin(Mesh.PrimitiveType.Triangles);
            foreach (var (normal, right, down) in groups[g])
            {
                var center = normal * h;
                Vector3[] corners = [center - right * h - down * h, center + right * h - down * h, center + right * h + down * h, center - right * h + down * h];
                Vector2[] uvs = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
                foreach (var i in new[] { 0, 1, 2, 0, 2, 3 })
                {
                    tool.SetNormal(normal);
                    tool.SetUV(uvs[i]);
                    tool.AddVertex(corners[i]);
                }
            }
            tool.Commit(mesh);
            mesh.SurfaceSetMaterial(g, Plain(faces[g], color));
        }
        return mesh;
    }

    private static StandardMaterial3D Plain(Texture2D? texture, Color color) => new()
    {
        AlbedoColor = texture is null ? color : Colors.White,
        AlbedoTexture = texture,
        TextureFilter = BaseMaterial3D.TextureFilterEnum.NearestWithMipmaps,
        Roughness = 1f,
    };
}
