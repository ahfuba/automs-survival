using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.World;
using Automs.Game.Net;
using Automs.Game.Player;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Ui;

/// <summary>
/// The inventory screen (E), with a 2 × 2 crafting grid; at a workbench, a 3 × 3 one. Mouse
/// handling follows Minecraft's, plus sorting and locked slots.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Left click: take, put or swap a whole stack. Right click: take half, or put one.</item>
/// <item>Drag while holding a stack: left splits it evenly, right puts one in each slot.</item>
/// <item>Shift-click: send to hotbar / main inventory. Double-click: gather that item.</item>
/// <item>1–9 over a slot: swap with that hotbar slot. Q over a slot: throw one (Ctrl: all).</item>
/// <item>Alt-click: lock a slot (pickups, sorting and shift-click leave it alone). R: sort.</item>
/// <item>Click outside the panel: throw what you hold (right: just one).</item>
/// <item>Click the crafting result to craft one; shift-click to craft as many as possible.</item>
/// </list>
/// Every action goes through <see cref="NetSession.Act"/>, so it works the same online.
/// </remarks>
public partial class InventoryScreen : Control
{
    private const float S = Hud.SlotSize;
    private const float Gap = Hud.SlotGap;
    private const float Pad = 14;
    private const int Columns = Inventory.HotbarSize;
    private const float WorkbenchRange = 8f; // walk farther than this and the workbench screen closes

    private readonly PlayerController _player;
    private readonly NetSession _net;
    private readonly GameContent _content;
    private readonly List<(Rect2 Rect, int Slot, int PaletteItem)> _cells = [];
    private Rect2 _panel;
    private Rect2 _sortButton;
    private (MouseButton Button, List<int> Slots)? _drag;
    private bool _wasCreative;
    private Vector2 _laidOutFor;
    private int _shownVersion = -1;
    private int _laidOutCraftSize;
    private BlockPos? _workbench;
    private Vector2 _arrow;

    public InventoryScreen(PlayerController player, NetSession net, GameContent content)
    {
        _player = player;
        _net = net;
        _content = content;
    }

    public InventoryScreen() : this(null!, null!, null!) { }

    public bool IsOpen => Visible;

