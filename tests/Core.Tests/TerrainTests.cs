using System.Diagnostics;
using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Xunit.Abstractions;

namespace Automs.Core.Tests;

public class TerrainTests(ITestOutputHelper output)
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private static readonly WorldSettings Settings = new() { Seed = 12345 };
    private static readonly TerrainGenerator Generator = new(Settings, Content);
    private static readonly ushort Dripstone = Content.BlockId(BaseBlocks.DripstoneId);

    /// <summary>Chunks across the surface, the stone layer and the deep, several hundred metres apart.</summary>
    public static TheoryData<int, int, int> Chunks()
    {
        var data = new TheoryData<int, int, int>();
        foreach (var (x, z) in new[] { (0, 0), (37, -12), (-60, 41), (120, 95), (-150, -130) })
        {
            var surface = Generator.SurfaceHeight(x * 16 + 8, z * 16 + 8);
            data.Add(x, Math.DivRem(surface, 16).Quotient - (surface < 0 ? 1 : 0), z);
            data.Add(x, -3, z);  // −48 m
            data.Add(x, -12, z); // −192 m
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Chunks))]
    public void A_chunk_matches_its_cells_one_by_one(int cx, int cy, int cz)
    {
        var chunk = Generator.Generate(new ChunkPos(cx, cy, cz));
        for (var y = 0; y < 16; y++)
        for (var z = 0; z < 16; z++)
        for (var x = 0; x < 16; x++)
        {
            var (id, shape) = Generator.CellAt(cx * 16 + x, cy * 16 + y, cz * 16 + z);
            var index = chunk.Index(x, y, z);
            Assert.True(id == chunk.Get(index), $"({x}, {y}, {z}): {Content.Blocks.Get(id).Id} by itself, {Content.Blocks.Get(chunk.Get(index)).Id} in the chunk");
            if (id == Dripstone) // trees' branch shapes come from the tree generator, not these lookups
                Assert.Equal(shape, chunk.Shapes?[index] ?? 0);
        }
    }

    [Fact]
    public void The_underground_holds_caves_ores_and_kinds_of_rock()
    {
        var counts = new Dictionary<ushort, int>();
        var air = 0;
        for (var cz = -3; cz < 3; cz++)
        for (var cx = -3; cx < 3; cx++)
        for (var cy = -14; cy < -1; cy += 2)
        {
            var chunk = Generator.Generate(new ChunkPos(cx, cy, cz));
            for (var i = 0; i < 16 * 16 * 16; i++)
            {
                var id = chunk.Get(i);
                counts[id] = counts.GetValueOrDefault(id) + 1;
                air += id == GameContent.Air ? 1 : 0;
            }
        }
        var total = counts.Values.Sum();
        foreach (var (id, n) in counts.OrderByDescending(p => p.Value))
            output.WriteLine($"{Content.Blocks.Get(id).Id,-28} {n,8} {100.0 * n / total,6:0.00}%");
        Assert.InRange(100.0 * air / total, 2, 25); // caves, but mostly rock
        foreach (var id in new[] { BaseBlocks.CoalOreId, BaseBlocks.CopperOreId, BaseBlocks.IronOreId, BaseBlocks.ZincOreId, BaseBlocks.GraniteId, BaseBlocks.LimestoneId, BaseBlocks.GravelId, BaseBlocks.DripstoneId })
            Assert.True(counts.GetValueOrDefault(Content.BlockId(id)) > 0, $"no {id}");
    }

    [Fact]
    public void Slopes_are_not_all_single_steps()
    {
        // The old ground was a height per column, so every slope was a stair of 1 m steps. Now there
        // are cliffs (drops of several metres) and overhangs (air under ground).
        int drops = 0, overhangs = 0;
        for (var z = -800; z < 800; z += 7)
        for (var x = -800; x < 800; x += 7)
        {
            var here = Generator.SurfaceHeight(x, z);
            if (Math.Abs(Generator.SurfaceHeight(x + 1, z) - here) >= 4)
                drops++;
            for (var y = here - 1; y > here - 12; y--)
                if (Generator.BlockAt(x, y, z) == GameContent.Air && Generator.BlockAt(x, y - 1, z) != GameContent.Air)
                {
                    overhangs++;
                    break;
                }
        }
        output.WriteLine($"{drops} drops of 4 m or more, {overhangs} columns with air under the top");
        Assert.True(drops > 50);
        Assert.True(overhangs > 50);
    }

    [Fact]
    public void Generating_is_quick_enough()
    {
        var generator = new TerrainGenerator(new WorldSettings { Seed = 99 }, Content);
        generator.Generate(new ChunkPos(50, 0, 50)); // warm up
        var watch = Stopwatch.StartNew();
        var n = 0;
        for (var cz = 0; cz < 4; cz++)
        for (var cx = 0; cx < 4; cx++)
        for (var cy = -6; cy <= 3; cy++, n++)
            generator.Generate(new ChunkPos(cx, cy, cz));
        var each = watch.Elapsed.TotalMilliseconds / n;
        output.WriteLine($"{each:0.00} ms a chunk");
        Assert.True(each < 40, $"{each:0.00} ms a chunk");
    }
}
