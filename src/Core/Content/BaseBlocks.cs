using Automs.Core.Physics;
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
    public static readonly ResourceId OakLogId = ResourceId.Base("oak_log");
    public static readonly ResourceId OakLeavesId = ResourceId.Base("oak_leaves");
    public static readonly ResourceId PineLogId = ResourceId.Base("pine_log");
    public static readonly ResourceId PineLeavesId = ResourceId.Base("pine_leaves");
    public static readonly ResourceId OakPlanksId = ResourceId.Base("oak_planks");
    public static readonly ResourceId PinePlanksId = ResourceId.Base("pine_planks");
    public static readonly ResourceId WorkbenchId = ResourceId.Base("workbench");
    public static readonly ResourceId CobblestoneId = ResourceId.Base("cobblestone");

    public static readonly TagKey MineableShovel = TagKey.Parse("#base:mineable/shovel");
    public static readonly TagKey MineablePickaxe = TagKey.Parse("#base:mineable/pickaxe");
    public static readonly TagKey MineableAxe = TagKey.Parse("#base:mineable/axe");
    public static readonly TagKey Logs = TagKey.Parse("#base:logs");
    public static readonly TagKey Leaves = TagKey.Parse("#base:leaves");
    public static readonly TagKey Planks = TagKey.Parse("#base:planks");

    /// <summary>Blocks that open the 3×3 crafting grid when used.</summary>
    public static readonly TagKey Workbenches = TagKey.Parse("#base:workbenches");

    public static void Register(GameContent content)
    {
        var blocks = content.Blocks;
        blocks.Register(AirId, new BlockType { IsSolid = false, Hardness = 0 }); // must stay first
        blocks.Register(GrassId, new BlockType { Material = PhysicsMaterials.Dirt, SoundOverride = BlockSound.Grass, RandomTextureOrientation = true, Hardness = 0.6f, Smoothness = 0.9f, Drops = DirtId, BlendPriority = 1, Textures = new(Bottom: "dirt"), Color = (0.30f, 0.50f, 0.18f) });
        blocks.Register(DirtId, new BlockType { Material = PhysicsMaterials.Dirt, RandomTextureOrientation = true, Hardness = 0.5f, Smoothness = 0.85f, Jaggedness = 0.1f, BlendPriority = 2, BlendReach = 0.45f, Color = (0.42f, 0.29f, 0.18f) });
        blocks.Register(SandId, new BlockType { Material = PhysicsMaterials.Sand, RandomTextureOrientation = true, Hardness = 0.5f, Smoothness = 1f, BlendPriority = 3, BlendReach = 0.6f, Color = (0.80f, 0.72f, 0.48f) });
        blocks.Register(StoneId, new BlockType { Material = PhysicsMaterials.Stone, Drops = CobblestoneId, Hardness = 1.5f, Smoothness = 0.35f, Jaggedness = 0.7f, Color = (0.46f, 0.46f, 0.48f) });
        blocks.Register(DeepslateId, new BlockType { Material = PhysicsMaterials.Stone, RandomTextureOrientation = true, Hardness = 3f, Smoothness = 0.25f, Jaggedness = 0.8f, Color = (0.24f, 0.24f, 0.28f) });
        // Trees: crisp trunks and leaf cubes (see-through where the leaf texture is transparent). Leaves
        // are quick to clear, drop nothing yet, and shatter when a felled tree lands; trunks survive the fall.
        blocks.Register(OakLogId, new BlockType { MeshGroup = 1, Rotation = BlockRotation.Axis, Material = PhysicsMaterials.Wood, RandomTextureOrientation = true, Hardness = 2f, Textures = new(Side: "oak_log_bark"), Smoothness = 0f, Color = (0.36f, 0.26f, 0.16f) });
        blocks.Register(OakLeavesId, new BlockType { MeshGroup = 1, Cutout = true, Material = PhysicsMaterials.Leaves, RandomTextureOrientation = true, Hardness = 0.2f, Smoothness = 0f, DropsItem = false, Color = (0.22f, 0.42f, 0.14f) });
        blocks.Register(PineLogId, new BlockType { MeshGroup = 1, Rotation = BlockRotation.Axis, Material = PhysicsMaterials.Wood, RandomTextureOrientation = true, Hardness = 2f, Textures = new(Side: "pine_log_bark"), Smoothness = 0f, Color = (0.28f, 0.20f, 0.14f) });
        blocks.Register(PineLeavesId, new BlockType { MeshGroup = 1, Cutout = true, Material = PhysicsMaterials.Leaves, RandomTextureOrientation = true, Hardness = 0.2f, Smoothness = 0f, DropsItem = false, Color = (0.12f, 0.29f, 0.17f) });
        // Crafted building blocks. Placed blocks are always drawn crisp, so their smoothness doesn't matter.
        blocks.Register(OakPlanksId, new BlockType { Material = PhysicsMaterials.Planks, Hardness = 2f, Smoothness = 0f, Color = (0.62f, 0.47f, 0.29f) });
        blocks.Register(PinePlanksId, new BlockType { Material = PhysicsMaterials.Planks, Hardness = 2f, Smoothness = 0f, Color = (0.50f, 0.36f, 0.22f) });
        blocks.Register(WorkbenchId, new BlockType { Material = PhysicsMaterials.Planks, Hardness = 2.5f, Smoothness = 0f, Color = (0.55f, 0.38f, 0.22f) });
        // What mined stone gives: rough building stone.
        blocks.Register(CobblestoneId, new BlockType { Material = PhysicsMaterials.Stone, Hardness = 2f, Smoothness = 0f, Color = (0.50f, 0.50f, 0.50f) });
        blocks.Register(BedrockId, new BlockType { Material = PhysicsMaterials.Bedrock, RandomTextureOrientation = true, Hardness = -1f, Smoothness = 0.15f, Jaggedness = 0.9f, Color = (0.10f, 0.10f, 0.11f) });

        content.BlockTags.Define(MineableShovel, [
            TagEntry.Parse("base:grass"), TagEntry.Parse("base:dirt"), TagEntry.Parse("base:sand"),
        ]);
        content.BlockTags.Define(Logs, [TagEntry.Parse("base:oak_log"), TagEntry.Parse("base:pine_log")]);
        content.BlockTags.Define(Leaves, [TagEntry.Parse("base:oak_leaves"), TagEntry.Parse("base:pine_leaves")]);
        content.BlockTags.Define(Planks, [TagEntry.Parse("base:oak_planks"), TagEntry.Parse("base:pine_planks")]);
        content.BlockTags.Define(Workbenches, [TagEntry.Parse("base:workbench")]);
        content.BlockTags.Define(MineableAxe, [TagEntry.Parse("#base:logs"), TagEntry.Parse("#base:planks"), TagEntry.Parse("base:workbench")]);
        content.BlockTags.Define(MineablePickaxe, [
            TagEntry.Parse("base:stone"), TagEntry.Parse("base:cobblestone"), TagEntry.Parse("base:deepslate"),
        ]);
    }
}
