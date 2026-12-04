using System.Numerics;
using Automs.Core.Content;
using Automs.Core.Meshing;
using Automs.Core.Saving;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class RotationTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    // Directions: 0 +X, 1 −X, 2 +Y, 3 −Y, 4 +Z, 5 −Z.

    [Theory]
    [InlineData(2, 0)] // placed on the ground: stands up
    [InlineData(3, 0)] // under a ceiling: still up and down
    [InlineData(0, 1)] // on a wall facing +X: sticks out east–west
    [InlineData(1, 1)]
    [InlineData(4, 2)] // on a wall facing ±Z: north–south
    [InlineData(5, 2)]
    public void A_log_lies_along_the_face_it_is_placed_against(int face, int rotation) =>
        Assert.Equal(rotation, BlockRotations.ForPlacement(BlockRotation.Axis, face, new Vector3(0.3f, -0.9f, 0.3f)));

    [Fact]
    public void A_horizontal_block_turns_its_front_to_the_player()
    {
        // Looking along +Z (and a little down): the front points back at the player, −Z.
        var rotation = BlockRotations.ForPlacement(BlockRotation.Horizontal, 2, Vector3.Normalize(new Vector3(0.2f, -0.5f, 1f)));
        Assert.Equal(5, BlockRotations.Pointing(BlockRotation.Horizontal, rotation));
        Assert.Equal((BlockRotations.Front, 0), BlockRotations.FaceTexture(BlockRotation.Horizontal, rotation, 5));
        Assert.Equal(BlockRotations.Side, BlockRotations.FaceTexture(BlockRotation.Horizontal, rotation, 4).Slot);
        Assert.Equal(BlockRotations.Top, BlockRotations.FaceTexture(BlockRotation.Horizontal, rotation, 2).Slot);
    }

    [Fact]
    public void A_facing_block_points_its_top_at_the_player()
    {
        Assert.Equal(0, BlockRotations.ForPlacement(BlockRotation.Facing, 2, new Vector3(0, -1, 0))); // looking down: top up
        var sideways = BlockRotations.ForPlacement(BlockRotation.Facing, 0, new Vector3(-1, 0, 0.1f));
        Assert.Equal(0, BlockRotations.Pointing(BlockRotation.Facing, sideways)); // looking along −X: top toward +X
    }

    [Fact]
    public void Blocks_that_do_not_turn_always_get_rotation_zero()
    {
        for (var face = 0; face < 6; face++)
            Assert.Equal(0, BlockRotations.ForPlacement(BlockRotation.None, face, new Vector3(1, 0, 0)));
    }

    [Fact]
    public void A_lying_log_shows_its_rings_on_the_ends_and_bark_running_along_it()
    {
        const byte eastWest = 1;
        Assert.Equal(BlockRotations.Top, BlockRotations.FaceTexture(BlockRotation.Axis, eastWest, 0).Slot);
        Assert.Equal(BlockRotations.Bottom, BlockRotations.FaceTexture(BlockRotation.Axis, eastWest, 1).Slot);
        foreach (var face in new[] { 2, 3, 4, 5 })
        {
            var (slot, turns) = BlockRotations.FaceTexture(BlockRotation.Axis, eastWest, face);
            Assert.Equal(BlockRotations.Side, slot);
            Assert.True(turns % 2 == 1, $"face {face}: bark should run east–west, got {turns} turns");
        }
        // Standing up, the bark isn't turned at all.
        foreach (var face in new[] { 0, 1, 4, 5 })
            Assert.Equal((BlockRotations.Side, 0), BlockRotations.FaceTexture(BlockRotation.Axis, 0, face));
    }

    [Fact]
    public void Turning_a_design_turns_its_blocks()
    {
        // A quarter turn takes (x, z) to (−z, x): an east–west log becomes north–south.
        Assert.Equal(2, BlockRotations.Turned(BlockRotation.Axis, 1, 1, mirror: false));
        Assert.Equal(1, BlockRotations.Turned(BlockRotation.Axis, 1, 2, mirror: false));
        Assert.Equal(0, BlockRotations.Turned(BlockRotation.Axis, 0, 3, mirror: true));
        for (byte r = 0; r < 4; r++)
        {
            Assert.Equal(r, BlockRotations.Turned(BlockRotation.Horizontal, r, 4, mirror: false));
            var mirrored = BlockRotations.Turned(BlockRotation.Horizontal, r, 0, mirror: true);
            Assert.Equal(r, BlockRotations.Turned(BlockRotation.Horizontal, mirrored, 0, mirror: true));
        }
        for (byte r = 0; r < 6; r++)
            Assert.Equal(r, BlockRotations.Turned(BlockRotation.Facing, r, 4, mirror: false));
    }

    [Fact]
    public void The_world_keeps_rotations_only_for_blocks_that_turn()
    {
        var world = new VoxelWorld(new WorldTopology(new WorldSettings { Seed = 3 }), Content, new TerrainGenerator(new WorldSettings { Seed = 3 }, Content));
        var at = new BlockPos(0, 120, 0);
        world.SetBlock(at, Content.BlockId(BaseBlocks.OakLogId), rotation: 2);
        Assert.Equal(2, world.GetRotation(at));
        world.SetBlock(at, Content.BlockId(BaseBlocks.StoneId), rotation: 2);
        Assert.Equal(0, world.GetRotation(at));
    }

    [Fact]
    public void Rotations_are_saved_and_old_saves_still_load()
    {
        var log = Content.BlockId(BaseBlocks.OakLogId);
        var chunk = new Chunk(new ChunkPos(0, 0, 0), 16);
        chunk.Set(1, 2, 3, log, rotation: 1);
        chunk.Set(4, 5, 6, log);
        var decoded = ChunkCodec.Decode(ChunkCodec.Encode(chunk, Content), chunk.Pos, 16, Content, out _);
        Assert.Equal(1, decoded.GetRotation(1, 2, 3));
        Assert.Equal(0, decoded.GetRotation(4, 5, 6));

        // A chunk with nothing turned is written the way version 1 wrote it, so a version 1 file reads the same.
        var plain = new Chunk(new ChunkPos(0, 0, 0), 16);
        plain.Set(4, 5, 6, log);
        var data = ChunkCodec.Encode(plain, Content);
        Assert.Null(plain.Rotations is { } r && Array.Exists(r, b => b != 0) ? r : null);
        data[0] = 1;
        var old = ChunkCodec.Decode(data, plain.Pos, 16, Content, out var missing);
        Assert.Equal(0, missing);
        Assert.Equal(plain.Cells, old.Cells);
        Assert.Equal(0, old.GetRotation(4, 5, 6));
    }

    [Fact]
    public void Tree_designs_keep_their_logs_turned()
    {
        var design = new TreeDesign("branch", TreeDesign.Oak,
        [
            new(0, 0, 0, BaseBlocks.OakLogId),
            new(1, 1, 0, BaseBlocks.OakLogId, 1),
            new(0, 1, 1, BaseBlocks.OakLogId, 2),
        ]);
        var loaded = TreeDesign.Parse("branch", design.ToJson());
        Assert.Contains(new TreeDesignBlock(1, 1, 0, BaseBlocks.OakLogId, 1), loaded.Blocks);
        Assert.Contains(new TreeDesignBlock(0, 1, 1, BaseBlocks.OakLogId, 2), loaded.Blocks);
        Assert.NotEqual(TreeDesign.Fingerprint([design]), TreeDesign.Fingerprint([design with { Blocks = [.. design.Blocks.Select(b => b with { Rotation = 0 })] }]));
    }

    [Fact]
    public void A_placed_lying_log_is_drawn_with_its_rings_on_the_ends()
    {
        const int size = 16;
        var n = size + 2;
        int Index(int x, int y, int z) => (x + 1) + (y + 1) * n + (z + 1) * n * n;
        var samples = new ushort[n * n * n];
        var worked = new bool[n * n * n];
        var rotations = new byte[n * n * n];
        samples[Index(5, 5, 5)] = Content.BlockId(BaseBlocks.OakLogId);
        worked[Index(5, 5, 5)] = true;
        rotations[Index(5, 5, 5)] = 1; // east–west

        var mesh = new SurfaceNetsMesher(Content).Mesh(samples, size, worked: worked, rotations: rotations);
        Assert.NotEmpty(mesh.Indices);
        for (var i = 0; i < mesh.Positions.Length; i++)
        {
            var normal = mesh.Normals[i];
            var slot = (int)MathF.Round(mesh.Textures[i].X);
            if (MathF.Abs(normal.X) > 0.9f)
                Assert.Contains(slot, new[] { BlockRotations.Top, BlockRotations.Bottom });
            else if (MathF.Abs(normal.Y) > 0.9f || MathF.Abs(normal.Z) > 0.9f)
                Assert.Equal(BlockRotations.Side, slot);
        }
    }
}
