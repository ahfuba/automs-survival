using Automs.Core.Content;

namespace Automs.Core.World.Generation;

/// <summary>
/// Turns the world seed into terrain. Fully deterministic: the same seed and position always
/// give the same block, on any machine and in any order. That lets clients generate far
/// terrain themselves and lets the server answer "is there ground here?" without loading
/// a chunk. Thread-safe.
/// </summary>
/// <remarks>
/// <para>Works in cells (see <see cref="Grid"/>); shapes and depths are defined in metres, so the
/// landscape keeps its size whatever the grid, and slopes come out as one-cell steps.</para>
/// <para>Layers (top to bottom): surface (a cell of grass, or sand, over a few metres of dirt),
/// stone (the bulk), deepslate (blending in around −160 m), bedrock (the bottom few metres).
/// Trees on top come from <see cref="TreeGenerator"/>. Caves, ores, biomes and water come later.</para>
/// </remarks>
public sealed class TerrainGenerator
{
    /// <summary>No terrain is ever generated above this height (cells; 200 m), so chunks above it are skipped as empty.</summary>
    public const int MaxTerrainHeight = 200 * Grid.CellsPerMeter;

    private const int DeepslateLevel = -160 * Grid.CellsPerMeter;
    private const int DeepslateBlend = 8 * Grid.CellsPerMeter;
    private const int BedrockThickness = 4 * Grid.CellsPerMeter;
    private const int BeachHeight = 1 * Grid.CellsPerMeter; // sand up to this far above sea level

    private readonly WorldSettings _settings;
    private readonly ulong _seed;
    private readonly PerlinNoise _continents;
    private readonly PerlinNoise _hills;
    private readonly PerlinNoise _ridges;
    private readonly PerlinNoise _detail;

    private readonly ushort _grass, _dirt, _sand, _stone, _deepslate, _bedrock;

    public TerrainGenerator(WorldSettings settings, GameContent content)
    {
        _settings = settings;
        _seed = Hashing.Derive(settings.Seed, 0x7E44A1);
        _continents = new PerlinNoise(Hashing.Derive(settings.Seed, 1));
        _hills = new PerlinNoise(Hashing.Derive(settings.Seed, 2));
        _ridges = new PerlinNoise(Hashing.Derive(settings.Seed, 3));
        _detail = new PerlinNoise(Hashing.Derive(settings.Seed, 4));

        _grass = content.BlockId(BaseBlocks.GrassId);
        _dirt = content.BlockId(BaseBlocks.DirtId);
        _sand = content.BlockId(BaseBlocks.SandId);
        _stone = content.BlockId(BaseBlocks.StoneId);
        _deepslate = content.BlockId(BaseBlocks.DeepslateId);
        _bedrock = content.BlockId(BaseBlocks.BedrockId);
        Trees = new TreeGenerator(settings, content, this);
    }

    public TreeGenerator Trees { get; }

    /// <summary>The Y of the topmost solid cell in a column (cells in, cell out).</summary>
    public int SurfaceHeight(int x, int z)
    {
        // Shaped in metres.
        double mx = x * (double)Grid.CellSize, mz = z * (double)Grid.CellSize;
        double continent = _continents.Fbm2(mx * 0.0012, mz * 0.0012, 4);
        double hills = _hills.Fbm2(mx * 0.008, mz * 0.008, 4);
        double ridge = 1 - Math.Abs(_ridges.Fbm2(mx * 0.0025, mz * 0.0025, 5));
        ridge *= ridge;
        double mountains = SmoothStep(0.05, 0.55, continent);
        double hilliness = 0.35 + 0.65 * SmoothStep(-0.3, 0.3, continent);

        double meters = 6 + continent * 30 + hills * 10 * hilliness + ridge * mountains * 140;
        return Math.Min(_settings.SeaLevel + (int)Math.Floor(meters * Grid.CellsPerMeter), MaxTerrainHeight);
    }

    /// <summary>The generated block at one position (ignores player edits).</summary>
    public ushort BlockAt(int x, int y, int z)
    {
        if (y < _settings.MinY || y >= _settings.MaxY)
            return GameContent.Air;
        var height = SurfaceHeight(x, z);
        if (y > height)
            return y <= height + Trees.MaxHeight ? Trees.BlockAt(x, y, z) : GameContent.Air;
        return ColumnBlock(x, y, z, height, SurfaceDepth(x, z), DeepslateTop(x, z));
    }

