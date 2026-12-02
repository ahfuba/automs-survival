using System.Text;
using Automs.Core.Content;
using Godot;

namespace Automs.Game.Player;

/// <summary>Crosshair, hotbar and the "loading terrain" message. Placeholder look until real UI art.</summary>
public partial class Hud : CanvasLayer
{
    private readonly PlayerController _player;
    private readonly GameContent _content;
    private Label _hotbar = null!;
    private Label _status = null!;
    private int _shownSlot = -1;

    public Hud(PlayerController player, GameContent content)
    {
        _player = player;
        _content = content;
    }

    public Hud() : this(null!, null!) { }

    public override void _Ready()
    {
        var crosshair = new Label
        {
            Text = "+",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        crosshair.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        crosshair.AddThemeFontSizeOverride("font_size", 22);
        AddChild(crosshair);

        _hotbar = new Label { HorizontalAlignment = HorizontalAlignment.Center };
        _hotbar.SetAnchorsPreset(Control.LayoutPreset.CenterBottom);
        _hotbar.GrowHorizontal = Control.GrowDirection.Both;
        _hotbar.Position += new Vector2(0, -40);
        _hotbar.AddThemeFontSizeOverride("font_size", 18);
        _hotbar.AddThemeConstantOverride("outline_size", 6);
        _hotbar.AddThemeColorOverride("font_outline_color", Colors.Black);
        AddChild(_hotbar);

        _status = new Label
        {
            Text = "Loading terrain…",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _status.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _status.Position += new Vector2(0, 40);
        _status.AddThemeFontSizeOverride("font_size", 20);
        AddChild(_status);
    }

    public override void _Process(double delta)
    {
        _status.Visible = !_player.TerrainReady;
        if (_shownSlot == _player.SelectedSlot)
            return;
        _shownSlot = _player.SelectedSlot;

        var text = new StringBuilder();
        for (var i = 0; i < _player.Hotbar.Count; i++)
        {
            var name = _content.Blocks.Get(_player.Hotbar[i]).Id.Path;
            text.Append(i == _shownSlot ? $"[{i + 1} {name}]" : $" {i + 1} {name} ").Append("   ");
        }
        _hotbar.Text = text.ToString().TrimEnd();
    }
}
