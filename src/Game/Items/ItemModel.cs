using Automs.Core.Content;
using Automs.Core.Items;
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

    private static readonly Dictionary<int, (Mesh Mesh, Material Material)> Cache = [];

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
        var (mesh, material) = Look(content, stack.Item);
        var pieces = Pieces(stack.Count);
        var scale = pieces > 1 ? 0.85f : 1f;
        for (var i = 0; i < pieces; i++)
            root.AddChild(new MeshInstance3D
            {
                Mesh = mesh,
                MaterialOverride = material,
                Position = Pile[i].Offset,
                Rotation = Pile[i].Rotation,
                Scale = Vector3.One * scale,
            });
    }

    private static (Mesh, Material) Look(GameContent content, int item)
    {
        if (Cache.TryGetValue(item, out var look))
            return look;
        var (r, g, b) = content.Item(item).Color;
        var mesh = new BoxMesh { Size = Size(content, item) };
        var material = new StandardMaterial3D { AlbedoColor = new Color(r, g, b), Roughness = 1f };
        look = (mesh, material);
        Cache[item] = look;
        return look;
    }
}
