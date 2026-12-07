using Automs.Core.Content;
using Automs.Core.Items;

namespace Automs.Core.Physics;

/// <summary>
/// What things that aren't block bodies weigh when they press on one: players, and dropped items.
/// In the same game-scaled kilograms as <see cref="PhysicsMaterial.Density"/> (a stone block is
/// 150 kg), so a player standing on the end of a plank beam tips it and doesn't move a boulder.
/// </summary>
public static class Weights
{
    /// <summary>A player: about half a stone block.</summary>
    public const float Player = 70f;

    /// <summary>
    /// How much of its block a block item weighs. A dropped block is a small cube, not a whole
    /// block's worth: a stack of 64 stone weighs about three stone blocks.
    /// </summary>
    public const float BlockItemShare = 0.05f;

    /// <summary>Anything else (a stick, a tool): a kilogram apiece.</summary>
    public const float OtherItem = 1f;

    /// <summary>The weight of a stack of items, in kilograms.</summary>
    public static float Of(GameContent content, ItemStack stack)
    {
        if (stack.IsEmpty)
            return 0f;
        var type = content.Item(stack.Item);
        var each = type.PlacesBlock is { } block
            ? content.Block(content.BlockId(block)).Material.Density * BlockItemShare
            : OtherItem;
        return each * stack.Count / (float)type.Unit;
    }
}
