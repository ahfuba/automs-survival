using Automs.Core.Content;
using Automs.Core.Fluids;
using Automs.Core.Ids;
using Automs.Core.World;

namespace Automs.Core.Saving;

/// <summary>
/// Turns a chunk into bytes for saving and sending, and back. Blocks are stored by <em>name</em>
/// through a small per-chunk palette, never by runtime number, so adding, removing or reordering
/// content (including mods) never scrambles a saved world.
/// </summary>
/// <remarks>
/// Layout (version 5, 1 m blocks with branch shapes): version byte; palette count and names; flags; then
/// the cells as runs (run count, then per run a length and a palette index), or nothing more for
/// a chunk that is one block all through; then, if any, the worked flags as runs of alternating
/// false/true lengths, the rotations as runs of (length, rotation), and the shapes (branch
/// thickness, see <see cref="Branches"/>) as runs of (length, shape). Version 7 stores fluid state (6 stored amounts):
/// a palette of fluid names, then runs of (length, fluid, amount). Terrain is mostly long runs,
/// so a chunk is usually a few hundred bytes. Version 5 (no fluids) is still read; older
/// versions (other grids) are not.
/// </remarks>
public static class ChunkCodec
{
    public const byte Version = 7;
    private const byte AmountFluidsVersion = 6;
    private const byte NoFluidsVersion = 5;

    private const byte HasCells = 1;
    private const byte HasWorked = 2;
    private const byte HasRotations = 4;
    private const byte HasShapes = 8;
    private const byte HasFluids = 16;

