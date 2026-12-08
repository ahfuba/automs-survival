using Automs.Core.Ids;

namespace Automs.Core.Content;

/// <summary>
/// A kind of land (meadows, a forest, a swamp, mountains…): where in the world it goes, and how it
/// shapes the land and what grows there. Registered like blocks, so a mod can add one.
/// </summary>
/// <remarks>
/// <para><b>Where.</b> Every column has a climate (see <c>TerrainGenerator.BiomeAt</c>): a
/// temperature and a moisture from slow noises, how strongly long mountain ranges rise there,
/// and how far it is from the world's middle (where players start: danger grows outward). Each
/// biome names the climate it likes; a column takes the biomes that fit it, blended where they
/// meet, so the land changes over a few hundred metres rather than at a line.</para>
/// <para><b>What.</b> The numbers below are blended by those weights and shape the land (on
/// top of the coast-to-inland curve shared by all) and the trees.</para>
/// </remarks>
public sealed class BiomeType
{
    // ---------------------------------------------------------------- where it goes (each 0–1)

    /// <summary>The temperature it likes: 0 cold, 1 hot.</summary>
    public double Temperature { get; init; } = 0.5;

    /// <summary>The moisture it likes: 0 dry, 1 wet.</summary>
    public double Moisture { get; init; } = 0.5;

    /// <summary>How strongly mountain ranges rise where it goes: 0 none, 1 the spine of a range.</summary>
    public double Ranges { get; init; }

    /// <summary>How closely the climate must fit (larger is more tolerant); its share falls off as a bell curve.</summary>
    public double Spread { get; init; } = 0.25;

    /// <summary>How far from the world's middle (metres) it starts to appear (fully a kilometre further out).</summary>
    public double MinDistance { get; init; }

    /// <summary>How far from the world's middle (metres) it starts to give way (gone two kilometres further out); infinite for anywhere.</summary>
    public double MaxDistance { get; init; } = double.PositiveInfinity;

    // ---------------------------------------------------------------- the land (metres)

    /// <summary>Raises the land inland (fading out toward the coast), as a high plateau would.</summary>
    public double Lift { get; init; }

    /// <summary>Height of the rolling hills.</summary>
    public double Hills { get; init; } = 10;

    /// <summary>Height of the mountain ridges (sharp crests along winding lines).</summary>
    public double Ridges { get; init; }

    /// <summary>Pulls the land toward a flat level a couple of metres over the sea (0 none, 1 flat): marshland.</summary>
    public double Flatten { get; init; }

    // ---------------------------------------------------------------- what's on it

    /// <summary>How thick the trees grow (1 is the old even mix of forests, groves and meadows).</summary>
    public double Trees { get; init; } = 1;

    /// <summary>Added to the share of pines (which otherwise grows with height).</summary>
    public double Pines { get; init; }

    /// <summary>No trees above this (metres over the sea).</summary>
    public double TreeLine { get; init; } = 110;

    /// <summary>Snow lies on open ground above this (metres over the sea); infinite for none.</summary>
    public double SnowLine { get; init; } = double.PositiveInfinity;
}

/// <summary>The base game's biomes (tiers from PLAN.md's progression: meadows first, mountains far out).</summary>
public static class BaseBiomes
{
    public static readonly ResourceId MeadowsId = ResourceId.Base("meadows");
    public static readonly ResourceId ForestId = ResourceId.Base("forest");
    public static readonly ResourceId SwampId = ResourceId.Base("swamp");
    public static readonly ResourceId HighlandsId = ResourceId.Base("highlands");
    public static readonly ResourceId MountainsId = ResourceId.Base("mountains");

    public static void Register(GameContent content)
    {
        var biomes = content.Biomes;
        // Open, gently rolling grassland with groves: where everyone starts.
        biomes.Register(MeadowsId, new BiomeType
        {
            Temperature = 0.55, Moisture = 0.4, Ranges = 0, Spread = 0.3,
            Hills = 7, Trees = 0.45,
        });
        // Thick woods over bigger hills.
        biomes.Register(ForestId, new BiomeType
        {
            Temperature = 0.5, Moisture = 0.6, Ranges = 0.1, Spread = 0.3, MinDistance = 600,
            Hills = 14, Ridges = 15, Trees = 1.7, Pines = 0.15,
        });
        // Flat, low, wet ground with stands of trees.
        biomes.Register(SwampId, new BiomeType
        {
            Temperature = 0.65, Moisture = 0.85, Ranges = 0, Spread = 0.2, MinDistance = 1800,
            Hills = 2, Flatten = 0.85, Trees = 1.0, TreeLine = 30,
        });
        // High rolling country and rocky ridges, pine woods.
        biomes.Register(HighlandsId, new BiomeType
        {
            Temperature = 0.35, Moisture = 0.5, Ranges = 0.55, Spread = 0.22, MinDistance = 1500,
            Lift = 45, Hills = 20, Ridges = 110, Trees = 0.8, Pines = 0.5, TreeLine = 230,
        });
        // The great ranges: peaks of 400–550 m, snow on the tops, pines up to the tree line.
        biomes.Register(MountainsId, new BiomeType
        {
            Temperature = 0.3, Moisture = 0.5, Ranges = 1, Spread = 0.2, MinDistance = 2800,
            Lift = 90, Hills = 25, Ridges = 430, Trees = 0.55, Pines = 1, TreeLine = 270, SnowLine = 310,
        });
    }
}