    public Chunk Generate(ChunkPos pos)
    {
        var size = _settings.ChunkSize;
        var chunk = new Chunk(pos, size);
        int minY = pos.Y * size, maxY = minY + size - 1;
        if (minY > MaxTerrainHeight + Trees.MaxHeight || maxY < _settings.MinY || minY >= _settings.MaxY)
            return chunk; // all air, nothing to compute
        if (maxY < DeepslateLevel - 4 * DeepslateBlend && minY >= _settings.MinY + BedrockThickness)
            return Chunk.Filled(pos, size, _deepslate); // deep down: deepslate all through

        int baseX = pos.X * size, baseZ = pos.Z * size;
        Span<int> heights = stackalloc int[size * size];
        var highest = int.MinValue;
        for (var z = 0; z < size; z++)
        for (var x = 0; x < size; x++)
        {
            var h = SurfaceHeight(baseX + x, baseZ + z);
            heights[x + z * size] = h;
            highest = Math.Max(highest, h);
        }
        if (minY > highest + Trees.MaxHeight)
            return chunk;

        if (minY <= highest)
            FillTerrain(chunk, heights, baseX, baseZ, minY, maxY);
        PlaceTrees(chunk, baseX, baseZ, minY, maxY);
        chunk.CompactAfterGeneration();
        return chunk;
    }

    private void FillTerrain(Chunk chunk, ReadOnlySpan<int> heights, int baseX, int baseZ, int minY, int maxY)
    {
        var size = _settings.ChunkSize;
        var cells = chunk.AllocateForGeneration();
        for (var z = 0; z < size; z++)
        for (var x = 0; x < size; x++)
        {
            int wx = baseX + x, wz = baseZ + z;
            var height = heights[x + z * size];
            if (minY > height)
                continue;
            var depth = SurfaceDepth(wx, wz);
            var deepslateTop = DeepslateTop(wx, wz);
            var top = Math.Min(maxY, height);
            for (var wy = minY; wy <= top; wy++)
                cells[chunk.Index(x, wy - minY, z)] = ColumnBlock(wx, wy, wz, height, depth, deepslateTop);
        }
    }

    /// <summary>Adds the parts of any trees (rooted here or next door) that fall in this chunk.</summary>
    private void PlaceTrees(Chunk chunk, int baseX, int baseZ, int minY, int maxY)
    {
        var size = _settings.ChunkSize;
        Trees.ForEachBlock(baseX, minY, baseZ, baseX + size - 1, maxY, baseZ + size - 1, (x, y, z, id, rotation, shape) =>
        {
            var cells = chunk.AllocateForGeneration();
            var index = chunk.Index(x - baseX, y - minY, z - baseZ);
            var existing = cells[index];
            if (existing != GameContent.Air && !IsTreeBlock(existing))
                return; // never carve into terrain
            var result = Trees.Combine(existing, id);
            if (result == existing && existing != GameContent.Air)
                return;
            cells[index] = result;
            if (rotation != 0 || chunk.Rotations is not null)
                chunk.AllocateRotationsForGeneration()[index] = rotation;
            if (shape != 0 || chunk.Shapes is not null)
                chunk.AllocateShapesForGeneration()[index] = shape;
        });
    }

    private bool IsTreeBlock(ushort id) => id != _grass && id != _dirt && id != _sand && id != _stone && id != _deepslate && id != _bedrock;

    private ushort ColumnBlock(int x, int y, int z, int height, int surfaceDepth, int deepslateTop)
    {
        if (y > height)
            return GameContent.Air;

        var fromBottom = y - _settings.MinY;
        if (fromBottom == 0 || (fromBottom < BedrockThickness &&
            Hashing.Random01(_seed, x, y, z, 0xBED) < 1.0 - (double)fromBottom / BedrockThickness))
            return _bedrock;

        var beach = height <= _settings.SeaLevel + BeachHeight;
        var fromTop = height - y;
        if (fromTop == 0)
            return beach ? _sand : _grass;
        if (fromTop <= surfaceDepth)
            return beach ? _sand : _dirt;

        if (y < deepslateTop - DeepslateBlend)
            return _deepslate;
        if (y <= deepslateTop + DeepslateBlend)
        {
            // Gradual blend: more deepslate the deeper you go through the boundary zone.
            var chance = (deepslateTop + DeepslateBlend - y) / (2.0 * DeepslateBlend);
            return Hashing.Random01(_seed, x, y, z, 0xDEE9) < chance ? _deepslate : _stone;
        }
        return _stone;
    }

    /// <summary>How deep the soil goes under the surface: 3–6 m, in cells.</summary>
    private int SurfaceDepth(int x, int z) =>
        (int)((3 + (_detail.Noise2(x * Grid.CellSize * 0.1, z * Grid.CellSize * 0.1) + 1) * 1.5) * Grid.CellsPerMeter);

    private int DeepslateTop(int x, int z) =>
        DeepslateLevel + (int)(_detail.Noise2(x * Grid.CellSize * 0.03 + 500, z * Grid.CellSize * 0.03) * 6 * Grid.CellsPerMeter);

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
