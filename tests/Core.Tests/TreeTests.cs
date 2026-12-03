using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class TreeTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    [Fact]
    public void Trees_grow_and_chunks_agree_with_block_queries_across_borders()
    {
        var settings = new WorldSettings { Seed = 99 };
        var generator = new TerrainGenerator(settings, Content);
        var topology = new WorldTopology(settings);
        var logs = new[] { Content.BlockId(BaseBlocks.OakLogId), Content.BlockId(BaseBlocks.PineLogId) };
        var leaves = new[] { Content.BlockId(BaseBlocks.OakLeavesId), Content.BlockId(BaseBlocks.PineLeavesId) };

        var logCount = 0;
        var leafCount = 0;
        for (var cx = -3; cx <= 2; cx++)
        for (var cz = -3; cz <= 2; cz++)
        {
            var surface = generator.SurfaceHeight(cx * 16 + 8, cz * 16 + 8);
            var cy = topology.ChunkOf(new BlockPos(0, surface, 0)).Y;
            for (var dy = 0; dy <= 1; dy++)
            {
                var chunk = generator.Generate(new ChunkPos(cx, cy + dy, cz));
                for (var x = 0; x < 16; x++)
                for (var y = 0; y < 16; y++)
                for (var z = 0; z < 16; z++)
                {
                    var id = chunk.Get(x, y, z);
                    var wx = cx * 16 + x;
                    var wy = (cy + dy) * 16 + y;
                    var wz = cz * 16 + z;
                    Assert.Equal(generator.BlockAt(wx, wy, wz), id);
                    if (logs.Contains(id)) logCount++;
                    if (leaves.Contains(id)) leafCount++;
                }
            }
        }
        Assert.True(logCount > 10, $"only {logCount} log blocks");
        Assert.True(leafCount > logCount, $"only {leafCount} leaf blocks");
    }

    [Fact]
    public void Leaves_drop_nothing_and_logs_drop_themselves()
    {
        Assert.Equal(GameContent.NoItem, Content.DropOf(Content.BlockId(BaseBlocks.OakLeavesId)));
        Assert.Equal(Content.ItemId(BaseBlocks.OakLogId), Content.DropOf(Content.BlockId(BaseBlocks.OakLogId)));
        Assert.Equal(3f, Content.Block(Content.BlockId(BaseBlocks.OakLogId)).BreakSeconds);
    }
}
