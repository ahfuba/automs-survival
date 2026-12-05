using Automs.Core.Content;
using Automs.Core.Ids;
using Automs.Core.Items;
using Automs.Core.Tags;

namespace Automs.Core.Crafting;

/// <summary>
/// What a recipe slot accepts: one item, or any item in a tag (<c>#base:planks</c>). A count
/// after a star (<c>base:oak_log*64</c>, 1 m³) means that many must be in the slot, and that many are
/// used. Counts apply to shaped recipes; shapeless ones take one of each.
/// </summary>
public readonly record struct Ingredient(string Text)
{
    public bool IsTag => Text.StartsWith('#');

    /// <summary>The item or tag, without the count.</summary>
    public string Name => Text.IndexOf('*') is var star and >= 0 ? Text[..star] : Text;

    /// <summary>How many the slot needs (1 unless given).</summary>
    public int Count => Text.IndexOf('*') is var star and >= 0 && int.TryParse(Text[(star + 1)..], out var n) && n > 0 ? n : 1;

    public override string ToString() => Text;
}

/// <summary>
/// A crafting-grid recipe. Shaped recipes care about the arrangement (but not where in the grid
/// it sits, and a left–right mirror also counts); shapeless recipes only about what is there.
/// </summary>
/// <remarks>Defined in code for now; the same structure will be read from data files.</remarks>
public sealed class Recipe
{
    private HashSet<int>[] _accepts = [];

    private Recipe(bool shaped, int width, int height, Ingredient?[] slots, ResourceId result, int count)
    {
        Shaped = shaped;
        Width = width;
        Height = height;
        Slots = slots;
        Result = result;
        ResultCount = count;
    }

    public bool Shaped { get; }
    public int Width { get; }
    public int Height { get; }

    /// <summary>Shaped: the pattern row by row (null = must be empty). Shapeless: the ingredient list.</summary>
    public IReadOnlyList<Ingredient?> Slots { get; }

    public ResourceId Result { get; }
    public int ResultCount { get; }
    public int ResultItem { get; private set; } = -1;

    /// <summary>
    /// A shaped recipe from rows of symbols, for example <c>["##", "ll"]</c> with a key mapping
    /// each symbol to an item or tag. A space is an empty cell.
    /// </summary>
    public static Recipe ShapedFrom(string[] rows, IReadOnlyDictionary<char, string> key, string result, int count = 1)
    {
        var height = rows.Length;
        var width = rows.Max(r => r.Length);
        if (height is < 1 or > 3 || width is < 1 or > 3)
            throw new ArgumentException("A shaped recipe is 1–3 cells wide and tall.");
        var slots = new Ingredient?[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var c = x < rows[y].Length ? rows[y][x] : ' ';
            slots[x + y * width] = c == ' ' ? null : new Ingredient(key[c]);
        }
        return new Recipe(true, width, height, slots, ResourceId.Parse(result), count);
    }

    public static Recipe ShapelessFrom(string[] ingredients, string result, int count = 1)
    {
        if (ingredients.Length is < 1 or > 9)
            throw new ArgumentException("A shapeless recipe has 1–9 ingredients.");
        return new Recipe(false, 0, 0, ingredients.Select(i => (Ingredient?)new Ingredient(i)).ToArray(),
            ResourceId.Parse(result), count);
    }

    /// <summary>Resolves items and tags to runtime IDs. Called once content is frozen; returns problems.</summary>
    internal IEnumerable<string> Resolve(GameContent content)
    {
        if (content.Items.TryGet(Result, out var result))
            ResultItem = result.RuntimeId;
        else
            yield return $"its result {Result} is not an item";

        _accepts = new HashSet<int>[Slots.Count];
        for (var i = 0; i < Slots.Count; i++)
        {
            _accepts[i] = [];
            if (Slots[i] is not { } ingredient)
                continue;
            if (ingredient.IsTag)
            {
                var tag = TagKey.Parse(ingredient.Name);
                foreach (var entry in content.ItemTags.Get(tag))
                    _accepts[i].Add(entry.RuntimeId);
                if (_accepts[i].Count == 0)
                    yield return $"tag {ingredient} has no items";
            }
            else if (ResourceId.TryParse(ingredient.Name, out var id) && content.Items.TryGet(id, out var item))
                _accepts[i].Add(item.RuntimeId);
            else
                yield return $"ingredient {ingredient} is not an item";
        }
    }

    /// <summary>
    /// Whether a grid matches. <paramref name="grid"/> is <paramref name="size"/> × <paramref name="size"/>,
    /// row by row.
    /// </summary>
    public bool Matches(ReadOnlySpan<ItemStack> grid, int size) => Shaped ? MatchesShaped(grid, size) : MatchesShapeless(grid);

    private bool MatchesShaped(ReadOnlySpan<ItemStack> grid, int size)
    {
        // The bounding box of what is in the grid must be exactly the pattern's size.
        int minX = size, minY = size, maxX = -1, maxY = -1;
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            if (grid[x + y * size].IsEmpty)
                continue;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        if (maxX < 0 || maxX - minX + 1 != Width || maxY - minY + 1 != Height)
            return false;
        return MatchesAt(grid, size, minX, minY, mirror: false) || MatchesAt(grid, size, minX, minY, mirror: true);
    }

    private bool MatchesAt(ReadOnlySpan<ItemStack> grid, int size, int left, int top, bool mirror)
    {
        for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
        {
            var slot = (mirror ? Width - 1 - x : x) + y * Width;
            var stack = grid[left + x + (top + y) * size];
            if (Slots[slot] is not { } ingredient ? !stack.IsEmpty
                : stack.IsEmpty || !_accepts[slot].Contains(stack.Item) || stack.Count < ingredient.Count)
                return false;
        }
        return true;
    }

    /// <summary>
    /// How many items crafting once takes from each grid cell (same layout as the grid).
    /// Only call on a grid the recipe <see cref="Matches"/>.
    /// </summary>
    public int[] Uses(ReadOnlySpan<ItemStack> grid, int size)
    {
        var uses = new int[grid.Length];
        if (!Shaped)
        {
            for (var i = 0; i < grid.Length; i++)
                uses[i] = grid[i].IsEmpty ? 0 : 1;
            return uses;
        }
        int minX = size, minY = size;
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            if (grid[x + y * size].IsEmpty)
                continue;
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
        }
        var mirror = !MatchesAt(grid, size, minX, minY, mirror: false);
        for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
            if (Slots[(mirror ? Width - 1 - x : x) + y * Width] is { } ingredient)
                uses[minX + x + (minY + y) * size] = ingredient.Count;
        return uses;
    }

    private bool MatchesShapeless(ReadOnlySpan<ItemStack> grid)
    {
        var items = new List<int>();
        foreach (var stack in grid)
            if (!stack.IsEmpty)
                items.Add(stack.Item);
        if (items.Count != Slots.Count)
            return false;
        // Assign grid items to ingredients; tags can overlap, so try alternatives (at most 9 items).
        var used = new bool[Slots.Count];
        return Assign(items, 0, used);
    }

    private bool Assign(List<int> items, int index, bool[] used)
    {
        if (index == items.Count)
            return true;
        for (var i = 0; i < Slots.Count; i++)
        {
            if (used[i] || !_accepts[i].Contains(items[index]))
                continue;
            used[i] = true;
            if (Assign(items, index + 1, used))
                return true;
            used[i] = false;
        }
        return false;
    }
}
