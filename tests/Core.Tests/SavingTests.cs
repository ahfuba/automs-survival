using Automs.Core.Content;
using Automs.Core.Ids;
using Automs.Core.Saving;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class SavingTests : IDisposable
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "automs-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static VoxelWorld WorldFor(WorldSave save) =>
        new(new WorldTopology(save.Settings), Content, new TerrainGenerator(save.Settings, Content), save.Chunks);

    [Fact]
    public void Chunk_round_trips_with_names_and_worked_flags()
    {
        var chunk = new Chunk(new ChunkPos(1, 2, 3), 16);
        chunk.Set(0, 0, 0, Content.BlockId(BaseBlocks.StoneId));
        chunk.Set(5, 6, 7, Content.BlockId(BaseBlocks.SandId));

        var decoded = ChunkCodec.Decode(ChunkCodec.Encode(chunk, Content), chunk.Pos, 16, Content, out var missing);

        Assert.Equal(0, missing);
        Assert.Equal(chunk.Cells, decoded.Cells);
        Assert.True(decoded.IsWorked(5, 6, 7));
        Assert.False(decoded.IsWorked(1, 1, 1));
        Assert.True(decoded.IsModified);
        Assert.False(decoded.NeedsSave);
    }

    [Fact]
    public void Unknown_block_names_load_as_air()
    {
        // Save with a content set that has an extra (modded) block, load without it.
        var modded = new GameContent();
        BaseBlocks.Register(modded);
        var ruby = modded.Blocks.Register(new ResourceId("somemod", "ruby_ore"), new BlockType());
        BaseItems.Register(modded);
        modded.Freeze();

        var chunk = new Chunk(new ChunkPos(0, 0, 0), 16);
        chunk.Set(1, 1, 1, (ushort)ruby.RuntimeId);
        chunk.Set(2, 2, 2, modded.BlockId(BaseBlocks.StoneId));

        var decoded = ChunkCodec.Decode(ChunkCodec.Encode(chunk, modded), chunk.Pos, 16, Content, out var missing);
        Assert.Equal(1, missing);
        Assert.Equal(GameContent.Air, decoded.Get(1, 1, 1));
        Assert.Equal(Content.BlockId(BaseBlocks.StoneId), decoded.Get(2, 2, 2));
    }

    [Fact]
    public void Edits_survive_saving_and_reopening_the_world()
    {
        var pos = new BlockPos(10, 30, -20);
        var stone = Content.BlockId(BaseBlocks.StoneId);

        var save = WorldSave.OpenOrCreate(_directory, new WorldSettings { Seed = 77 }, Content);
        Assert.True(save.IsNew);
        var world = WorldFor(save);
        world.SetBlock(pos, stone);
        save.SetPlayer(new PlayerRecord { Name = "Alex", X = 1, Y = 2, Z = 3, Yaw = 0.5f });
        Assert.Equal(1, save.Save(world));

        var reopened = WorldSave.OpenOrCreate(_directory, new WorldSettings { Seed = 999 }, Content);
        Assert.False(reopened.IsNew);
        Assert.Equal(77, reopened.Settings.Seed); // the saved seed wins
        var world2 = WorldFor(reopened);
        Assert.Equal(stone, world2.GetBlock(pos));
        Assert.True(world2.GetOrGenerate(world2.Topology.ChunkOf(pos)).IsWorked(10, 14, 12));
        Assert.Equal(0.5f, reopened.FindPlayer("alex")?.Yaw);
    }

    [Fact]
    public void Saved_chunks_can_unload_and_come_back()
    {
        var save = WorldSave.OpenOrCreate(_directory, new WorldSettings { Seed = 5 }, Content);
        var world = WorldFor(save);
        var pos = new BlockPos(0, 0, 0);
        var chunkPos = world.Topology.ChunkOf(pos);
        world.SetBlock(pos, Content.BlockId(BaseBlocks.SandId));

        Assert.False(world.TryUnload(chunkPos)); // unsaved changes stay in memory
        save.Save(world);
        Assert.True(world.TryUnload(chunkPos));
        Assert.Equal(Content.BlockId(BaseBlocks.SandId), world.GetBlock(pos));
    }

    [Fact]
    public void Only_modified_chunks_are_written()
    {
        var save = WorldSave.OpenOrCreate(_directory, new WorldSettings { Seed = 5 }, Content);
        var world = WorldFor(save);
        for (var x = -40; x < 40; x += 8)
            world.GetBlock(new BlockPos(x, 0, 0)); // load several chunks without changing them
        Assert.Equal(0, save.Save(world));
        Assert.Empty(Directory.GetFiles(Path.Combine(_directory, "regions")));
    }
}
