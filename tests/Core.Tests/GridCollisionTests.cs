using System.Numerics;
using Automs.Core.Content;
using Automs.Core.Physics;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class GridCollisionTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    /// <summary>A world with a flat stone floor high in the sky, its top at y = <see cref="Floor"/> metres.</summary>
    private static VoxelWorld NewWorld(out GridCollision collision)
    {
        var settings = new WorldSettings { Seed = 5 };
        var world = new VoxelWorld(new WorldTopology(settings), Content, new TerrainGenerator(settings, Content));
        var stone = Content.BlockId(BaseBlocks.StoneId);
        world.SetCells(VoxelWorld.Box(new BlockPos(-40, FloorCell - 4, -40), new BlockPos(40, FloorCell - 1, 40)), stone);
        collision = new GridCollision(new CellReader(world));
        return world;
    }

    private const int FloorCell = 400;
    private const float Floor = FloorCell * Grid.CellSize;

    private static Box Player(float x, float y, float z) => Box.Standing(new Vector3(x, y, z), 0.3f, 1.8f);

    [Fact]
    public void A_falling_box_lands_on_the_floor()
    {
        NewWorld(out var collision);
        var move = collision.Move(Player(0.1f, Floor + 0.6f, 0.1f), new Vector3(0, -2, 0));
        Assert.Equal(-0.6f, move.Moved.Y, 4);
        Assert.True(move.Landed);
        // Resting on it, it can't go further, and touching isn't overlapping.
        var resting = Player(0.1f, Floor, 0.1f);
        Assert.Equal(0, collision.Clip(resting, 1, -1), 4);
        Assert.False(collision.Overlaps(resting));
        Assert.True(collision.Supported(resting, 0.05f));
    }

    [Fact]
    public void A_box_slides_along_a_wall()
    {
        var world = NewWorld(out var collision);
        var stone = Content.BlockId(BaseBlocks.StoneId);
        // A wall at x = 1 m, 3 m high.
        world.SetCells(VoxelWorld.Box(new BlockPos(4, FloorCell, -20), new BlockPos(7, FloorCell + 11, 20)), stone);
        collision = new GridCollision(new CellReader(world));
        var move = collision.Move(Player(0.5f, Floor, 0), new Vector3(1, 0, 0.5f));
        Assert.True(move.HitX);
        Assert.False(move.HitZ);
        Assert.Equal(0.2f, move.Moved.X, 4); // up to the wall
        Assert.Equal(0.5f, move.Moved.Z, 4);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Ledges_up_to_the_step_height_are_stepped_onto(int cells)
    {
        var world = NewWorld(out _);
        var stone = Content.BlockId(BaseBlocks.StoneId);
        world.SetCells(VoxelWorld.Box(new BlockPos(4, FloorCell, -20), new BlockPos(20, FloorCell + cells - 1, 20)), stone);
        var collision = new GridCollision(new CellReader(world));
        var move = collision.Move(Player(0.5f, Floor, 0), new Vector3(0.3f, -0.01f, 0), stepUp: 3 * Grid.CellSize + 0.05f, grounded: true);
        Assert.Equal(0.3f, move.Moved.X, 4);
        Assert.Equal(cells * Grid.CellSize, move.Moved.Y, 4);
        Assert.True(move.Stepped > 0);
    }

    [Fact]
    public void A_ledge_higher_than_the_step_stops_the_box()
    {
        var world = NewWorld(out _);
        var stone = Content.BlockId(BaseBlocks.StoneId);
        world.SetCells(VoxelWorld.Box(new BlockPos(4, FloorCell, -20), new BlockPos(20, FloorCell + 3, 20)), stone);
        var collision = new GridCollision(new CellReader(world));
        var move = collision.Move(Player(0.5f, Floor, 0), new Vector3(0.3f, -0.01f, 0), stepUp: 3 * Grid.CellSize + 0.05f, grounded: true);
        Assert.Equal(0.2f, move.Moved.X, 4);
        Assert.Equal(0, move.Moved.Y, 4);
        Assert.True(move.HitX);
    }

    [Fact]
    public void A_ceiling_stops_a_jump_and_leaves_are_solid()
    {
        var world = NewWorld(out _);
        var leaves = Content.BlockId(BaseBlocks.OakLeavesId);
        // Leaves 2 m up.
        world.SetCells(VoxelWorld.Box(new BlockPos(-8, FloorCell + 8, -8), new BlockPos(8, FloorCell + 9, 8)), leaves);
        var collision = new GridCollision(new CellReader(world));
        var move = collision.Move(Player(0, Floor, 0), new Vector3(0, 1, 0));
        Assert.Equal(0.2f, move.Moved.Y, 4);
        Assert.True(move.HitY);
        Assert.False(move.Landed);
    }

    [Fact]
    public void A_box_inside_the_ground_can_still_climb_out()
    {
        NewWorld(out var collision);
        var buried = Player(0, Floor - 0.5f, 0);
        Assert.True(collision.Overlaps(buried));
        Assert.Equal(1f, collision.Clip(buried, 1, 1), 4);
    }

    [Fact]
    public void Ground_not_in_memory_is_solid()
    {
        var settings = new WorldSettings { Seed = 5 };
        var world = new VoxelWorld(new WorldTopology(settings), Content, new TerrainGenerator(settings, Content));
        var collision = new GridCollision(new CellReader(world, generate: false));
        Assert.True(collision.Overlaps(Player(0, 300, 0)));
    }

    [Fact]
    public void Reading_a_box_matches_reading_cell_by_cell()
    {
        var world = NewWorld(out _);
        var planks = Content.BlockId(BaseBlocks.OakPlanksId);
        world.SetCells(VoxelWorld.Box(new BlockPos(-3, FloorCell, 5), new BlockPos(30, FloorCell + 2, 6)), planks);
        BlockPos min = new(-35, FloorCell - 6, -2), max = new(37, FloorCell + 3, 9);
        var cells = new ushort[(max.X - min.X + 1) * (max.Y - min.Y + 1) * (max.Z - min.Z + 1)];
        new CellReader(world).ReadBox(min, max, cells);
        var i = 0;
        for (var y = min.Y; y <= max.Y; y++)
        for (var z = min.Z; z <= max.Z; z++)
        for (var x = min.X; x <= max.X; x++)
            Assert.Equal(world.GetBlock(new BlockPos(x, y, z)), cells[i++]);
    }
}