    public override void _Ready()
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        Visible = false;
    }

    /// <summary>Opens the inventory, with the 3 × 3 grid if a workbench is given.</summary>
    public void Open(BlockPos? workbench = null)
    {
        _workbench = workbench;
        _net.Act(workbench is { } p
            ? new InventoryAction(InventoryActionKind.OpenCrafting, 0, 3, [p.X, p.Y, p.Z])
            : new InventoryAction(InventoryActionKind.OpenCrafting, 0, 2));
        Visible = true;
        _player.InputBlocked = true;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        Layout();
    }

    public void Close()
    {
        _net.Act(new InventoryAction(InventoryActionKind.CloseCrafting));
        _drag = null;
        _workbench = null;
        Visible = false;
        _player.InputBlocked = false;
        Input.MouseMode = Input.MouseModeEnum.Captured;
    }

    /// <summary>Works out where every cell goes: creative palette (if creative), crafting, main grid, then hotbar.</summary>
    private void Layout()
    {
        _cells.Clear();
        Position = Vector2.Zero;
        Size = GetViewportRect().Size;
        _laidOutFor = Size;
        var creative = _net.LocalCreative;
        _wasCreative = creative;
        var palette = creative ? _content.Items.Select(e => e.RuntimeId).ToList() : [];
        var paletteRows = (palette.Count + Columns - 1) / Columns;
        var craft = _net.LocalInventory.CraftSize;
        _laidOutCraftSize = craft;

        var gridWidth = Columns * S + (Columns - 1) * Gap;
        var height = Pad + 24 + (paletteRows > 0 ? paletteRows * (S + Gap) + 24 : 0) + craft * (S + Gap) + 16 +
                     3 * (S + Gap) + 10 + S + Pad;
        var size = new Vector2(gridWidth + 2 * Pad, height);
        _panel = new Rect2((Size - size) / 2, size);

        var y = _panel.Position.Y + Pad + 24;
        var x0 = _panel.Position.X + Pad;
        for (var i = 0; i < palette.Count; i++)
            _cells.Add((Cell(x0, y, i % Columns, i / Columns), -1, palette[i]));
        if (paletteRows > 0)
            y += paletteRows * (S + Gap) + 24;

        // Crafting: the grid from the third column, then an arrow, then the result beside its middle row.
        const int gridColumn = 2;
        for (var row = 0; row < craft; row++)
        for (var column = 0; column < craft; column++)
            _cells.Add((Cell(x0, y, gridColumn + column, row), Inventory.CraftSlot(column, row), -1));
        var middle = (craft - 1) / 2f;
        _arrow = Cell(x0, y + middle * (S + Gap), gridColumn + craft, 0).GetCenter();
        _cells.Add((Cell(x0, y + middle * (S + Gap), gridColumn + craft + 1, 0), Inventory.ResultSlot, -1));
        y += craft * (S + Gap) + 16;
        for (var i = 0; i < Inventory.MainSize; i++)
            _cells.Add((Cell(x0, y, i % Columns, i / Columns), Inventory.HotbarSize + i, -1));
        y += 3 * (S + Gap) + 10;
        for (var i = 0; i < Inventory.HotbarSize; i++)
            _cells.Add((Cell(x0, y, i, 0), i, -1));

        _sortButton = new Rect2(_panel.End.X - Pad - 90, _panel.Position.Y + 8, 90, 22);
        QueueRedraw();
    }

    private static Rect2 Cell(float x0, float y0, int column, int row) =>
        new(x0 + column * (S + Gap), y0 + row * (S + Gap), S, S);

    private (Rect2 Rect, int Slot, int PaletteItem)? CellAt(Vector2 point)
    {
        foreach (var cell in _cells)
            if (cell.Rect.HasPoint(point))
                return cell;
        return null;
    }

    private void Act(InventoryActionKind kind, int slot = 0, int arg = 0, int[]? slots = null) =>
        _net.Act(new InventoryAction(kind, slot, arg, slots));

    public override void _Input(InputEvent @event)
    {
        if (!Visible)
        {
            if (@event is InputEventKey { Keycode: Key.E, Pressed: true, Echo: false } && _player.TerrainReady && !_player.Carrying)
            {
                Open();
                GetViewport().SetInputAsHandled();
            }
            return;
        }

        switch (@event)
        {
            case InputEventKey { Pressed: true, Echo: false } key:
                HandleKey(key);
                GetViewport().SetInputAsHandled();
                break;
            case InputEventMouseButton mouse when mouse.ButtonIndex is MouseButton.Left or MouseButton.Right:
                HandleMouseButton(mouse);
                GetViewport().SetInputAsHandled();
                break;
            case InputEventMouseMotion motion when _drag is { } drag:
                if (CellAt(motion.Position) is { Slot: >= 0 } over && over.Slot != Inventory.ResultSlot && !drag.Slots.Contains(over.Slot))
                    drag.Slots.Add(over.Slot);
                QueueRedraw();
                break;
            case InputEventMouseMotion:
                QueueRedraw();
                break;
        }
    }

    private void HandleKey(InputEventKey key)
    {
        if (key.Keycode is Key.E or Key.Escape)
        {
            Close();
            return;
        }
        if (key.Keycode == Key.R)
        {
            Act(InventoryActionKind.Sort);
            return;
        }
        if (CellAt(GetLocalMousePosition()) is not { Slot: >= 0 } hovered || hovered.Slot == Inventory.ResultSlot)
            return;
        if (key.Keycode >= Key.Key1 && key.Keycode <= Key.Key9)
            Act(InventoryActionKind.SwapHotbar, hovered.Slot, (int)(key.Keycode - Key.Key1));
        else if (key.Keycode == Key.Q)
            Act(InventoryActionKind.Drop, hovered.Slot, key.CtrlPressed ? 1 : 0);
    }

    private void HandleMouseButton(InputEventMouseButton mouse)
    {
        var right = mouse.ButtonIndex == MouseButton.Right ? 1 : 0;
        var cell = CellAt(mouse.Position);
        var inventory = _net.LocalInventory;

        if (!mouse.Pressed)
        {
            // Releasing ends a drag: one slot is a plain click, several share the stack out.
            if (_drag is { } drag && drag.Button == mouse.ButtonIndex)
            {
                _drag = null;
                if (drag.Slots.Count == 1)
                    Act(InventoryActionKind.Click, drag.Slots[0], right);
                else if (drag.Slots.Count > 1)
                    Act(InventoryActionKind.Distribute, arg: right, slots: [.. drag.Slots]);
            }
            return;
        }
        if (_drag is not null)
            return; // the other button while dragging

        if (cell is null)
        {
            if (_sortButton.HasPoint(mouse.Position))
                Act(InventoryActionKind.Sort);
            else if (!_panel.HasPoint(mouse.Position) && !inventory.Cursor.IsEmpty)
                Act(InventoryActionKind.DropCursor, arg: right == 1 ? 0 : 1);
            return;
        }

        var (_, slot, paletteItem) = cell.Value;
        if (paletteItem >= 0)
        {
            Act(InventoryActionKind.TakeCreative, right, paletteItem);
            return;
        }
        if (slot == Inventory.ResultSlot)
        {
            // Craft one onto the cursor, or (shift) as many as fit straight into the inventory.
            Act(mouse.ShiftPressed ? InventoryActionKind.QuickMove : InventoryActionKind.Click, slot);
            return;
        }
        if (mouse.DoubleClick && right == 0)
        {
            Act(InventoryActionKind.CollectAll);
            return;
        }
        if (mouse.ShiftPressed && right == 0)
        {
            Act(InventoryActionKind.QuickMove, slot);
            return;
        }
        if (mouse.AltPressed)
        {
            Act(InventoryActionKind.ToggleLock, slot);
            return;
        }
        if (inventory.Cursor.IsEmpty)
            Act(InventoryActionKind.Click, slot, right);
        else
            _drag = (mouse.ButtonIndex, [slot]);
    }

    public override void _Process(double delta)
    {
        if (!Visible)
            return;
        if (_net.LocalCreative != _wasCreative || GetViewportRect().Size != _laidOutFor ||
            _net.LocalInventory.CraftSize != _laidOutCraftSize)
            Layout();
        // Walking away from the workbench (or it being broken) closes the screen.
        if (_workbench is { } bench && (!_net.IsWorkbench(bench) ||
            _player.GlobalPosition.DistanceTo(Cells.Center(bench)) > WorkbenchRange))
            Close();
        if (_net.LocalInventory.Version != _shownVersion)
        {
            _shownVersion = _net.LocalInventory.Version;
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        var inventory = _net.LocalInventory;
        DrawRect(new Rect2(Vector2.Zero, Size), new Color(0, 0, 0, 0.35f));
        DrawRect(_panel, new Color(0.2f, 0.2f, 0.22f, 0.95f));
        DrawRect(_panel, new Color(0.5f, 0.5f, 0.55f), filled: false, width: 2);
        var title = _workbench is not null ? "Workbench" : _net.LocalCreative ? "Creative" : "Inventory";
        SlotPainter.DrawLabel(this, _panel.Position + new Vector2(Pad, Pad + 10), title);
        SlotPainter.DrawLabel(this, _arrow - new Vector2(10, -8), "→", 26);

        DrawRect(_sortButton, new Color(0.3f, 0.3f, 0.34f));
        DrawRect(_sortButton, new Color(0.6f, 0.6f, 0.65f), filled: false);
        SlotPainter.DrawLabel(this, _sortButton.Position + new Vector2(10, 16), "Sort (R)", 14);

        var mouse = GetLocalMousePosition();
        var dragging = _drag?.Slots ?? [];
        foreach (var (rect, slot, paletteItem) in _cells)
        {
            var hovered = rect.HasPoint(mouse) || dragging.Contains(slot);
            if (paletteItem >= 0)
            {
                SlotPainter.DrawSlot(this, rect, hovered: hovered);
                SlotPainter.DrawIcon(this, rect.GetCenter(), S * 0.3f, paletteItem, _content);
                continue;
            }
            var locked = slot < Inventory.TotalSlots && inventory.IsLocked(slot);
            SlotPainter.DrawSlot(this, rect, locked: locked, hovered: hovered, selected: slot == Inventory.ResultSlot);
            SlotPainter.DrawStack(this, rect, StackIn(slot), _content);
        }

        // What the mouse holds, then the name of what it points at.
        if (!inventory.Cursor.IsEmpty)
            SlotPainter.DrawStack(this, new Rect2(mouse - new Vector2(S, S) / 2, S, S), inventory.Cursor, _content);
        else if (CellAt(mouse) is { } cell)
        {
            var under = cell.PaletteItem >= 0 ? ItemStack.Empty : StackIn(cell.Slot);
            var item = cell.PaletteItem >= 0 ? cell.PaletteItem : under.IsEmpty ? -1 : under.Item;
            if (item >= 0)
                SlotPainter.DrawLabel(this, mouse + new Vector2(16, -8), SlotPainter.DisplayName(item, _content));
        }

        SlotPainter.DrawLabel(this, new Vector2(_panel.Position.X, _panel.End.Y + 22),
            "Shift-click move · Right click half/one · Drag to split · Double-click gather · Alt-click lock · 1–9 swap · Q throw", 13);
    }

    /// <summary>What a cell shows: the slot's stack, or for the result cell what the grid would craft.</summary>
    private ItemStack StackIn(int slot) =>
        slot == Inventory.ResultSlot ? _net.LocalInventory.CraftResult(_content) : _net.LocalInventory[slot];
}
