using Automs.Core.World;

namespace Automs.Core.Saving;

/// <summary>
/// Packs a box of cells (block, worked flag, rotation, shape) for sending one edit to clients: a 1 m
/// break is a block or more, a felled tree hundreds, so cells go as runs, not one message each.
/// Runtime IDs are used as they are: joining checks both sides have the same content.
/// </summary>
public static class RegionCodec
{
    /// <summary>The biggest box sent at once (about 64 m on a side in a thin slab, or 16 m in a cube).</summary>
    public const int MaxVolume = 1 << 18;

    public static long Volume(BlockPos min, BlockPos max) =>
        (long)(max.X - min.X + 1) * (max.Y - min.Y + 1) * (max.Z - min.Z + 1);

    public static byte[] Encode(VoxelWorld world, BlockPos min, BlockPos max)
    {
        var cells = VoxelWorld.Box(min, max).ToList();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WriteRuns(writer, cells.Select(p => (int)world.GetBlock(p)));
        WriteRuns(writer, cells.Select(p => world.IsWorked(p) ? 1 : 0));
        WriteRuns(writer, cells.Select(p => (int)world.GetRotation(p)));
        WriteRuns(writer, cells.Select(p => (int)world.GetShape(p)));
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>
    /// Writes a packed box into the world, raising one <see cref="VoxelWorld.RegionChanged"/>.
    /// Returns the cells that changed, with their old and new blocks.
    /// </summary>
    public static List<(BlockPos Pos, ushort Old, ushort New)> Apply(VoxelWorld world, BlockPos min, BlockPos max, byte[] data)
    {
        var changed = new List<(BlockPos, ushort, ushort)>();
        var volume = Volume(min, max);
        if (volume <= 0 || volume > MaxVolume)
            throw new InvalidDataException($"Region {min}–{max} is too big to apply.");
        using var reader = new BinaryReader(new MemoryStream(data));
        var ids = ReadRuns(reader, (int)volume);
        var worked = ReadRuns(reader, (int)volume);
        var rotations = ReadRuns(reader, (int)volume);
        var shapes = ReadRuns(reader, (int)volume);
        var blocks = world.Content.Blocks.Count;
        var i = 0;
        var touched = new List<BlockPos>();
        foreach (var pos in VoxelWorld.Box(min, max))
        {
            var id = ids[i] < blocks ? (ushort)ids[i] : (ushort)0;
            var old = world.GetBlock(pos);
            if (world.Write(pos, id, worked[i] != 0, (byte)rotations[i], (byte)shapes[i]) || world.IsWorked(pos) != (worked[i] != 0))
            {
                touched.Add(pos);
                if (old != id)
                    changed.Add((pos, old, id));
            }
            i++;
        }
        world.RaiseFor(touched);
        return changed;
    }

    private static void WriteRuns(BinaryWriter writer, IEnumerable<int> values)
    {
        var runs = new List<(int Length, int Value)>();
        foreach (var v in values)
        {
            if (runs.Count > 0 && runs[^1].Value == v)
                runs[^1] = (runs[^1].Length + 1, v);
            else
                runs.Add((1, v));
        }
        writer.Write7BitEncodedInt(runs.Count);
        foreach (var (length, value) in runs)
        {
            writer.Write7BitEncodedInt(length);
            writer.Write7BitEncodedInt(value);
        }
    }

    private static int[] ReadRuns(BinaryReader reader, int volume)
    {
        var values = new int[volume];
        var count = reader.Read7BitEncodedInt();
        var at = 0;
        for (var r = 0; r < count; r++)
        {
            var length = reader.Read7BitEncodedInt();
            var value = reader.Read7BitEncodedInt();
            if (length < 0 || at + length > volume)
                throw new InvalidDataException("Bad region runs.");
            Array.Fill(values, value, at, length);
            at += length;
        }
        if (at != volume)
            throw new InvalidDataException($"Region has {at} cells, expected {volume}.");
        return values;
    }

}
