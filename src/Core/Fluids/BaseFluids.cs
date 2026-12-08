using Automs.Core.Content;
using Automs.Core.Ids;

namespace Automs.Core.Fluids;

/// <summary>The base game's fluids.</summary>
public static class BaseFluids
{
    public static readonly ResourceId WaterId = ResourceId.Base("water");
    public static readonly ResourceId LavaId = ResourceId.Base("lava");

    public static void Register(GameContent content)
    {
        content.Fluids.Register(WaterId, new FluidType
        {
            FlowEvery = 1, MinSpread = 40, Evaporates = true, Drag = 0.55f, Swim = 1f,
            Color = (0.16f, 0.38f, 0.66f), Opacity = 0.55f,
        });
        // Lava: slow, thick, glowing. Where it meets water it sets: basalt where it was deep,
        // cobblestone where it was a thin flow.
        content.Fluids.Register(LavaId, new FluidType
        {
            Density = 2.6f,
            FlowEvery = 6, MinSpread = 250, Drag = 0.9f, Swim = 0.15f,
            Color = (0.95f, 0.42f, 0.08f), Opacity = 1f, Glows = true,
            Reacts = (WaterId, BaseBlocks.BasaltId, BaseBlocks.CobblestoneId),
        });
    }
}
