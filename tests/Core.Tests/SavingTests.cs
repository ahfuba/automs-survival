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
    public void Uniform_chunks_round_trip_in_a_few_bytes()
    {
        var stone = Content.BlockId(BaseBlocks.StoneId);
        var chunk = Chunk.Filled(new ChunkPos(0, -3, 0), 32, stone);
        var data = ChunkCodec.Encode(chunk, Content);
        Assert.True(data.Length < 32, $"{data.Length} bytes");
        var decoded = ChunkCodec.Decode(data, chunk.Pos, 32, Content, out _);
        Assert.Equal(stone, decoded.Uniform);
        Assert.Null(decoded.Cells);
    }

    [Fact]
    public void Layered_ground_stays_small_and_keeps_every_cell()
    {
        // Ground shaped like terrain: stone, dirt, a grass cell, air, with a few dug cells.
        var chunk = new Chunk(new ChunkPos(0, 0, 0), 32);
        var cells = chunk.AllocateForGeneration();
        for (var z = 0; z < 32; z++)
        for (var x = 0; x < 32; x++)
        {
            var height = 12 + (x + z) / 8;
            for (var y = 0; y <= height; y++)
                cells[chunk.Index(x, y, z)] = Content.BlockId(y < height - 8 ? BaseBlocks.StoneId : y < height ? BaseBlocks.DirtId : BaseBlocks.GrassId);
        }
        chunk.Set(3, 13, 3, GameContent.Air);
        chunk.Set(4, 13, 3, GameContent.Air);
        var data = ChunkCodec.Encode(chunk, Content);
        Assert.True(data.Length < 16 * 1024, $"{data.Length} bytes");
        var decoded = ChunkCodec.Decode(data, chunk.Pos, 32, Content, out _);
        Assert.Equal(chunk.Cells, decoded.Cells);
        Assert.True(decoded.IsWorked(4, 13, 3));
        Assert.False(decoded.IsWorked(5, 13, 3));
    }

    [Fact]
    public void Worlds_from_older_grids_are_refused()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "world.json"), "{\"formatVersion\": 1, \"settings\": {\"seed\": 5}}");
        var error = Assert.Throws<InvalidDataException>(() => WorldSave.OpenOrCreate(_directory, new WorldSettings(), Content));
        Assert.Contains("older version", error.Message);
        File.WriteAllText(Path.Combine(_directory, "world.json"), "{\"formatVersion\": 2, \"settings\": {\"seed\": 5}}");
        Assert.Throws<InvalidDataException>(() => WorldSave.OpenOrCreate(_directory, new WorldSettings(), Content));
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
        var (lx, ly, lz) = world2.Topology.LocalInChunk(pos);
        Assert.True(world2.GetOrGenerate(world2.Topology.ChunkOf(pos)).IsWorked(lx, ly, lz));
        Assert.Equal(0.5f, reopened.FindPlayer("alex")?.Yaw);
    }

    [Fact]
    public void A_world_from_older_generation_rules_keeps_only_player_work_over_the_new_land()
    {
        // A world saved under the rules before: one chunk with a player's block and a stale
        // natural cell (as old ground, or flowed water, leaves), one chunk with no player work.
        var stone = Content.BlockId(BaseBlocks.StoneId);
        var glass = Content.BlockId(BaseBlocks.GlassId);
        var save = WorldSave.OpenOrCreate(_directory, new WorldSettings { Seed = 12 }, Content);
        var world = WorldFor(save);
        var built = new BlockPos(3, 200, 5);   // high in the air: a player's tower top
        var stale = new BlockPos(4, 200, 5);   // natural, yet not what the seed makes there
        var other = new BlockPos(40, 200, 40); // another chunk, natural only
        world.SetBlock(built, glass);
        world.SetBlock(stale, stone, worked: false);
        world.SetBlock(other, stone, worked: false);
        save.Save(world);
        var meta = Path.Combine(_directory, "world.json");
        File.WriteAllText(meta, File.ReadAllText(meta).Replace($"\"generator\": {TerrainGenerator.Version}", "\"generator\": 1"));

        var reopened = WorldSave.OpenOrCreate(_directory, new WorldSettings(), Content);
        Assert.Equal(1, reopened.GeneratorVersion);
        var (kept, dropped) = reopened.UpgradeTerrain(new TerrainGenerator(reopened.Settings, Content));
        Assert.Equal((1, 1), (kept, dropped));
        Assert.Equal((0, 0), reopened.UpgradeTerrain(new TerrainGenerator(reopened.Settings, Content))); // done once

        var again = WorldSave.OpenOrCreate(_directory, new WorldSettings(), Content);
        Assert.Equal(TerrainGenerator.Version, again.GeneratorVersion);
        var world2 = WorldFor(again);
        Assert.Equal(glass, world2.GetBlock(built));
        Assert.Equal(GameContent.Air, world2.GetBlock(stale));
        Assert.Equal(GameContent.Air, world2.GetBlock(other));
        Assert.Single(again.Chunks.AllSavedChunks());
    }

    [Fact]
    public void Impact_damage_survives_saving_in_the_ground_and_in_bodies()
    {
        var save = WorldSave.OpenOrCreate(_directory, new WorldSettings { Seed = 3 }, Content);
        save.GroundDamage = [new GroundDamageRecord { X = 4, Y = 50, Z = -2, Damage = 2.5f }];
        save.Bodies = [new BlockBodyRecord { Blocks = [new BodyBlockRecord { X = 1, Block = "base:stone", Damage = 1.25f }, new BodyBlockRecord { Block = "base:stone" }] }];
        save.Save(WorldFor(save));

        var reopened = WorldSave.OpenOrCreate(_directory, new WorldSettings(), Content);
        var ground = Assert.Single(reopened.GroundDamage);
        Assert.Equal((4, 50, -2, 2.5f), (ground.X, ground.Y, ground.Z, ground.Damage));
        var blocks = Assert.Single(reopened.Bodies).Blocks;
        Assert.Equal(1.25f, blocks[0].Damage);
        Assert.Equal(0f, blocks[1].Damage);
    }

    [Fact]
    public void Saved_chunks_can_unload_and_come_back()
    {
        var save = WorldSave.OpenOrCreate(_directory, new WorldSettings { Seed = 5 }, Content);
        var world = WorldFor(save);
        var pos = new BlockPos(0, 0, 0);
        var chunkPos = world.Topology.ChunkOf(pos);
        world.SetBlock(pos, Content.BlockId(BaseBlocks.GlassId)); // (nothing generates glass)

        Assert.False(world.TryUnload(chunkPos)); // unsaved changes stay in memory
        save.Save(world);
        Assert.True(world.TryUnload(chunkPos));
        Assert.Equal(Content.BlockId(BaseBlocks.GlassId), world.GetBlock(pos));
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
