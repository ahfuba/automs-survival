using Automs.Core.Content;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// The block textures from <c>assets/textures/blocks</c>, gathered into one texture array, plus a
/// small info texture the terrain shader reads per block (which layer each face uses, blend
/// reach, fallback color). Built once from the content; shared by terrain, icons and item drops.
/// </summary>
public sealed class BlockTextureAtlas
{
    public const int TextureSize = 16;
    private const string Folder = "res://assets/textures/blocks/";

    private static BlockTextureAtlas? _shared;

    private readonly Dictionary<string, int> _layers = [];
    private readonly List<Image> _images = [];
    private readonly int[,] _faces; // [block, face] → layer or −1; faces 0 top, 1 side, 2 bottom, 3 front
    private readonly ImageTexture?[,] _faceTextures;

    private BlockTextureAtlas(GameContent content)
    {
        var count = content.Blocks.Count;
        _faces = new int[count, 4];
        _faceTextures = new ImageTexture?[count, 4];
        var info = Image.CreateEmpty(count, 3, false, Image.Format.Rgba8);
        var reach = content.BlendReachTable;

        foreach (var entry in content.Blocks)
        {
            var id = entry.RuntimeId;
            var block = entry.Value;
            var name = entry.Id.Path;
            ReadOnlySpan<string?> chosen = [block.Textures.Top, block.Textures.Side, block.Textures.Bottom];
            ReadOnlySpan<string> suffix = ["_top", "_side", "_bottom"];
            for (var f = 0; f < 3; f++)
                _faces[id, f] = block.IsSolid ? LayerFor(chosen[f], name + suffix[f], name) : -1;
            if (_faces[id, 2] < 0)
                _faces[id, 2] = _faces[id, 0]; // no bottom of its own: same as the top (log ends)
            _faces[id, 3] = block.IsSolid ? LayerFor(block.Textures.Front, name + "_front") : -1;
            if (_faces[id, 3] < 0)
                _faces[id, 3] = _faces[id, 1]; // no front of its own: same as the sides
            info.SetPixel(id, 2, new Color((_faces[id, 3] + 1) / 255f, 0, 0, 1));

            info.SetPixel(id, 0, new Color(
                (_faces[id, 0] + 1) / 255f, (_faces[id, 1] + 1) / 255f, (_faces[id, 2] + 1) / 255f, reach[id]));
            // Orientation: 0 fixed, 1 any way on every face, 2 any way on top and bottom but sides only mirrored.
            var orientation = !block.RandomTextureOrientation ? 0 : _faces[id, 1] == _faces[id, 0] ? 1 : 2;
            var (r, g, b) = block.Color;
            info.SetPixel(id, 1, new Color(r, g, b, orientation / 255f));
        }

        Info = ImageTexture.CreateFromImage(info);
        if (_images.Count == 0)
            _images.Add(Image.CreateEmpty(TextureSize, TextureSize, true, Image.Format.Rgba8)); // arrays can't be empty
        Array = new Texture2DArray();
        Array.CreateFromImages([.. _images]);
        GD.Print($"Block textures: {_layers.Count} loaded from {Folder}");
    }

    /// <summary>The atlas for this content, built on first use.</summary>
    public static BlockTextureAtlas For(GameContent content) => _shared ??= new BlockTextureAtlas(content);

    public Texture2DArray Array { get; }
    public ImageTexture Info { get; }

    /// <summary>A face's texture (0 top, 1 side, 2 bottom, 3 front), or null when the block has none.</summary>
    public ImageTexture? Face(ushort block, int face)
    {
        var layer = _faces[block, face];
        if (layer < 0)
            return null;
        return _faceTextures[block, face] ??= ImageTexture.CreateFromImage(Unmipped(_images[layer]));
    }

    /// <summary>
    /// A material that draws terrain with these textures. <paramref name="cutout"/>: the one for
    /// see-through blocks (leaves), where transparent texture pixels are holes.
    /// </summary>
    public ShaderMaterial CreateTerrainMaterial(bool cutout = false)
    {
        var shader = cutout ? "res://src/Game/World/TerrainCutout.gdshader" : "res://src/Game/World/Terrain.gdshader";
        var material = new ShaderMaterial { Shader = GD.Load<Shader>(shader) };
        material.SetShaderParameter("block_textures", Array);
        material.SetShaderParameter("block_info", Info);
        material.SetShaderParameter("texture_size", (float)TextureSize);
        return material;
    }

    /// <summary>The first of the candidate names that has a file, as an array layer; −1 if none.</summary>
    private int LayerFor(params ReadOnlySpan<string?> names)
    {
        foreach (var name in names)
        {
            if (name is null)
                continue;
            if (_layers.TryGetValue(name, out var known))
                return known;
            if (Load(Folder + name + ".png") is not { } image)
                continue;
            _layers[name] = _images.Count;
            _images.Add(image);
            return _images.Count - 1;
        }
        return -1;
    }

    /// <summary>
    /// Loads through Godot's importer when the file has been imported, else straight from the PNG
    /// (so a new texture shows up before the editor has seen it). Always 16 × 16 RGBA with mipmaps.
    /// </summary>
    internal static Image? Load(string path)
    {
        Image? image = null;
        if (ResourceLoader.Exists(path))
            image = GD.Load<Texture2D>(path)?.GetImage();
        else if (Godot.FileAccess.FileExists(path))
        {
            image = new Image();
            if (image.LoadPngFromBuffer(Godot.FileAccess.GetFileAsBytes(path)) != Error.Ok)
                image = null;
        }
        if (image is null)
            return null;

        if (image.IsCompressed())
            image.Decompress();
        image.ClearMipmaps();
        image.Convert(Image.Format.Rgba8);
        if (image.GetWidth() != TextureSize || image.GetHeight() != TextureSize)
        {
            GD.PushWarning($"{path} is {image.GetWidth()}×{image.GetHeight()}; block textures are {TextureSize}×{TextureSize}. Resizing.");
            image.Resize(TextureSize, TextureSize, Image.Interpolation.Nearest);
        }
        image.GenerateMipmaps();
        return image;
    }

    private static Image Unmipped(Image image)
    {
        var copy = (Image)image.Duplicate();
        copy.ClearMipmaps();
        return copy;
    }
}
