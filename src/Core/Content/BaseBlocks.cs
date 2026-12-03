using Automs.Core.Ids;
using Automs.Core.Tags;

namespace Automs.Core.Content;

/// <summary>The base game's terrain blocks.</summary>
public static class BaseBlocks
{
    public static readonly ResourceId AirId = ResourceId.Base("air");
    public static readonly ResourceId GrassId = ResourceId.Base("grass");
    public static readonly ResourceId DirtId = ResourceId.Base("dirt");
    public static readonly ResourceId SandId = ResourceId.Base("sand");
    public static readonly ResourceId StoneId = ResourceId.Base("stone");
    public static readonly ResourceId DeepslateId = ResourceId.Base("deepslate");
    public static readonly ResourceId BedrockId = ResourceId.Base("bedrock");

    public static readonly TagKey MineableShovel = TagKey.Parse("#base:mineable/shovel");
    public static readonly TagKey MineablePickaxe = TagKey.Parse("#base:mineable/pickaxe");

    public static void Register(GameContent content)
    {
        var blocks = content.Blocks;
        blocks.Register(AirId, new BlockType { IsSolid = false, Hardness = 0 }); // must stay first
        blocks.Register(GrassId, new BlockType { Hardness = 0.6f, Smoothness = 0.9f, Drops = DirtId, Color = (0.30f, 0.50f, 0.18f) });
        blocks.Register(DirtId, new BlockType { Hardness = 0.5f, Smoothness = 0.85f, Jaggedness = 0.1f, Color = (0.42f, 0.29f, 0.18f) });
        blocks.Register(SandId, new BlockType { Hardness = 0.5f, Smoothness = 1f, Color = (0.80f, 0.72f, 0.48f) });
        blocks.Register(StoneId, new BlockType { Hardness = 1.5f, Smoothness = 0.35f, Jaggedness = 0.7f, Color = (0.46f, 0.46f, 0.48f) });
        blocks.Register(DeepslateId, new BlockType { Hardness = 3f, Smoothness = 0.25f, Jaggedness = 0.8f, Color = (0.24f, 0.24f, 0.28f) });
        blocks.Register(BedrockId, new BlockType { Hardness = -1f, Smoothness = 0.15f, Jaggedness = 0.9f, Color = (0.10f, 0.10f, 0.11f) });

        content.BlockTags.Define(MineableShovel, [
            TagEntry.Parse("base:grass"), TagEntry.Parse("base:dirt"), TagEntry.Parse("base:sand"),
        ]);
        content.BlockTags.Define(MineablePickaxe, [
            TagEntry.Parse("base:stone"), TagEntry.Parse("base:deepslate"),
        ]);
    }
}
