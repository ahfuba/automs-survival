using Automs.Core.Content;
using Automs.Core.Ids;

namespace Automs.Core.Physics;

/// <summary>The base game's materials. Tune here: every physical number for a material is in one place.</summary>
/// <remarks>
/// Impact thresholds are set by how far a block can fall and survive. Bodies fall at 1.5 × real
/// gravity, so landing speed is about √(29.4 × blocks fallen): 2 blocks ≈ 7.7 m/s, 3 ≈ 9.4,
/// 5 ≈ 12.1, 6 ≈ 13.3. Dirt survives about 3 blocks, stone 5, logs 6, leaves nothing.
/// </remarks>
public static class PhysicsMaterials
{
    /// <summary>Logs: sturdy, light, burn well, creak long before they snap.</summary>
    public static readonly PhysicsMaterial Wood = new()
    {
        Density = 50f, Friction = 0.8f, Bounce = 0.05f,
        ImpactThreshold = 13.5f, Toughness = 6f, Spread = 0.8f, Sound = BlockSound.Wood,
        Bending = 2000f, Tension = 1500f, // a log beam reaches about 9 out
        Strength = 40f, TorsionResistance = 30f, Brittleness = 0.2f, StressSound = StressSound.WoodCreak,
        Flammability = 0.6f, Ignitability = 0.4f, ThermalConductivity = 0.15f, HeatCapacity = 1.7f, Buoyancy = 1.6f,
    };

    /// <summary>Planks: wood that's been cut and joined, a bit weaker and quicker to burn.</summary>
    public static readonly PhysicsMaterial Planks = Wood with
    {
        Density = 40f, ImpactThreshold = 11.5f, Toughness = 5f,
        Bending = 1200f, Tension = 1000f, // about 7 out, or 4 out with a stone block on the end
        Strength = 25f, TorsionResistance = 15f, Brittleness = 0.3f,
        Flammability = 0.8f, Ignitability = 0.5f, Buoyancy = 1.5f,
    };

    /// <summary>Leaves: nearly weightless, shred at a touch, burn readily.</summary>
    public static readonly PhysicsMaterial Leaves = new()
    {
        Density = 6f, Friction = 1f, Bounce = 0f,
        ImpactThreshold = 1f, Toughness = 0.5f, Spread = 1.5f, Shatters = true, DebrisScale = 1.4f, Sound = BlockSound.Leaves,
        Bending = 30f, Tension = 30f,
        Strength = 0.5f, TorsionResistance = 0.5f, Brittleness = 0f,
        Flammability = 1f, Ignitability = 0.8f, ThermalConductivity = 0.1f, HeatCapacity = 2f, Buoyancy = 3f,
    };

    /// <summary>Stone: heavy and strong, but brittle: it grinds only just before it cracks.</summary>
    public static readonly PhysicsMaterial Stone = new()
    {
        Density = 150f, Friction = 0.9f, Bounce = 0.02f,
        ImpactThreshold = 12.5f, Toughness = 4f, Spread = 1.2f, DebrisScale = 1.2f, Sound = BlockSound.Stone,
        Bending = 1400f, Tension = 500f, // about 4 out; poor at holding things hung under it
        Strength = 30f, TorsionResistance = 20f, Brittleness = 0.9f, StressSound = StressSound.StoneGrind,
        ThermalConductivity = 2.5f, HeatCapacity = 0.8f, Buoyancy = 0.4f,
    };

    /// <summary>Dirt: soft and crumbly; holds together only loosely.</summary>
    public static readonly PhysicsMaterial Dirt = new()
    {
        Density = 90f, Friction = 1f, Bounce = 0f,
        ImpactThreshold = 9.5f, Toughness = 3f, Spread = 1.2f, Sound = BlockSound.Dirt,
        Bending = 200f, Tension = 150f, // about 2 out
        Strength = 4f, TorsionResistance = 3f, Brittleness = 0.5f,
        ThermalConductivity = 0.8f, HeatCapacity = 0.9f, Buoyancy = 0.6f,
    };

    /// <summary>Sand: barely holds together at all.</summary>
    public static readonly PhysicsMaterial Sand = Dirt with
    {
        ImpactThreshold = 8f, Toughness = 2f, Friction = 0.9f, Sound = BlockSound.Sand,
        Bending = 20f, Tension = 20f,
        Strength = 1f, TorsionResistance = 1f, Brittleness = 0.8f,
        ThermalConductivity = 0.3f, HeatCapacity = 0.8f, Buoyancy = 0.5f,
    };

    /// <summary>Bedrock: never breaks.</summary>
    /// <summary>Glass: about as heavy as stone, but brittle: a hard knock shatters it, and the cracks run.</summary>
    public static readonly PhysicsMaterial Glass = new()
    {
        Density = 100f, Friction = 0.4f, Bounce = 0.05f,
        ImpactThreshold = 2.5f, Toughness = 0.5f, Spread = 1.5f, Shatters = true, DebrisScale = 0.6f, Sound = BlockSound.Stone,
        Bending = 300f, Tension = 150f, // about 2 out; hangs little
        Strength = 4f, TorsionResistance = 3f, Brittleness = 1f,
        ThermalConductivity = 1f, HeatCapacity = 0.8f, Buoyancy = 0.4f,
    };

    public static readonly PhysicsMaterial Bedrock = Stone with
    {
        Density = 1000f, Toughness = float.PositiveInfinity, Bending = float.PositiveInfinity, Tension = float.PositiveInfinity,
        Strength = float.PositiveInfinity, TorsionResistance = float.PositiveInfinity, StressSound = StressSound.None,
    };

    public static readonly ResourceId WoodId = ResourceId.Base("wood");
    public static readonly ResourceId PlanksId = ResourceId.Base("planks");
    public static readonly ResourceId LeavesId = ResourceId.Base("leaves");
    public static readonly ResourceId StoneId = ResourceId.Base("stone");
    public static readonly ResourceId DirtId = ResourceId.Base("dirt");
    public static readonly ResourceId SandId = ResourceId.Base("sand");
    public static readonly ResourceId BedrockId = ResourceId.Base("bedrock");
    public static readonly ResourceId GlassId = ResourceId.Base("glass");

    public static void Register(GameContent content)
    {
        var materials = content.Materials;
        materials.Register(WoodId, Wood);
        materials.Register(PlanksId, Planks);
        materials.Register(LeavesId, Leaves);
        materials.Register(StoneId, Stone);
        materials.Register(DirtId, Dirt);
        materials.Register(SandId, Sand);
        materials.Register(BedrockId, Bedrock);
        materials.Register(GlassId, Glass);
    }
}
