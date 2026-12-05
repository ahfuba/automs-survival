using Automs.Core.Ids;
using Automs.Core.Registries;
using Automs.Core.Tags;
using Automs.Core.World;

namespace Automs.Core.Tests;

public class ResourceIdTests
{
    [Theory]
    [InlineData("base:oak_log", "base", "oak_log")]
    [InlineData("oak_log", "base", "oak_log")]
    [InlineData("some-mod:blocks/copper.gear", "some-mod", "blocks/copper.gear")]
    public void Parses_valid_ids(string text, string ns, string path)
    {
        var id = ResourceId.Parse(text);
        Assert.Equal(ns, id.Namespace);
        Assert.Equal(path, id.Path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Base:oak")]
    [InlineData("base:Oak")]
    [InlineData("base:")]
    [InlineData("base:/oak")]
    [InlineData("base:oak/")]
    [InlineData("base:a//b")]
    [InlineData("a:b:c")]
    [InlineData("base:oak log")]
    public void Rejects_invalid_ids(string text) => Assert.False(ResourceId.TryParse(text, out _));

    [Fact]
    public void Equal_ids_are_equal_and_round_trip()
    {
        var id = ResourceId.Parse("base:stone");
        Assert.Equal(ResourceId.Base("stone"), id);
        Assert.Equal(id, ResourceId.Parse(id.ToString()));
    }
}

public class RegistryTests
{
    private sealed class Thing;

    [Fact]
    public void Registers_and_looks_up_by_id_runtime_id_and_value()
    {
        var registry = new Registry<Thing>(ResourceId.Base("thing"));
        var value = new Thing();
        var entry = registry.Register(ResourceId.Base("a"), value);

        Assert.Same(entry, registry.Get(ResourceId.Base("a")));
        Assert.Same(entry, registry.Get(entry.RuntimeId));
        Assert.True(registry.TryGetEntry(value, out var byValue));
        Assert.Same(entry, byValue);
    }

    [Fact]
    public void Rejects_duplicates_and_registration_after_freeze()
    {
        var registry = new Registry<Thing>(ResourceId.Base("thing"));
        registry.Register(ResourceId.Base("a"), new Thing());

        Assert.Throws<InvalidOperationException>(() => registry.Register(ResourceId.Base("a"), new Thing()));
        registry.Freeze();
        Assert.Throws<InvalidOperationException>(() => registry.Register(ResourceId.Base("b"), new Thing()));
    }
}

public class TagTests
{
    private sealed class Block;

    private static (Registry<Block> Registry, TagSet<Block> Tags) Setup(params string[] ids)
    {
        var registry = new Registry<Block>(ResourceId.Base("block"));
        foreach (var id in ids)
            registry.Register(ResourceId.Parse(id), new Block());
        registry.Freeze();
        return (registry, new TagSet<Block>(registry));
    }

    private static TagEntry[] Entries(params string[] items) => items.Select(i => TagEntry.Parse(i)).ToArray();

    [Fact]
    public void Resolves_nested_tags()
    {
        var (registry, tags) = Setup("base:oak_log", "base:birch_log", "base:stone");
        tags.Define(TagKey.Parse("#base:logs"), Entries("base:oak_log", "base:birch_log"));
        tags.Define(TagKey.Parse("#base:mineable/axe"), Entries("#base:logs"));

        Assert.Empty(tags.Bind());
        var axe = TagKey.Parse("#base:mineable/axe");
        Assert.True(tags.Contains(axe, registry.Get(ResourceId.Base("oak_log"))));
        Assert.False(tags.Contains(axe, registry.Get(ResourceId.Base("stone"))));
    }

    [Fact]
    public void Later_definitions_add_unless_they_replace()
    {
        var (_, tags) = Setup("base:a", "base:b", "base:c");
        var key = TagKey.Parse("#base:t");
        tags.Define(key, Entries("base:a"));
        tags.Define(key, Entries("base:b"));
        Assert.Empty(tags.Bind());
        Assert.Equal(2, tags.Get(key).Count);

        var (_, replaced) = Setup("base:a", "base:b", "base:c");
        replaced.Define(key, Entries("base:a"));
        replaced.Define(key, Entries("base:c"), replace: true);
        Assert.Empty(replaced.Bind());
        Assert.Single(replaced.Get(key));
    }

    [Fact]
    public void Reports_missing_required_entries_but_skips_optional_ones()
    {
        var (_, tags) = Setup("base:a");
        tags.Define(TagKey.Parse("#base:t"), [
            TagEntry.Parse("base:a"),
            TagEntry.Parse("othermod:x", required: false),
            TagEntry.Parse("base:missing"),
        ]);

        var errors = tags.Bind();
        Assert.Single(errors);
        Assert.Contains("base:missing", errors[0]);
    }

    [Fact]
    public void Detects_cycles()
    {
        var (_, tags) = Setup("base:a");
        tags.Define(TagKey.Parse("#base:x"), Entries("#base:y"));
        tags.Define(TagKey.Parse("#base:y"), Entries("#base:x"));
        Assert.Contains(tags.Bind(), e => e.Contains("cycle"));
    }
}

public class WorldTopologyTests
{
    private static readonly WorldSettings Small = new() { ChunkSize = 16, WidthChunks = 4, DepthChunks = 4 }; // 64 × 64 cells

    [Fact]
    public void Bounds_follow_settings()
    {
        var topology = new WorldTopology(Small);
        Assert.True(topology.Contains(new BlockPos(-32, 0, -32)));
        Assert.True(topology.Contains(new BlockPos(31, 2559, 31)));
        Assert.False(topology.Contains(new BlockPos(32, 0, 0)));
        Assert.False(topology.Contains(new BlockPos(0, 2560, 0)));
        Assert.False(topology.Contains(new BlockPos(0, -1025, 0)));
    }

    [Fact]
    public void Chunk_math_floors_negative_coordinates()
    {
        var topology = new WorldTopology(Small);
        Assert.Equal(new ChunkPos(-1, -1, 0), topology.ChunkOf(new BlockPos(-1, -1, 0)));
        Assert.Equal((15, 15, 0), topology.LocalInChunk(new BlockPos(-1, -1, 0)));
        Assert.Equal(new BlockPos(-2, 11, -9), topology.CellAt(-0.5, 2.9, -2.1)); // quarter-metre cells
    }

    [Fact]
    public void Without_wrapping_distance_is_straight()
    {
        var topology = new WorldTopology(Small);
        Assert.Equal(new BlockDelta(62, 0, 0), topology.Delta(new BlockPos(-31, 0, 0), new BlockPos(31, 0, 0)));
    }

    [Fact]
    public void With_wrapping_distance_crosses_the_seam()
    {
        var topology = new WorldTopology(Small with { WrapEastWest = true });
        Assert.Equal(new BlockDelta(-2, 0, 0), topology.Delta(new BlockPos(-31, 0, 0), new BlockPos(31, 0, 0)));
        Assert.Equal(new BlockPos(-32, 0, 0), topology.Canonicalize(new BlockPos(32, 0, 0)));
        Assert.True(topology.Contains(new BlockPos(1000, 0, 0)));
        Assert.Equal(topology.ChunkOf(new BlockPos(-32, 0, 0)), topology.ChunkOf(new BlockPos(32, 0, 0)));
    }
}
