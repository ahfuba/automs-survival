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
    public static readonly ResourceId SnowId = ResourceId.Base("snow");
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
    public static readonly ResourceId GlassId = ResourceId.Base("glass");
    public static readonly ResourceId LampId = ResourceId.Base("lamp");
    public static readonly ResourceId RedLampId = ResourceId.Base("red_lamp");
    public static readonly ResourceId GreenLampId = ResourceId.Base("green_lamp");
    public static readonly ResourceId BlueLampId = ResourceId.Base("blue_lamp");

    // Kinds of rock, in the stone layer and on the surface.
    public static readonly ResourceId GraniteId = ResourceId.Base("granite");
    public static readonly ResourceId LimestoneId = ResourceId.Base("limestone");
    public static readonly ResourceId BasaltId = ResourceId.Base("basalt");
    public static readonly ResourceId MarbleId = ResourceId.Base("marble");
    public static readonly ResourceId SandstoneId = ResourceId.Base("sandstone");
    public static readonly ResourceId GravelId = ResourceId.Base("gravel");
    public static readonly ResourceId ClayId = ResourceId.Base("clay");

    // Cave formations and minerals.
    public static readonly ResourceId CalciteId = ResourceId.Base("calcite");
    public static readonly ResourceId FlowstoneId = ResourceId.Base("flowstone");
    public static readonly ResourceId DripstoneId = ResourceId.Base("dripstone");
    public static readonly ResourceId QuartzCrystalId = ResourceId.Base("quartz_crystal");

    // Ores.
    public static readonly ResourceId CoalOreId = ResourceId.Base("coal_ore");
    public static readonly ResourceId CopperOreId = ResourceId.Base("copper_ore");
    public static readonly ResourceId ZincOreId = ResourceId.Base("zinc_ore");
    public static readonly ResourceId IronOreId = ResourceId.Base("iron_ore");
    public static readonly ResourceId GoldOreId = ResourceId.Base("gold_ore");
    public static readonly ResourceId SulfurOreId = ResourceId.Base("sulfur_ore");
    public static readonly ResourceId LiftCrystalOreId = ResourceId.Base("lift_crystal_ore");

    public static readonly TagKey MineableShovel = TagKey.Parse("#base:mineable/shovel");
    public static readonly TagKey MineablePickaxe = TagKey.Parse("#base:mineable/pickaxe");
    public static readonly TagKey MineableAxe = TagKey.Parse("#base:mineable/axe");
    public static readonly TagKey Logs = TagKey.Parse("#base:logs");
    public static readonly TagKey Leaves = TagKey.Parse("#base:leaves");
    public static readonly TagKey Planks = TagKey.Parse("#base:planks");
    public static readonly TagKey Ores = TagKey.Parse("#base:ores");
    public static readonly TagKey Rocks = TagKey.Parse("#base:rocks");

    /// <summary>Blocks that open the 3×3 crafting grid when used.</summary>
    public static readonly TagKey Workbenches = TagKey.Parse("#base:workbenches");

    public static void Register(GameContent content)
    {
        var blocks = content.Blocks;
        blocks.Register(AirId, new BlockType { IsSolid = false, Hardness = 0 }); // must stay first
        blocks.Register(GrassId, new BlockType { Material = PhysicsMaterials.Dirt, SoundOverride = BlockSound.Grass, RandomTextureOrientation = true, Hardness = 0.6f, Drops = DirtId, Textures = new(Bottom: "dirt"), Color = (0.30f, 0.50f, 0.18f) });
        blocks.Register(DirtId, new BlockType { Material = PhysicsMaterials.Dirt, RandomTextureOrientation = true, Hardness = 0.5f, Color = (0.42f, 0.29f, 0.18f) });
        blocks.Register(SandId, new BlockType { Material = PhysicsMaterials.Sand, Falls = true, RandomTextureOrientation = true, Hardness = 0.5f, Color = (0.80f, 0.72f, 0.48f) });
        blocks.Register(StoneId, new BlockType { Material = PhysicsMaterials.Stone, Drops = CobblestoneId, Hardness = 1.5f, Color = (0.46f, 0.46f, 0.48f) });
        blocks.Register(DeepslateId, new BlockType { Material = PhysicsMaterials.Stone, RandomTextureOrientation = true, Hardness = 3f, Color = (0.24f, 0.24f, 0.28f) });
        // Trees: logs that grow as tapering branches (see Branches) and leaf cubes (see-through where
        // the leaf texture is transparent). Leaves are quick to clear, drop nothing yet, and shatter
        // when a felled tree lands; wood survives the fall.
        blocks.Register(OakLogId, new BlockType { Branches = true, Rotation = BlockRotation.Axis, Material = PhysicsMaterials.Wood, RandomTextureOrientation = true, Hardness = 2f, Textures = new(Side: "oak_log_bark"), Color = (0.36f, 0.26f, 0.16f) });
        blocks.Register(OakLeavesId, new BlockType { Cutout = true, Material = PhysicsMaterials.Leaves, RandomTextureOrientation = true, Hardness = 0.04f, DropsItem = false, Color = (0.22f, 0.42f, 0.14f) });
        blocks.Register(PineLogId, new BlockType { Branches = true, Rotation = BlockRotation.Axis, Material = PhysicsMaterials.Wood, RandomTextureOrientation = true, Hardness = 2f, Textures = new(Side: "pine_log_bark"), Color = (0.28f, 0.20f, 0.14f) });
        blocks.Register(PineLeavesId, new BlockType { Cutout = true, Material = PhysicsMaterials.Leaves, RandomTextureOrientation = true, Hardness = 0.04f, DropsItem = false, Color = (0.12f, 0.29f, 0.17f) });
        // Crafted building blocks.
        blocks.Register(OakPlanksId, new BlockType { Material = PhysicsMaterials.Planks, Hardness = 2f, Color = (0.62f, 0.47f, 0.29f) });
        blocks.Register(PinePlanksId, new BlockType { Material = PhysicsMaterials.Planks, Hardness = 2f, Color = (0.50f, 0.36f, 0.22f) });
        blocks.Register(WorkbenchId, new BlockType { Material = PhysicsMaterials.Planks, Hardness = 2.5f, Color = (0.55f, 0.38f, 0.22f) });
        // What mined stone gives: rough building stone.
        blocks.Register(CobblestoneId, new BlockType { Material = PhysicsMaterials.Stone, Hardness = 2f, Color = (0.50f, 0.50f, 0.50f) });
        // Glass: shatters into nothing when broken, by hand or by a hit.
        blocks.Register(GlassId, new BlockType { Material = PhysicsMaterials.Glass, Hardness = 0.3f, DropsItem = false, Color = (0.72f, 0.86f, 0.92f), LightFilter = (0, 0, 0) });
        // Lamps: warm white, and three colours that mix where their light meets.
        blocks.Register(LampId, new BlockType { Material = PhysicsMaterials.Glass, Hardness = 0.5f, Color = (1.00f, 0.92f, 0.75f), Light = (15, 13, 10) });
        blocks.Register(RedLampId, new BlockType { Material = PhysicsMaterials.Glass, Hardness = 0.5f, Color = (1.00f, 0.25f, 0.20f), Light = (15, 2, 1) });
        blocks.Register(GreenLampId, new BlockType { Material = PhysicsMaterials.Glass, Hardness = 0.5f, Color = (0.30f, 1.00f, 0.35f), Light = (2, 15, 3) });
        blocks.Register(BlueLampId, new BlockType { Material = PhysicsMaterials.Glass, Hardness = 0.5f, Color = (0.30f, 0.45f, 1.00f), Light = (2, 5, 15) });
        // Kinds of rock (see TerrainGenerator for where each forms).
        blocks.Register(GraniteId, new BlockType { Material = PhysicsMaterials.Stone, RandomTextureOrientation = true, Hardness = 1.8f, Color = (0.62f, 0.45f, 0.40f) });
        blocks.Register(LimestoneId, new BlockType { Material = PhysicsMaterials.Stone, RandomTextureOrientation = true, Hardness = 1.2f, Color = (0.74f, 0.71f, 0.60f) });
        blocks.Register(BasaltId, new BlockType { Material = PhysicsMaterials.Stone, Hardness = 2.2f, Color = (0.20f, 0.20f, 0.22f) });
        blocks.Register(MarbleId, new BlockType { Material = PhysicsMaterials.Stone, RandomTextureOrientation = true, Hardness = 1.6f, Color = (0.88f, 0.87f, 0.84f) });
        blocks.Register(SandstoneId, new BlockType { Material = PhysicsMaterials.Stone, Hardness = 0.9f, Color = (0.82f, 0.72f, 0.50f) });
        blocks.Register(GravelId, new BlockType { Material = PhysicsMaterials.Sand, Falls = true, RandomTextureOrientation = true, Hardness = 0.6f, Color = (0.50f, 0.48f, 0.46f) });
        blocks.Register(ClayId, new BlockType { Material = PhysicsMaterials.Dirt, SoundOverride = BlockSound.Dirt, RandomTextureOrientation = true, Hardness = 0.6f, Color = (0.60f, 0.63f, 0.70f) });
        // Cave minerals: calcite lines geodes, flowstone coats limestone cave floors, dripstone
        // hangs and stands as tapering spikes (shaped like branches, see Branches), quartz
        // crystal fills geodes and shatters like glass.
        blocks.Register(CalciteId, new BlockType { Material = PhysicsMaterials.Stone, RandomTextureOrientation = true, Hardness = 0.9f, Color = (0.90f, 0.90f, 0.86f) });
        blocks.Register(FlowstoneId, new BlockType { Material = PhysicsMaterials.Stone, Hardness = 1.0f, Color = (0.78f, 0.66f, 0.50f) });
        blocks.Register(DripstoneId, new BlockType { Branches = true, Material = PhysicsMaterials.Stone, RandomTextureOrientation = true, Hardness = 1.0f, Color = (0.62f, 0.52f, 0.42f) });
        blocks.Register(QuartzCrystalId, new BlockType { Material = PhysicsMaterials.Glass, Hardness = 0.8f, Color = (0.86f, 0.80f, 0.92f), Light = (6, 4, 8) });
        // Ores: speckles of the ore in stone, until they have textures of their own.
        blocks.Register(CoalOreId, Ore(1.8f, (0.08f, 0.08f, 0.09f)));
        blocks.Register(CopperOreId, Ore(2.2f, (0.78f, 0.45f, 0.26f)));
        blocks.Register(ZincOreId, Ore(2.4f, (0.66f, 0.72f, 0.74f)));
        blocks.Register(IronOreId, Ore(2.6f, (0.80f, 0.62f, 0.50f)));
        blocks.Register(GoldOreId, Ore(3f, (0.95f, 0.80f, 0.25f)));
        blocks.Register(SulfurOreId, Ore(2f, (0.90f, 0.86f, 0.30f)));
        blocks.Register(LiftCrystalOreId, Ore(4f, (0.45f, 0.85f, 0.95f)));
        blocks.Register(BedrockId, new BlockType { Material = PhysicsMaterials.Bedrock, RandomTextureOrientation = true, Hardness = -1f, Color = (0.10f, 0.10f, 0.11f) });
        blocks.Register(SnowId, new BlockType { Material = PhysicsMaterials.Dirt, SoundOverride = BlockSound.Sand, RandomTextureOrientation = true, Hardness = 0.3f, Color = (0.92f, 0.94f, 0.97f) });

        content.BlockTags.Define(MineableShovel, [
            TagEntry.Parse("base:grass"), TagEntry.Parse("base:dirt"), TagEntry.Parse("base:sand"),
            TagEntry.Parse("base:gravel"), TagEntry.Parse("base:clay"),
        ]);
        content.BlockTags.Define(Ores, [
            TagEntry.Parse("base:coal_ore"), TagEntry.Parse("base:copper_ore"), TagEntry.Parse("base:zinc_ore"),
            TagEntry.Parse("base:iron_ore"), TagEntry.Parse("base:gold_ore"), TagEntry.Parse("base:sulfur_ore"),
            TagEntry.Parse("base:lift_crystal_ore"),
        ]);
        content.BlockTags.Define(Rocks, [
            TagEntry.Parse("base:stone"), TagEntry.Parse("base:deepslate"), TagEntry.Parse("base:granite"),
            TagEntry.Parse("base:limestone"), TagEntry.Parse("base:basalt"), TagEntry.Parse("base:marble"),
            TagEntry.Parse("base:sandstone"),
        ]);
        content.BlockTags.Define(Logs, [TagEntry.Parse("base:oak_log"), TagEntry.Parse("base:pine_log")]);
        content.BlockTags.Define(Leaves, [TagEntry.Parse("base:oak_leaves"), TagEntry.Parse("base:pine_leaves")]);
        content.BlockTags.Define(Planks, [TagEntry.Parse("base:oak_planks"), TagEntry.Parse("base:pine_planks")]);
        content.BlockTags.Define(Workbenches, [TagEntry.Parse("base:workbench")]);
        content.BlockTags.Define(MineableAxe, [TagEntry.Parse("#base:logs"), TagEntry.Parse("#base:planks"), TagEntry.Parse("base:workbench")]);
        content.BlockTags.Define(MineablePickaxe, [
            TagEntry.Parse("#base:rocks"), TagEntry.Parse("#base:ores"), TagEntry.Parse("base:cobblestone"),
            TagEntry.Parse("base:calcite"), TagEntry.Parse("base:flowstone"), TagEntry.Parse("base:dripstone"),
            TagEntry.Parse("base:quartz_crystal"),
        ]);
    }

    /// <summary>An ore: drawn as speckles of <paramref name="color"/> over stone until it has a texture.</summary>
    private static BlockType Ore(float hardness, (float, float, float) color) =>
        new() { Material = PhysicsMaterials.Stone, Hardness = hardness, Color = color, Speckled = "stone" };
}
