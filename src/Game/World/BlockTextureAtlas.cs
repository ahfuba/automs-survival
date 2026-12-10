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
        FarFade.Register(); // the terrain shader reads the long view's hand-over
        var count = content.Blocks.Count;
        _faces = new int[count, 4];
        _faceTextures = new ImageTexture?[count, 4];
        _fallback = new Color[count];
        var info = Image.CreateEmpty(count, 3, false, Image.Format.Rgba8);

        foreach (var entry in content.Blocks)
        {
            var id = entry.RuntimeId;
            var block = entry.Value;
            var name = entry.Id.Path;
            ReadOnlySpan<string?> chosen = [block.Textures.Top, block.Textures.Side, block.Textures.Bottom];
            ReadOnlySpan<string> suffix = ["_top", "_side", "_bottom"];
            for (var f = 0; f < 3; f++)
                _faces[id, f] = block.IsSolid ? LayerFor(chosen[f], name + suffix[f], name) : -1;
            if (block.IsSolid && _faces[id, 0] < 0 && _faces[id, 1] < 0 && _faces[id, 2] < 0)
            {
                // No art yet: a placeholder, so new blocks don't show as flat colour.
                var layer = Placeholder(name, block);
                _faces[id, 0] = _faces[id, 1] = _faces[id, 2] = layer;
            }
            if (_faces[id, 2] < 0)
                _faces[id, 2] = _faces[id, 0]; // no bottom of its own: same as the top (log ends)
            _faces[id, 3] = block.IsSolid ? LayerFor(block.Textures.Front, name + "_front") : -1;
            if (_faces[id, 3] < 0)
                _faces[id, 3] = _faces[id, 1]; // no front of its own: same as the sides
            // Row 2: G, B, A = the light the block gives off (its own faces glow with it).
            var glow = block.Light;
            info.SetPixel(id, 2, new Color((_faces[id, 3] + 1) / 255f, glow.R / 15f, glow.G / 15f, glow.B / 15f));

            info.SetPixel(id, 0, new Color(
                (_faces[id, 0] + 1) / 255f, (_faces[id, 1] + 1) / 255f, (_faces[id, 2] + 1) / 255f, 1));
            // Orientation: 0 fixed, 1 any way on every face, 2 any way on top and bottom but sides only mirrored.
            var orientation = !block.RandomTextureOrientation ? 0 : _faces[id, 1] == _faces[id, 0] ? 1 : 2;
            var (r, g, b) = block.Color;
            info.SetPixel(id, 1, new Color(r, g, b, orientation / 255f));
            _fallback[id] = new Color(r, g, b).SrgbToLinear();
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
    /// A face's average colour (linear, opaque pixels only), as it looks from far away; the
    /// block's fallback colour when it has no texture. For the long view.
    /// </summary>
    public Color Average(ushort block, int face)
    {
        var layer = _faces[block, face];
        if (layer < 0)
            return _fallback[block];
        var image = _images[layer];
        float r = 0, g = 0, b = 0, n = 0;
        for (var y = 0; y < TextureSize; y++)
        for (var x = 0; x < TextureSize; x++)
        {
            var c = image.GetPixel(x, y);
            if (c.A < 0.5f)
                continue;
            var linear = c.SrgbToLinear();
            r += linear.R; g += linear.G; b += linear.B; n++;
        }
        return n == 0 ? _fallback[block] : new Color(r / n, g / n, b / n);
    }

    private readonly Color[] _fallback;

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

    /// <summary>
    /// A stand-in texture for a block without one: an ore's colour speckled over the texture it
    /// names (<see cref="BlockType.Speckled"/>), or else grain in the block's own colour.
    /// </summary>
    private int Placeholder(string name, BlockType block)
    {
        var (r, g, b) = block.Color;
        var colour = new Color(r, g, b);
        var seed = 2166136261u; // FNV-1a: the same speckles every run
        foreach (var c in name)
            seed = (seed ^ c) * 16777619u;
        float Random(int x, int y, uint salt)
        {
            var h = (uint)(x * 73856093) ^ (uint)(y * 19349663) ^ seed ^ (salt * 83492791);
            h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
            return (h & 0xFFFF) / 65535f;
        }
        Image image;
        var host = block.Speckled is { } speckled && LayerFor(speckled) is var at and >= 0 ? _images[at] : null;
        if (host is not null)
        {
            image = (Image)host.Duplicate();
            image.ClearMipmaps();
            // Clumps of two or three pixels, lighter on their top-left edge.
            for (var n = 0; n < 7; n++)
            {
                int cx = 1 + (int)(Random(n, 0, 1) * 13), cy = 1 + (int)(Random(n, 0, 2) * 13);
                for (var dy = 0; dy < 2; dy++)
                for (var dx = 0; dx < 2; dx++)
                    if (dx + dy < 2 || Random(n, dx, 3) < 0.5f)
                        image.SetPixel(cx + dx, cy + dy, (dx + dy == 0 ? colour.Lightened(0.25f) : colour.Darkened(0.1f * (dx + dy))));
            }
        }
        else
        {
            image = Image.CreateEmpty(TextureSize, TextureSize, false, Image.Format.Rgba8);
            for (var y = 0; y < TextureSize; y++)
            for (var x = 0; x < TextureSize; x++)
            {
                var v = Random(x, y, 4) - 0.5f;
                image.SetPixel(x, y, v > 0 ? colour.Lightened(v * 0.18f) : colour.Darkened(-v * 0.22f));
            }
        }
        image.GenerateMipmaps();
        _layers["placeholder:" + name] = _images.Count;
        _images.Add(image);
        return _images.Count - 1;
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
