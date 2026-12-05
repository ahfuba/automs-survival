using Automs.Core.Content;
using Automs.Core.Meshing;
using Automs.Core.Saving;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

/// <summary>A block's phase: where it starts against the metre grid, so its texture starts at its own corner.</summary>
public sealed class PhaseTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    private static VoxelWorld NewWorld()
    {
        var settings = new WorldSettings { Seed = 3 };
        return new VoxelWorld(new WorldTopology(settings), Content, new TerrainGenerator(settings, Content));
    }

    [Fact]
    public void A_phase_is_the_corner_within_its_metre_on_each_axis()
    {
        Assert.Equal(0, Grid.Phase(new BlockPos(8, -4, 400)));
        Assert.Equal(1 | 2 << 2 | 3 << 4, Grid.Phase(new BlockPos(5, 6, 7)));
        Assert.Equal(3 | 3 << 2 | 1 << 4, Grid.Phase(new BlockPos(-1, -5, -3))); // negatives wrap the right way
        Assert.Equal((1, 2, 3), Grid.PhaseCells(Grid.Phase(new BlockPos(5, 6, 7))));
    }

    [Fact]
    public void The_world_keeps_a_phase_until_the_cell_is_emptied()
    {
        var world = NewWorld();
        var planks = Content.BlockId(BaseBlocks.OakPlanksId);
        var at = new BlockPos(1, 400, 2);
        world.SetBlock(at, planks, phase: 5);
        Assert.Equal(5, world.GetPhase(at));
        // Same block, other phase: a change.
        Assert.True(world.SetBlock(at, planks, phase: 6));
        world.SetBlock(at, GameContent.Air, phase: 6);
        Assert.Equal(0, world.GetPhase(at));
    }

    [Fact]
    public void Phases_are_saved_and_sent()
    {
        var planks = Content.BlockId(BaseBlocks.OakPlanksId);
        var chunk = new Chunk(new ChunkPos(0, 0, 0), 16);
        chunk.Set(1, 2, 3, planks, phase: 21);
        chunk.Set(4, 5, 6, planks);
        var decoded = ChunkCodec.Decode(ChunkCodec.Encode(chunk, Content), chunk.Pos, 16, Content, out _);
        Assert.Equal(21, decoded.GetPhase(1, 2, 3));
        Assert.Equal(0, decoded.GetPhase(4, 5, 6));

        var from = NewWorld();
        var to = NewWorld();
        BlockPos min = new(0, 400, 0), max = new(5, 403, 3);
        from.SetCells(VoxelWorld.Box(min, max.Offset(-2, 0, 0)), planks, phase: 9);
        RegionCodec.Apply(to, min, max, RegionCodec.Encode(from, min, max));
        Assert.Equal(9, to.GetPhase(new BlockPos(2, 401, 1)));
        Assert.Equal(planks, to.GetBlock(new BlockPos(2, 401, 1)));
        Assert.Equal(0, to.GetPhase(new BlockPos(5, 401, 1)));
    }

    [Fact]
    public void Faces_carry_their_phase_and_blocks_starting_at_different_places_do_not_merge()
    {
        const int size = 8;
        var n = size + 2;
        int Index(int x, int y, int z) => (x + 1) + (y + 1) * n + (z + 1) * n * n;
        var samples = new ushort[n * n * n];
        var phases = new byte[n * n * n];
        var planks = Content.BlockId(BaseBlocks.OakPlanksId);
        // A row of 8 cells one cell high: the first four from one block, the last four from another starting a cell later.
        for (var x = 0; x < size; x++)
        {
            samples[Index(x, 0, 0)] = planks;
            phases[Index(x, 0, 0)] = x < 4 ? (byte)0 : (byte)1;
        }
        var mesher = new VoxelMesher(Content);
        var mesh = mesher.Mesh(samples, size, phases: phases);
        var tops = Enumerable.Range(0, mesh.Positions.Length).Where(i => mesh.Normals[i].Y > 0.9f).ToList();
        Assert.Equal(2 * 4, tops.Count); // two top quads, not one
        Assert.Contains(tops, i => mesh.Faces[i].Y == 0);
        Assert.Contains(tops, i => mesh.Faces[i].Y == 1);

        // Without phases the whole row is one top.
        var plain = mesher.Mesh(samples, size);
        Assert.Equal(4, Enumerable.Range(0, plain.Positions.Length).Count(i => plain.Normals[i].Y > 0.9f));
    }
}
