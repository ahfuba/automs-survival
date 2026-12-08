using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Game.Net;
using Automs.Game.Ui;
using Godot;

namespace Automs.Game.Player;

/// <summary>Crosshair, hotbar, the selected item's name, and the "loading terrain" message.</summary>
public partial class Hud : CanvasLayer
{
    public const float SlotSize = 48;
    public const float SlotGap = 4;

    private readonly PlayerController _player;
    private readonly NetSession _net;
    private readonly GameContent _content;
    private Label _status = null!;
    private ColorRect _suffocation = null!;
    private ColorRect _underFluid = null!;
    private HotbarView _hotbar = null!;

    public Hud(PlayerController player, NetSession net, GameContent content)
    {
        _player = player;
        _net = net;
        _content = content;
    }

    public Hud() : this(null!, null!, null!) { }

    public override void _Ready()
    {
        Layer = 2; // above the debug overlay
        var crosshair = new Label
        {
            Text = "+",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        crosshair.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        crosshair.AddThemeFontSizeOverride("font_size", 22);
        AddChild(crosshair);

        _hotbar = new HotbarView(_player, _net, _content);
        _hotbar.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_hotbar);

        _status = new Label
        {
            Text = "Loading terrain…",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _status.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _status.Position += new Vector2(0, 40);
        _status.AddThemeFontSizeOverride("font_size", 20);
        AddChild(_status);

        _underFluid = new ColorRect { Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
        _underFluid.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_underFluid);
        MoveChild(_underFluid, 0); // under the hotbar and crosshair
        _suffocation = new ColorRect { Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
        _suffocation.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_suffocation);

        _notice = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
        };
        _notice.SetAnchorsPreset(Control.LayoutPreset.TopWide);
        _notice.Position += new Vector2(0, 24);
        _notice.AddThemeFontSizeOverride("font_size", 18);
        _notice.AddThemeColorOverride("font_outline_color", Colors.Black);
        _notice.AddThemeConstantOverride("outline_size", 6);
        AddChild(_notice);
        _player.Notice += text =>
        {
            _notice.Text = text;
            _noticeLeft = NoticeSeconds;
        };

        var screen = new InventoryScreen(_player, _net, _content) { Name = "Inventory" };
        AddChild(screen);
        _player.OpenWorkbench += pos => screen.Open(pos);
    }

    private const double NoticeSeconds = 5;
    private Label _notice = null!;
    private double _noticeLeft;

    public override void _Process(double delta)
    {
        _noticeLeft -= delta;
        _notice.Visible = _noticeLeft > 0;
        _notice.Modulate = new Color(1, 1, 1, (float)Math.Clamp(_noticeLeft, 0, 1)); // fades out over the last second
        _status.Visible = !_player.TerrainReady;
        // Eyes under a liquid: the view takes its colour (lava all but hides everything).
        if (_player.EyesIn is { } fluid)
        {
            _underFluid.Visible = true;
            var (r, g, b) = fluid.Color;
            _underFluid.Color = new Color(r * 0.6f, g * 0.6f, b * 0.6f, fluid.Glows ? 0.9f : 0.25f + 0.4f * fluid.Opacity);
        }
        else
            _underFluid.Visible = false;

        // Suffocating inside a block body: the view darkens, pulsing like held breath.
        var s = _player.Suffocation;
        _suffocation.Visible = s > 0;
        if (s > 0)
        {
            var pulse = 0.08f * Mathf.Sin((float)Time.GetTicksMsec() / 180f);
            _suffocation.Color = new Color(0.05f, 0f, 0f, Mathf.Clamp(s * 0.85f + pulse * s, 0f, 0.92f));
        }
    }

    /// <summary>The nine hotbar slots along the bottom, and the name of the item just selected.</summary>
    private sealed partial class HotbarView(PlayerController player, NetSession net, GameContent content) : Control
    {
        private const double NameTime = 2.0;
        private int _shownVersion = -1;
        private int _shownSlot = -1;
        private int _shownItem = -2;
        private double _nameTimer;

        public HotbarView() : this(null!, null!, null!) { }

        public override void _Ready() => MouseFilter = MouseFilterEnum.Ignore;

        public override void _Process(double delta)
        {
            var inventory = net.LocalInventory;
            var selected = inventory[player.SelectedSlot];
            var item = selected.IsEmpty ? -1 : selected.Item;
            if (player.SelectedSlot != _shownSlot || item != _shownItem)
                _nameTimer = item >= 0 ? NameTime : 0;
            _nameTimer = Math.Max(0, _nameTimer - delta);
            if (inventory.Version != _shownVersion || player.SelectedSlot != _shownSlot || item != _shownItem || _nameTimer > 0)
                QueueRedraw();
            _shownVersion = inventory.Version;
            _shownSlot = player.SelectedSlot;
            _shownItem = item;
        }

        public override void _Draw()
        {
            var inventory = net.LocalInventory;
            var width = Inventory.HotbarSize * SlotSize + (Inventory.HotbarSize - 1) * SlotGap;
            var origin = new Vector2((Size.X - width) / 2, Size.Y - SlotSize - 12);
            for (var i = 0; i < Inventory.HotbarSize; i++)
            {
                var rect = new Rect2(origin + new Vector2(i * (SlotSize + SlotGap), 0), new Vector2(SlotSize, SlotSize));
                SlotPainter.DrawSlot(this, rect, selected: i == player.SelectedSlot, locked: inventory.IsLocked(i));
                SlotPainter.DrawStack(this, rect, inventory[i], content);
            }
            if (net.LocalCreative)
                SlotPainter.DrawLabel(this, origin + new Vector2(width + 10, SlotSize - 8), "Creative (F4)", 14);
            if (player.HoldingPhysgun)
                SlotPainter.DrawLabel(this, origin + new Vector2(0, -40),
                    "Physgun: hold LMB to grab · wheel: nearer/farther · E + mouse: turn · RMB: freeze · R: unfreeze", 13);

            var stack = inventory[player.SelectedSlot];
            if (_nameTimer > 0 && !stack.IsEmpty)
            {
                var name = SlotPainter.DisplayName(stack.Item, content);
                var font = ThemeDB.FallbackFont;
                var alpha = (float)Math.Min(1, _nameTimer / 0.5);
                var position = new Vector2(0, origin.Y - 12);
                DrawStringOutline(font, position, name, HorizontalAlignment.Center, Size.X, 18, 5, new Color(0, 0, 0, alpha));
                DrawString(font, position, name, HorizontalAlignment.Center, Size.X, 18, new Color(1, 1, 1, alpha));
            }
        }
    }
}
