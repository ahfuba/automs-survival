using Automs.Core.Ids;
using Automs.Core.Tags;

namespace Automs.Core.Content;

/// <summary>The base game's items. Every breakable terrain block gets an item of the same name.</summary>
public static class BaseItems
{
    public static readonly ResourceId StickId = ResourceId.Base("stick");

    public static void Register(GameContent content)
    {
        foreach (var entry in content.Blocks)
        {
            var block = entry.Value;
            if (!block.IsSolid || !block.IsBreakable)
                continue;
            content.Items.Register(entry.Id, new ItemType { PlacesBlock = entry.Id, Color = block.Color });
        }

        content.Items.Register(StickId, new ItemType { Color = (0.45f, 0.32f, 0.18f) });

        // Item tags mirror the block tags, so recipes can ask for "any logs" or "any planks".
        content.ItemTags.Define(BaseBlocks.Logs, [TagEntry.Parse("base:oak_log"), TagEntry.Parse("base:pine_log")]);
        content.ItemTags.Define(BaseBlocks.Planks, [TagEntry.Parse("base:oak_planks"), TagEntry.Parse("base:pine_planks")]);
    }
}
