using System.Globalization;
using System.Text;
using System.Text.Json;
using Automs.Core.Content;
using Automs.Core.Ids;

namespace Automs.Core.World.Generation;

/// <summary>
/// One block of a <see cref="TreeDesign"/>, relative to the trunk base, and how it's turned
/// (<see cref="BlockRotations"/>: a branch is a log lying sideways).
/// </summary>
public readonly record struct TreeDesignBlock(int X, int Y, int Z, ResourceId Block, byte Rotation = 0);

/// <summary>
/// A tree shape someone built in the game and saved. The world grows these instead of the
/// built-in shapes (see <see cref="TreeGenerator"/>), randomly turned and mirrored.
/// </summary>
/// <remarks>
/// <para>Blocks are relative to the trunk base: (0, 0, 0) is the bottom log, which stands on the
/// ground. Blocks below it are ignored (trees never dig into the ground).</para>
/// <para><see cref="Grows"/> says where: <c>oak</c> in the lowlands, <c>pine</c> higher up.</para>
/// <para>A fourth number is the block's rotation, when it's turned (for logs: 1 lies east–west, 2 north–south).</para>
/// <para>Saved as small JSON files, one per design, that can also be edited by hand:</para>
/// <code>
/// {
///   "grows": "oak",
///   "blocks": {
///     "base:oak_log": [[0,0,0], [0,1,0], [0,2,0], [1,2,0,1]],
///     "base:oak_leaves": [[-1,3,0], [1,3,0], [0,4,0]]
///   }
/// }
/// </code>
/// </remarks>
public sealed record TreeDesign(string Name, string Grows, IReadOnlyList<TreeDesignBlock> Blocks)
{
    public const string Oak = "oak";
    public const string Pine = "pine";

    /// <summary>The most blocks a design may have, and how far from where you aimed it may reach.</summary>
    public const int MaxBlocks = 4096;
    public const int MaxReach = 24;

