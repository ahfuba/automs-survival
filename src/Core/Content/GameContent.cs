using Automs.Core.Ids;
using Automs.Core.Registries;
using Automs.Core.Tags;

namespace Automs.Core.Content;

/// <summary>
/// All registered content for a running game. Built once at startup, then frozen.
/// Block runtime IDs are <see cref="ushort"/> so a chunk cell takes two bytes.
/// </summary>
public sealed class GameContent
{
    private bool[] _solid = [];
    private float[] _smoothness = [];
    private float[] _jaggedness = [];
    private BlockType[] _blocks = [];

    public GameContent()
    {
        Blocks = new Registry<BlockType>(ResourceId.Base("block"));
        BlockTags = new TagSet<BlockType>(Blocks);
    }

    public Registry<BlockType> Blocks { get; }
    public TagSet<BlockType> BlockTags { get; }

    /// <summary>Air is always runtime ID 0, so a zero-filled chunk is empty.</summary>
    public const ushort Air = 0;

    public static GameContent CreateBase()
    {
        var content = new GameContent();
        BaseBlocks.Register(content);
        content.Freeze();
        return content;
    }

    public void Freeze()
    {
        Blocks.Freeze();
        var errors = BlockTags.Bind();
        if (errors.Count > 0)
            throw new InvalidOperationException("Tag errors:\n" + string.Join("\n", errors));
        if (Blocks.Count > ushort.MaxValue)
            throw new InvalidOperationException("Too many block types.");
        if (Blocks.Count == 0 || Blocks.Get(Air).Id != BaseBlocks.AirId)
            throw new InvalidOperationException("base:air must be the first registered block.");

        _blocks = Blocks.Select(e => e.Value).ToArray();
        _solid = _blocks.Select(b => b.IsSolid).ToArray();
        _smoothness = _blocks.Select(b => Math.Clamp(b.Smoothness, 0f, 1f)).ToArray();
        _jaggedness = _blocks.Select(b => Math.Clamp(b.Jaggedness, 0f, 1f)).ToArray();
    }

    public ushort BlockId(ResourceId id) => (ushort)Blocks.Get(id).RuntimeId;

    public BlockType Block(ushort runtimeId) => _blocks[runtimeId];

    public bool IsSolid(ushort runtimeId) => _solid[runtimeId];

    /// <summary>A lookup table from runtime ID to solidity, for tight loops on worker threads.</summary>
    public ReadOnlySpan<bool> SolidTable => _solid;

    public ReadOnlySpan<float> SmoothnessTable => _smoothness;
    public ReadOnlySpan<float> JaggednessTable => _jaggedness;
}
