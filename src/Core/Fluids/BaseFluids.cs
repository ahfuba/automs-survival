using Automs.Core.Content;
using Automs.Core.Ids;

namespace Automs.Core.Fluids;

/// <summary>The base game's fluids.</summary>
public static class BaseFluids
{
    public static readonly ResourceId WaterId = ResourceId.Base("water");
    public static readonly ResourceId LavaId = ResourceId.Base("lava");
    public static readonly ResourceId OilId = ResourceId.Base("crude_oil");
    public static readonly ResourceId HotWaterId = ResourceId.Base("hot_spring_water");
    public static readonly ResourceId MudId = ResourceId.Base("mud");
    public static readonly ResourceId BrineId = ResourceId.Base("brine");

    public static void Register(GameContent content)
    {
        content.Fluids.Register(WaterId, new FluidType
        {
            FlowEvery = 4, Reach = 7, Drag = 0.55f, Swim = 1f,
            Color = (0.16f, 0.38f, 0.66f), Opacity = 0.55f,
        });
        // Lava: slow, thick, glowing. Where it meets water it sets: basalt where it was deep,
        // cobblestone where it was a thin flow.
        content.Fluids.Register(LavaId, new FluidType
        {
            Density = 2.6f,
            FlowEvery = 20, Reach = 3, Drag = 0.9f, Swim = 0.15f,
            Color = (0.95f, 0.42f, 0.08f), Opacity = 1f, Glows = true,
            Reacts = (WaterId, BaseBlocks.BasaltId, BaseBlocks.CobblestoneId),
        });
        // Crude oil: pockets in deep caves. Thick, dark, lighter than water (it floats on it).
        // For refining into fuel later.
        content.Fluids.Register(OilId, new FluidType
        {
            Density = 0.85f,
            FlowEvery = 10, Reach = 4, Drag = 0.75f, Swim = 0.4f,
            Color = (0.06f, 0.05f, 0.04f), Opacity = 0.97f,
        });
        // Hot spring water: warm pools in the mountains and the cold north; a heat source for later.
        content.Fluids.Register(HotWaterId, new FluidType
        {
            FlowEvery = 4, Reach = 7, Drag = 0.5f, Swim = 1f,
            Color = (0.30f, 0.70f, 0.72f), Opacity = 0.45f,
        });
        // Mud: swamp pools. Slow and short, drags you down; for clay and ceramics later.
        content.Fluids.Register(MudId, new FluidType
        {
            Density = 1.6f,
            FlowEvery = 16, Reach = 2, Drag = 0.85f, Swim = 0.25f,
            Color = (0.33f, 0.24f, 0.15f), Opacity = 1f,
        });
        // Brine: salt lakes in hot, dry country. Denser than water, so you float higher; dries to salt later.
        content.Fluids.Register(BrineId, new FluidType
        {
            Density = 1.2f,
            FlowEvery = 5, Reach = 6, Drag = 0.6f, Swim = 1.1f,
            Color = (0.55f, 0.66f, 0.62f), Opacity = 0.5f,
        });
    }
}
