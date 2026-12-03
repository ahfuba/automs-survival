using Automs.Core.Content;
using Automs.Core.Ids;

namespace Automs.Core.Crafting;

/// <summary>The base game's crafting recipes. Our own set, not Minecraft's.</summary>
public static class BaseRecipes
{
    public static void Register(GameContent content)
    {
        var recipes = content.Recipes;
        recipes.Register(ResourceId.Base("oak_planks"), Recipe.ShapelessFrom(["base:oak_log"], "base:oak_planks", 4));
        recipes.Register(ResourceId.Base("pine_planks"), Recipe.ShapelessFrom(["base:pine_log"], "base:pine_planks", 4));
        recipes.Register(ResourceId.Base("stick"), Recipe.ShapelessFrom(["#base:planks"], "base:stick", 2));

        // Fits the 2×2 grid, so the first workbench needs no workbench: planks on top of logs.
        recipes.Register(ResourceId.Base("workbench"), Recipe.ShapedFrom(
            ["PP", "LL"],
            new Dictionary<char, string> { ['P'] = "#base:planks", ['L'] = "#base:logs" },
            "base:workbench"));
    }
}
