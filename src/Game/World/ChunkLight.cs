using Automs.Core.Lighting;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// The light of the chunks near the player, on the GPU: one layer of a texture array per chunk
/// (its cells and one beyond, see <see cref="LightField"/>), which the terrain shader samples with
/// smooth filtering, so light fades softly across merged faces and darkens inside corners.
/// </summary>
/// <remarks>
/// A layer is the 18³ box laid out as 18 × (18·18) texels, rows y + 18·z, channels sky, red,
/// green, blue. Chunks without a layer (far off, or all open sky) draw fully sky-lit.
/// </remarks>
public sealed class ChunkLight : IDisposable
{
    private readonly int _box;
    private readonly Stack<int> _free = new();

    public ChunkLight(int boxSize)
    {
        _box = boxSize;
        var limit = RenderingServer.GetRenderingDevice() is { } device
            ? (int)device.LimitGet(RenderingDevice.Limit.MaxTextureArrayLayers)
            : 256;
        Capacity = Math.Clamp(limit, 64, 2048);
        var blank = Image.CreateEmpty(_box, _box * _box, false, Image.Format.Rgba8);
        var layers = new Godot.Collections.Array<Image>();
        for (var i = 0; i < Capacity; i++)
            layers.Add(blank);
        Texture = new Texture2DArray();
        Texture.CreateFromImages(layers);
        for (var i = Capacity - 1; i >= 0; i--)
            _free.Push(i);
    }

    /// <summary>How many chunks can have their light at once.</summary>
    public int Capacity { get; }

    public int InUse => Capacity - _free.Count;

    public Texture2DArray Texture { get; }

    /// <summary>A free layer, or −1 if none is left.</summary>
    public int Take() => _free.TryPop(out var slot) ? slot : -1;

    public void Release(int slot)
    {
        if (slot >= 0)
            _free.Push(slot);
    }

    /// <summary>Writes a chunk's light (from <see cref="Pack"/>) into its layer.</summary>
    public void Upload(int slot, byte[] texels) =>
        Texture.UpdateLayer(Image.CreateFromData(_box, _box * _box, false, Image.Format.Rgba8, texels), slot);

    /// <summary>A light box as the texels of a layer (worker threads).</summary>
    public static byte[] Pack(ushort[] light)
    {
        var texels = new byte[light.Length * 4];
        for (var i = 0; i < light.Length; i++)
        {
            var l = light[i];
            texels[i * 4] = (byte)(LightLevels.Sky(l) * 17);
            texels[i * 4 + 1] = (byte)(LightLevels.Red(l) * 17);
            texels[i * 4 + 2] = (byte)(LightLevels.Green(l) * 17);
            texels[i * 4 + 3] = (byte)(LightLevels.Blue(l) * 17);
        }
        return texels;
    }

    public void Dispose() => Texture.Dispose();
}
