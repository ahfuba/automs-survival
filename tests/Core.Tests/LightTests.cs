using Automs.Core.Content;
using Automs.Core.Lighting;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Xunit;

namespace Automs.Core.Tests;

public class LightTests
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private static readonly WorldSettings Settings = new() { Seed = 20261202 };

    private static (VoxelWorld World, LightField Light, int X, int Ground, int Z) Setup()
    {
        var world = new VoxelWorld(new WorldTopology(Settings), Content, new TerrainGenerator(Settings, Content));
        // Dry land near spawn.
        for (var z = 0; ; z += 7)
        for (var x = 0; x < 200; x += 7)
        {
            var ground = world.Generator.SurfaceHeight(x, z);
            if (ground > Settings.SeaLevel + 4 && world.Generator.SurfaceHeight(x + 8, z) == ground && world.Generator.SurfaceHeight(x, z + 8) == ground)
                return (world, new LightField(world), x, ground, z);
        }
    }

    /// <summary>Loads the chunks round a cell (as the game would have them in memory) and reads its light.</summary>
    private static ushort At(VoxelWorld world, LightField field, int x, int y, int z)
    {
        var size = world.ChunkSize;
        var pos = new ChunkPos(FloorDiv(x, size), FloorDiv(y, size), FloorDiv(z, size));
        for (var dz = -1; dz <= 1; dz++)
        for (var dy = -1; dy <= 3; dy++)
        for (var dx = -1; dx <= 1; dx++)
            world.GetOrGenerate(new ChunkPos(pos.X + dx, pos.Y + dy, pos.Z + dz));
        var box = field.Compute(pos);
        if (box is null)
            return LightLevels.Pack(15, 0, 0, 0);
        return box[field.BoxIndex(x - pos.X * size, y - pos.Y * size, z - pos.Z * size)];
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    private static void Fill(VoxelWorld world, int x0, int y0, int z0, int x1, int y1, int z1, ushort id)
    {
        for (var z = z0; z <= z1; z++)
        for (var y = y0; y <= y1; y++)
        for (var x = x0; x <= x1; x++)
            world.SetBlock(new BlockPos(x, y, z), id);
    }

    [Fact]
    public void Open_ground_is_in_full_sky_and_solid_rock_is_dark()
    {
        var (world, field, x, ground, z) = Setup();
        Assert.Equal(15, LightLevels.Sky(At(world, field, x, ground + 1, z)));
        Assert.Equal(15, LightLevels.Sky(At(world, field, x, ground + 20, z)));
        Assert.Equal(0, At(world, field, x, ground - 3, z));
    }

    [Fact]
    public void A_sealed_room_underground_is_dark_until_a_lamp_lights_it()
    {
        var (world, field, x, ground, z) = Setup();
        var stone = Content.BlockId(BaseBlocks.StoneId);
        int y = ground - 30;
        Fill(world, x - 4, y - 1, z - 4, x + 4, y + 4, z + 4, stone);
        Fill(world, x - 3, y, z - 3, x + 3, y + 3, z + 3, GameContent.Air);
        Assert.Equal(0, At(world, field, x, y + 1, z));

        world.SetBlock(new BlockPos(x - 3, y, z), Content.BlockId(BaseBlocks.LampId));
        var next = At(world, field, x - 2, y, z);
        Assert.Equal((0, 14, 12, 9), (LightLevels.Sky(next), LightLevels.Red(next), LightLevels.Green(next), LightLevels.Blue(next)));
        Assert.Equal(11, LightLevels.Red(At(world, field, x + 1, y, z))); // four steps
        Assert.Equal(0, LightLevels.Sky(At(world, field, x + 1, y, z)));
    }

    [Fact]
    public void Sky_falls_down_a_shaft_and_spreads_into_the_room_below()
    {
        var (world, field, x, ground, z) = Setup();
        var stone = Content.BlockId(BaseBlocks.StoneId);
        int y = ground - 12;
        Fill(world, x - 6, y - 1, z - 6, x + 6, y + 4, z + 6, stone);
        Fill(world, x - 5, y, z - 5, x + 5, y + 3, z + 5, GameContent.Air);
        Fill(world, x, y + 4, z, x, ground + 3, z, GameContent.Air); // a shaft to the surface
        Assert.Equal(15, LightLevels.Sky(At(world, field, x, y, z))); // straight below the shaft
        Assert.Equal(12, LightLevels.Sky(At(world, field, x + 3, y, z))); // three steps aside
        Assert.Equal(15, LightLevels.Sky(At(world, field, x, y + 6, z)));
    }

    [Fact]
    public void Glass_lets_the_sky_in_and_a_stone_roof_does_not()
    {
        var (world, field, x, ground, z) = Setup();
        var stone = Content.BlockId(BaseBlocks.StoneId);
        // A closed hut on the ground: stone walls 2 high, a roof over it.
        Fill(world, x - 3, ground + 1, z - 3, x + 3, ground + 3, z + 3, stone);
        Fill(world, x - 2, ground + 1, z - 2, x + 2, ground + 2, z + 2, GameContent.Air);
        Assert.Equal(0, LightLevels.Sky(At(world, field, x, ground + 1, z)));
        Fill(world, x - 2, ground + 3, z - 2, x + 2, ground + 3, z + 2, Content.BlockId(BaseBlocks.GlassId));
        Assert.Equal(15, LightLevels.Sky(At(world, field, x, ground + 1, z)));
    }

    [Fact]
    public void Coloured_lamps_mix_where_their_light_meets()
    {
        var (world, field, x, ground, z) = Setup();
        var stone = Content.BlockId(BaseBlocks.StoneId);
        int y = ground - 30;
        Fill(world, x - 6, y - 1, z - 2, x + 6, y + 3, z + 2, stone);
        Fill(world, x - 5, y, z - 1, x + 5, y + 2, z + 1, GameContent.Air);
        world.SetBlock(new BlockPos(x - 5, y, z), Content.BlockId(BaseBlocks.RedLampId));
        world.SetBlock(new BlockPos(x + 5, y, z), Content.BlockId(BaseBlocks.BlueLampId));
        var middle = At(world, field, x, y, z);
        Assert.Equal(10, LightLevels.Red(middle));
        Assert.Equal(10, LightLevels.Blue(middle));
        Assert.True(LightLevels.Green(middle) <= 1);
    }
}
