using Automs.Core.Content;
using Automs.Core.Ids;
using Automs.Core.World;

namespace Automs.Core.Saving;

/// <summary>
/// Turns a chunk into bytes for saving and back. Blocks are stored by <em>name</em> through a
/// small per-chunk palette, never by runtime number, so adding, removing or reordering content
/// (including mods) never scrambles a saved world.
/// </summary>
/// <remarks>
/// Layout (version 2): version byte; palette count and names; flags; one cell index per block
/// (a byte if the palette has ≤ 256 entries, otherwise two); then the worked flags as bits; then
/// one rotation byte per cell, if any block is turned. Version 1 (no rotations) still reads.
/// </remarks>
public static class ChunkCodec
{
    public const byte Version = 2;

    private const byte HasCells = 1;
    private const byte HasWorked = 2;
    private const byte HasRotations = 4;

    public static byte[] Encode(Chunk chunk, GameContent content)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Version);

        var cells = chunk.Cells;
        var worked = chunk.WorkedFlags;
        var rotations = chunk.Rotations is { } r && Array.Exists(r, b => b != 0) ? r : null;

        // Palette: each distinct runtime ID once, written by name.
        var paletteIndex = new Dictionary<ushort, ushort>();
        var palette = new List<ushort>();
        if (cells is not null)
        {
            foreach (var id in cells)
            {
                if (paletteIndex.ContainsKey(id))
                    continue;
                paletteIndex[id] = (ushort)palette.Count;
                palette.Add(id);
            }
        }
        writer.Write((ushort)palette.Count);
        foreach (var id in palette)
            writer.Write(content.Blocks.Get(id).Id.ToString());

        writer.Write((byte)((cells is not null ? HasCells : 0) | (worked is not null ? HasWorked : 0) | (rotations is not null ? HasRotations : 0)));

        if (cells is not null)
        {
            var wide = palette.Count > 256;
            foreach (var id in cells)
            {
                if (wide)
                    writer.Write(paletteIndex[id]);
                else
                    writer.Write((byte)paletteIndex[id]);
            }
        }

        if (worked is not null)
        {
            var bits = new byte[(worked.Length + 7) / 8];
            for (var i = 0; i < worked.Length; i++)
                if (worked[i])
                    bits[i >> 3] |= (byte)(1 << (i & 7));
            writer.Write(bits);
        }

        if (rotations is not null)
            writer.Write(rotations);

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>
    /// Reads a chunk. Blocks whose names are no longer registered (for example from a removed mod)
    /// become air, and are counted in <paramref name="missingBlocks"/>.
    /// </summary>
    public static Chunk Decode(byte[] data, ChunkPos pos, int size, GameContent content, out int missingBlocks)
    {
        using var reader = new BinaryReader(new MemoryStream(data));
        var version = reader.ReadByte();
        if (version is not (1 or Version))
            throw new InvalidDataException($"Chunk {pos} has save format {version}; this build reads 1 to {Version}.");

        var paletteCount = reader.ReadUInt16();
        var palette = new ushort[paletteCount];
        var paletteMissing = new bool[paletteCount];
        for (var i = 0; i < paletteCount; i++)
        {
            var name = reader.ReadString();
            if (ResourceId.TryParse(name, out var id) && content.Blocks.TryGet(id, out var entry))
            {
                palette[i] = (ushort)entry.RuntimeId;
            }
            else
            {
                palette[i] = GameContent.Air;
                paletteMissing[i] = true;
            }
        }

        var flags = reader.ReadByte();
        var volume = size * size * size;
        missingBlocks = 0;

        ushort[]? cells = null;
        if ((flags & HasCells) != 0)
        {
            cells = new ushort[volume];
            var wide = paletteCount > 256;
            for (var i = 0; i < volume; i++)
            {
                int index = wide ? reader.ReadUInt16() : reader.ReadByte();
                if (index >= paletteCount)
                    throw new InvalidDataException($"Chunk {pos} has a bad palette index.");
                cells[i] = palette[index];
                if (paletteMissing[index])
                    missingBlocks++;
            }
        }

        bool[]? worked = null;
        if ((flags & HasWorked) != 0)
        {
            var bits = reader.ReadBytes((volume + 7) / 8);
            worked = new bool[volume];
            for (var i = 0; i < volume; i++)
                worked[i] = (bits[i >> 3] & (1 << (i & 7))) != 0;
        }

        byte[]? rotations = null;
        if ((flags & HasRotations) != 0)
        {
            rotations = reader.ReadBytes(volume);
            if (rotations.Length != volume)
                throw new InvalidDataException($"Chunk {pos} ends early.");
        }

        return Chunk.FromSave(pos, size, cells, worked, rotations);
    }
}