    public static byte[] Encode(Chunk chunk, GameContent content)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Version);

        var cells = chunk.Cells;
        var worked = chunk.WorkedFlags is { } w && Array.Exists(w, b => b) ? w : null;
        var rotations = chunk.Rotations is { } r && Array.Exists(r, b => b != 0) ? r : null;
        var shapes = chunk.Shapes is { } ph && Array.Exists(ph, b => b != 0) ? ph : null;
        var fluids = chunk.Fluids is { } fl && Array.Exists(fl, f => f != 0) ? fl : null;

        // Palette: each distinct runtime ID once, written by name.
        var paletteIndex = new Dictionary<ushort, ushort>();
        var palette = new List<ushort>();
        void Add(ushort id)
        {
            if (paletteIndex.TryAdd(id, (ushort)palette.Count))
                palette.Add(id);
        }
        if (cells is not null)
            foreach (var id in cells)
                Add(id);
        else
            Add(chunk.Uniform ?? GameContent.Air);
        writer.Write((ushort)palette.Count);
        foreach (var id in palette)
            writer.Write(content.Blocks.Get(id).Id.ToString());

        writer.Write((byte)((cells is not null ? HasCells : 0) | (worked is not null ? HasWorked : 0) | (rotations is not null ? HasRotations : 0) | (shapes is not null ? HasShapes : 0) | (fluids is not null ? HasFluids : 0)));

        if (cells is not null)
        {
            var runs = Runs(cells.Length, i => paletteIndex[cells[i]]);
            writer.Write7BitEncodedInt(runs.Count);
            foreach (var (length, value) in runs)
            {
                writer.Write7BitEncodedInt(length);
                writer.Write7BitEncodedInt(value);
            }
        }
        if (worked is not null)
        {
            // Alternating run lengths, starting with "not worked".
            var runs = Runs(worked.Length, i => worked[i] ? 1 : 0);
            var lengths = new List<int>();
            var expect = 0;
            foreach (var (length, value) in runs)
            {
                if (value != expect)
                    lengths.Add(0);
                lengths.Add(length);
                expect = 1 - value;
            }
            writer.Write7BitEncodedInt(lengths.Count);
            foreach (var length in lengths)
                writer.Write7BitEncodedInt(length);
        }
        if (rotations is not null)
            WriteByteRuns(writer, rotations);
        if (shapes is not null)
            WriteByteRuns(writer, shapes);
        if (fluids is not null)
        {
            // Fluids by name too: type numbers follow registration order.
            var types = fluids.Select(f => new Fluid(f).Type).Where(t => t != 0).Distinct().ToList();
            writer.Write((byte)types.Count);
            foreach (var type in types)
                writer.Write(content.Fluids.Get(type - 1).Id.ToString());
            var runs = Runs(fluids.Length, i => fluids[i]);
            writer.Write7BitEncodedInt(runs.Count);
            foreach (var (length, value) in runs)
            {
                var fluid = new Fluid((ushort)value);
                writer.Write7BitEncodedInt(length);
                writer.Write((byte)(fluid.IsEmpty ? 0 : types.IndexOf(fluid.Type) + 1));
                writer.Write((ushort)fluid.State);
            }
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static void WriteByteRuns(BinaryWriter writer, byte[] values)
    {
        var runs = Runs(values.Length, i => values[i]);
        writer.Write7BitEncodedInt(runs.Count);
        foreach (var (length, value) in runs)
        {
            writer.Write7BitEncodedInt(length);
            writer.Write((byte)value);
        }
    }

    private static byte[] ReadByteRuns(BinaryReader reader, int volume, ChunkPos pos, string what)
    {
        var values = new byte[volume];
        var runs = reader.Read7BitEncodedInt();
        var at = 0;
        for (var r = 0; r < runs; r++)
        {
            var length = reader.Read7BitEncodedInt();
            var value = reader.ReadByte();
            if (length < 0 || at + length > volume)
                throw new InvalidDataException($"Chunk {pos} has bad {what} runs.");
            Array.Fill(values, value, at, length);
            at += length;
        }
        return values;
    }

    private static List<(int Length, int Value)> Runs(int count, Func<int, int> valueAt)
    {
        var runs = new List<(int, int)>();
        var i = 0;
        while (i < count)
        {
            var value = valueAt(i);
            var start = i;
            while (i < count && valueAt(i) == value)
                i++;
            runs.Add((i - start, value));
        }
        return runs;
    }

    /// <summary>
    /// Reads a chunk. Blocks whose names are no longer registered (for example from a removed mod)
    /// become air, and are counted in <paramref name="missingBlocks"/>.
    /// </summary>
    public static Chunk Decode(byte[] data, ChunkPos pos, int size, GameContent content, out int missingBlocks)
    {
        using var reader = new BinaryReader(new MemoryStream(data));
        var version = reader.ReadByte();
        if (version != Version && version != AmountFluidsVersion && version != NoFluidsVersion)
            throw new InvalidDataException($"Chunk {pos} has save format {version}; this build reads {Version}.");

        var paletteCount = reader.ReadUInt16();
        if (paletteCount == 0)
            throw new InvalidDataException($"Chunk {pos} has an empty palette.");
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
        ushort uniform = palette[0];
        if ((flags & HasCells) != 0)
        {
            cells = new ushort[volume];
            var at = 0;
            var runs = reader.Read7BitEncodedInt();
            for (var r = 0; r < runs; r++)
            {
                var length = reader.Read7BitEncodedInt();
                var index = reader.Read7BitEncodedInt();
                if (index >= paletteCount || length < 0 || at + length > volume)
                    throw new InvalidDataException($"Chunk {pos} has bad cell runs.");
                Array.Fill(cells, palette[index], at, length);
                if (paletteMissing[index])
                    missingBlocks += length;
                at += length;
            }
            if (at != volume)
                throw new InvalidDataException($"Chunk {pos} has {at} cells, expected {volume}.");
        }
        else if (paletteMissing[0])
        {
            missingBlocks = volume;
        }

        bool[]? worked = null;
        if ((flags & HasWorked) != 0)
        {
            worked = new bool[volume];
            var count = reader.Read7BitEncodedInt();
            var at = 0;
            for (var r = 0; r < count; r++)
            {
                var length = reader.Read7BitEncodedInt();
                if (length < 0 || at + length > volume)
                    throw new InvalidDataException($"Chunk {pos} has bad worked runs.");
                if (r % 2 == 1)
                    Array.Fill(worked, true, at, length);
                at += length;
            }
        }

        var rotations = (flags & HasRotations) != 0 ? ReadByteRuns(reader, volume, pos, "rotation") : null;
        var shapes = (flags & HasShapes) != 0 ? ReadByteRuns(reader, volume, pos, "shape") : null;

        ushort[]? fluids = null;
        if ((flags & HasFluids) != 0)
        {
            // Fluids whose names are no longer registered dry up.
            var count = reader.ReadByte();
            var types = new byte[count + 1];
            for (var i = 1; i <= count; i++)
                types[i] = ResourceId.TryParse(reader.ReadString(), out var id) && content.Fluids.TryGet(id, out var entry) ? (byte)(entry.RuntimeId + 1) : (byte)0;
            fluids = new ushort[volume];
            var runs = reader.Read7BitEncodedInt();
            var at = 0;
            for (var r = 0; r < runs; r++)
            {
                var length = reader.Read7BitEncodedInt();
                var type = reader.ReadByte();
                var amount = reader.ReadUInt16();
                if (length < 0 || at + length > volume || type > count)
                    throw new InvalidDataException($"Chunk {pos} has bad fluid runs.");
                // Version 6 kept amounts: full cells were lakes and seas, the rest flowing.
                var fluid = version == AmountFluidsVersion
                    ? amount >= Fluid.Full * 9 / 10 ? Fluid.Source(types[type], natural: true) : Fluid.Of(types[type], amount)
                    : Fluid.FromState(types[type], amount);
                Array.Fill(fluids, fluid.Packed, at, length);
                at += length;
            }
        }

        if (cells is null && (worked is not null || rotations is not null || shapes is not null))
        {
            cells = new ushort[volume];
            Array.Fill(cells, uniform);
        }
        return Chunk.FromSave(pos, size, cells, worked, rotations, uniform, shapes, fluids);
    }
}
