using Automs.Core.Content;
using Automs.Core.Ids;
using Automs.Core.World;

namespace Automs.Core.Crafting;

/// <summary>
/// The base game's crafting recipes. Our own set, not Minecraft's. Materials are measured in
/// cells (<c>*64</c> is 1 m³, 1000 L): a slot must hold at least that much, and that much is used.
/// </summary>
public static class BaseRecipes
{
    private const int M3 = Grid.CellsPerBlock;

    public static void Register(GameContent content)
    {
        var recipes = content.Recipes;
        // 1000 L of log saws into 4000 L of planks.
        recipes.Register(ResourceId.Base("oak_planks"), Recipe.ShapedFrom(["L"], new Dictionary<char, string> { ['L'] = $"base:oak_log*{M3}" }, "base:oak_planks", 4 * M3));
        recipes.Register(ResourceId.Base("pine_planks"), Recipe.ShapedFrom(["L"], new Dictionary<char, string> { ['L'] = $"base:pine_log*{M3}" }, "base:pine_planks", 4 * M3));
        // 1000 L of planks over 1000 L of planks: four sticks.
        recipes.Register(ResourceId.Base("stick"), Recipe.ShapedFrom(["P", "P"], new Dictionary<char, string> { ['P'] = $"#base:planks*{M3}" }, "base:stick", 4));

        // Fits the 2×2 grid, so the first workbench needs no workbench: planks on top of logs. Placed, it is a 1 m block.
        recipes.Register(ResourceId.Base("workbench"), Recipe.ShapedFrom(
            ["PP", "LL"],
            new Dictionary<char, string> { ['P'] = $"#base:planks*{M3}", ['L'] = $"#base:logs*{M3}" },
            "base:workbench", M3));

        // Tools.
        recipes.Register(ResourceId.Base("chisel"), Recipe.ShapedFrom(
            ["C", "S"],
            new Dictionary<char, string> { ['C'] = $"base:cobblestone*{M3}", ['S'] = "base:stick" },
            "base:chisel"));
        recipes.Register(ResourceId.Base("wooden_pickaxe"), Recipe.ShapedFrom(
            ["PPP", " S ", " S "],
            new Dictionary<char, string> { ['P'] = $"#base:planks*{M3}", ['S'] = "base:stick" },
            "base:wooden_pickaxe"));
        recipes.Register(ResourceId.Base("stone_pickaxe"), Recipe.ShapedFrom(
            ["CCC", " S ", " S "],
            new Dictionary<char, string> { ['C'] = $"base:cobblestone*{M3}", ['S'] = "base:stick" },
            "base:stone_pickaxe"));
    }
}