    /// <summary>
    /// Captures the tree at <paramref name="start"/>: every log and leaf block connected to it
    /// (diagonals count), within <see cref="MaxReach"/>. Returns null with a reason if there's no
    /// tree there or it's too big.
    /// </summary>
    public static TreeDesign? Capture(VoxelWorld world, BlockPos start, out string? problem)
    {
        var content = world.Content;
        var tree = new bool[content.Blocks.Count];
        var logs = new bool[content.Blocks.Count];
        foreach (var entry in content.BlockTags.Get(BaseBlocks.Logs))
            tree[entry.RuntimeId] = logs[entry.RuntimeId] = true;
        foreach (var entry in content.BlockTags.Get(BaseBlocks.Leaves))
            tree[entry.RuntimeId] = true;

        problem = null;
        if (!tree[world.GetBlock(start)])
        {
            problem = "Aim at a log or leaves of the tree.";
            return null;
        }

        var found = new Dictionary<BlockPos, ushort>();
        var queue = new Queue<BlockPos>();
        found[start] = world.GetBlock(start);
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var pos = queue.Dequeue();
            for (var dz = -1; dz <= 1; dz++)
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var next = new BlockPos(pos.X + dx, pos.Y + dy, pos.Z + dz);
                if (found.ContainsKey(next))
                    continue;
                var id = world.GetBlock(next);
                if (!tree[id])
                    continue;
                if (Math.Abs(next.X - start.X) > MaxReach || Math.Abs(next.Y - start.Y) > MaxReach || Math.Abs(next.Z - start.Z) > MaxReach
                    || found.Count >= MaxBlocks)
                {
                    problem = $"That tree is too big (more than {MaxBlocks} blocks, or wider than {MaxReach} blocks from where you aimed). Is it touching another tree?";
                    return null;
                }
                found[next] = id;
                queue.Enqueue(next);
            }
        }

        // The trunk base: the lowest log, the most central one if there are several.
        var trunk = found.Where(f => logs[f.Value]).Select(f => f.Key).ToList();
        if (trunk.Count == 0)
        {
            problem = "That has no logs. A tree needs a trunk.";
            return null;
        }
        var lowest = trunk.Min(p => p.Y);
        var bottom = trunk.Where(p => p.Y == lowest).ToList();
        double cx = bottom.Average(p => p.X), cz = bottom.Average(p => p.Z);
        var anchor = bottom.MinBy(p => (p.X - cx) * (p.X - cx) + (p.Z - cz) * (p.Z - cz));

        // Where it grows: by its most common log.
        var mainLog = found.Values.Where(id => logs[id]).GroupBy(id => id).MaxBy(g => g.Count())!.Key;
        var grows = content.Blocks.Get(mainLog).Id == BaseBlocks.PineLogId ? Pine : Oak;

        var blocks = found
            .Select(f => new TreeDesignBlock(f.Key.X - anchor.X, f.Key.Y - anchor.Y, f.Key.Z - anchor.Z, content.Blocks.Get(f.Value).Id, world.GetRotation(f.Key)))
            .OrderBy(b => b.Block.ToString()).ThenBy(b => b.Y).ThenBy(b => b.Z).ThenBy(b => b.X)
            .ToList();
        return new TreeDesign("", grows, blocks);
    }

    /// <summary>The design as JSON: one line per block type, so it stays readable and diffable.</summary>
    public string ToJson()
    {
        var text = new StringBuilder();
        text.Append("{\n  \"grows\": ").Append(JsonSerializer.Serialize(Grows)).Append(",\n  \"blocks\": {\n");
        var groups = Blocks.GroupBy(b => b.Block.ToString()).OrderBy(g => g.Key).ToList();
        for (var i = 0; i < groups.Count; i++)
        {
            text.Append("    ").Append(JsonSerializer.Serialize(groups[i].Key)).Append(": [");
            text.AppendJoin(", ", groups[i].Select(b => b.Rotation == 0
                ? string.Create(CultureInfo.InvariantCulture, $"[{b.X},{b.Y},{b.Z}]")
                : string.Create(CultureInfo.InvariantCulture, $"[{b.X},{b.Y},{b.Z},{b.Rotation}]")));
            text.Append(i < groups.Count - 1 ? "],\n" : "]\n");
        }
        text.Append("  }\n}\n");
        return text.ToString();
    }

    /// <summary>
    /// A short code that differs whenever the designs (or their order) differ: players in one game
    /// need the same designs, because each grows untouched trees itself.
    /// </summary>
    public static string Fingerprint(IEnumerable<TreeDesign> designs)
    {
        var all = string.Concat(designs.Select(d => d.ToJson()));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(all)))[..12];
    }

    /// <summary>Reads a design saved by <see cref="ToJson"/> (or written by hand).</summary>
    /// <exception cref="FormatException">The text isn't a valid design.</exception>
    public static TreeDesign Parse(string name, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = document.RootElement;
            var grows = root.TryGetProperty("grows", out var g) ? g.GetString() ?? Oak : Oak;
            if (grows is not (Oak or Pine))
                throw new FormatException($"\"grows\" must be \"{Oak}\" or \"{Pine}\", not \"{grows}\".");
            var blocks = new List<TreeDesignBlock>();
            foreach (var group in root.GetProperty("blocks").EnumerateObject())
            {
                var id = ResourceId.Parse(group.Name);
                foreach (var p in group.Value.EnumerateArray())
                {
                    if (p.GetArrayLength() is not (3 or 4))
                        throw new FormatException($"Each position of {group.Name} needs three numbers, [x, y, z], or four with a rotation.");
                    var rotation = p.GetArrayLength() == 4 ? p[3].GetInt32() : 0;
                    if (rotation is < 0 or > 255)
                        throw new FormatException($"A rotation of {group.Name} is out of range: {rotation}.");
                    blocks.Add(new TreeDesignBlock(p[0].GetInt32(), p[1].GetInt32(), p[2].GetInt32(), id, (byte)rotation));
                }
            }
            return new TreeDesign(name, grows, blocks);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FormatException(e.Message, e);
        }
    }
}
