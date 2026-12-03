namespace Automs.Core.Content;

/// <summary>The base game's items. Every breakable terrain block gets an item of the same name.</summary>
public static class BaseItems
{
    public static void Register(GameContent content)
    {
        foreach (var entry in content.Blocks)
        {
            var block = entry.Value;
            if (!block.IsSolid || !block.IsBreakable)
                continue;
            content.Items.Register(entry.Id, new ItemType { PlacesBlock = entry.Id, Color = block.Color });
        }
    }
}
