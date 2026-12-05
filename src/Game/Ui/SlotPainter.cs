using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.World;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Ui;

/// <summary>
/// Draws inventory slots and item icons. Placeholder look until the real UI art exists:
/// block items show as a small shaded cube, other items as a colored tile.
/// </summary>
public static class SlotPainter
{
    public static readonly Color SlotColor = new(0.12f, 0.12f, 0.14f, 0.82f);
    public static readonly Color SlotBorder = new(0.45f, 0.45f, 0.5f, 0.9f);
    public static readonly Color SelectedBorder = new(1f, 1f, 1f, 1f);
    public static readonly Color LockedColor = new(0.55f, 0.35f, 0.12f, 0.85f);
    public static readonly Color HoverColor = new(1f, 1f, 1f, 0.12f);

    public static void DrawSlot(CanvasItem canvas, Rect2 rect, bool selected = false, bool locked = false, bool hovered = false)
    {
        canvas.DrawRect(rect, locked ? LockedColor : SlotColor);
        if (hovered)
            canvas.DrawRect(rect, HoverColor);
        canvas.DrawRect(rect, selected ? SelectedBorder : SlotBorder, filled: false, width: selected ? 3 : 1);
    }

    public static void DrawStack(CanvasItem canvas, Rect2 rect, ItemStack stack, GameContent content)
    {
        if (stack.IsEmpty)
            return;
        DrawIcon(canvas, rect.GetCenter(), rect.Size.X * 0.3f, stack.Item, content);
        if (content.Item(stack.Item).Measured)
        {
            // Whole 1 m blocks as a number, the part-block left over as a bar under it.
            var blocks = stack.Count / Grid.CellsPerBlock;
            var cells = stack.Count % Grid.CellsPerBlock;
            if (cells > 0)
                DrawFill(canvas, rect, (float)cells / Grid.CellsPerBlock);
            if (blocks > 1 || (blocks == 1 && cells > 0))
                DrawCount(canvas, rect, blocks.ToString(), raised: cells > 0);
        }
        else if (stack.Count > 1)
        {
            DrawCount(canvas, rect, stack.Count.ToString());
        }
    }

    public static void DrawIcon(CanvasItem canvas, Vector2 c, float s, int item, GameContent content)
    {
        var (r, g, b) = content.Item(item).Color;
        var color = new Color(r, g, b);
        if (content.BlockOf(item) < 0)
        {
            canvas.DrawRect(new Rect2(c - new Vector2(s, s) * 0.8f, new Vector2(s, s) * 1.6f), color);
            return;
        }
        var w = s * 0.87f;
        var block = (ushort)content.BlockOf(item);
        var atlas = BlockTextureAtlas.For(content);
        Vector2[] top = [new(c.X, c.Y - s), new(c.X + w, c.Y - s / 2), c, new(c.X - w, c.Y - s / 2)];
        Vector2[] left = [new(c.X - w, c.Y - s / 2), c, new(c.X, c.Y + s), new(c.X - w, c.Y + s / 2)];
        Vector2[] right = [c, new(c.X + w, c.Y - s / 2), new(c.X + w, c.Y + s / 2), new(c.X, c.Y + s)];
        Face(canvas, top, atlas.Face(block, 0), color, 1f, [new(0, 0), new(1, 0), new(1, 1), new(0, 1)]);
        Face(canvas, left, atlas.Face(block, 1), color, 0.8f, [new(0, 0), new(1, 0), new(1, 1), new(0, 1)]);
        Face(canvas, right, atlas.Face(block, 1), color, 0.6f, [new(0, 0), new(1, 0), new(1, 1), new(0, 1)]);
    }

    /// <summary>One cube face: textured and shaded if the block has a texture, else flat color.</summary>
    private static void Face(CanvasItem canvas, Vector2[] points, Texture2D? texture, Color color, float light, Vector2[] uvs)
    {
        if (texture is null)
        {
            canvas.DrawColoredPolygon(points, light >= 1f ? color.Lightened(0.25f) : color.Darkened(1f - light));
            return;
        }
        var shade = new Color(light, light, light);
        canvas.DrawPolygon(points, new[] { shade, shade, shade, shade }, uvs, texture);
    }

    private static void DrawCount(CanvasItem canvas, Rect2 rect, string text, bool raised = false)
    {
        var font = ThemeDB.FallbackFont;
        const int size = 15;
        var position = new Vector2(rect.Position.X, rect.End.Y - (raised ? 9 : 4));
        canvas.DrawStringOutline(font, position, text, HorizontalAlignment.Right, rect.Size.X - 4, size, 4, Colors.Black);
        canvas.DrawString(font, position, text, HorizontalAlignment.Right, rect.Size.X - 4, size, Colors.White);
    }

    /// <summary>A thin bar along the bottom of a slot, filled to <paramref name="fraction"/>: how much of a block a part-block is.</summary>
    private static void DrawFill(CanvasItem canvas, Rect2 rect, float fraction)
    {
        var bar = new Rect2(rect.Position.X + 4, rect.End.Y - 7, rect.Size.X - 8, 4);
        canvas.DrawRect(bar, new Color(0, 0, 0, 0.85f));
        canvas.DrawRect(new Rect2(bar.Position + Vector2.One, new Vector2((bar.Size.X - 2) * Math.Clamp(fraction, 0.03f, 1f), bar.Size.Y - 2)), new Color(0.9f, 0.9f, 0.9f));
    }

    /// <summary>"base:deepslate_bricks" → "Deepslate bricks" (until names are translated text).</summary>
    public static string DisplayName(int item, GameContent content)
    {
        var path = content.Items.Get(item).Id.Path.Replace('_', ' ').Replace('/', ' ');
        return path.Length == 0 ? path : char.ToUpperInvariant(path[0]) + path[1..];
    }

    public static void DrawLabel(CanvasItem canvas, Vector2 position, string text, int size = 16)
    {
        var font = ThemeDB.FallbackFont;
        canvas.DrawStringOutline(font, position, text, HorizontalAlignment.Left, -1, size, 5, Colors.Black);
        canvas.DrawString(font, position, text, HorizontalAlignment.Left, -1, size, Colors.White);
    }
}
