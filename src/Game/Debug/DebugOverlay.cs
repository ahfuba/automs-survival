using System.Text;
using Automs.Core.World;
using Godot;

namespace Automs.Game.Debug;

/// <summary>F3 debug overlay: frame rate, position, block, chunk, and world info.</summary>
public partial class DebugOverlay : CanvasLayer
{
    private const double RefreshInterval = 0.2;

    private readonly WorldTopology _topology;
    private readonly FreeCamera _camera;
    private readonly StringBuilder _text = new();
    private Label _label = null!;
    private double _sinceRefresh = RefreshInterval;

    public DebugOverlay(WorldTopology topology, FreeCamera camera)
    {
        _topology = topology;
        _camera = camera;
    }

    // Godot needs a parameterless constructor for every node type it may instantiate.
    public DebugOverlay() : this(new WorldTopology(new WorldSettings()), null!) { }

    public override void _Ready()
    {
        var panel = new PanelContainer { Position = new Vector2(8, 8) };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0, 0, 0, 0.55f),
            ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 6, ContentMarginBottom = 6,
        });
        _label = new Label();
        _label.AddThemeFontSizeOverride("font_size", 14);
        panel.AddChild(_label);
        AddChild(panel);
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventKey { Keycode: Key.F3, Pressed: true, Echo: false })
            Visible = !Visible;
    }

    public override void _Process(double delta)
    {
        _sinceRefresh += delta;
        if (!Visible || _camera is null || _sinceRefresh < RefreshInterval)
            return;
        _sinceRefresh = 0;

        var p = _camera.GlobalPosition;
        var block = _topology.BlockAt(p.X, p.Y, p.Z);
        var settings = _topology.Settings;

        _text.Clear()
            .Append("Automs Survival · Phase 0   (F3 to hide)\n")
            .Append($"FPS {Engine.GetFramesPerSecond():0}   frame {Performance.GetMonitor(Performance.Monitor.TimeProcess) * 1000:0.0} ms\n")
            .Append($"Position  {p.X:0.00}, {p.Y:0.00}, {p.Z:0.00}\n")
            .Append($"Block     {block}\n")
            .Append($"Chunk     {_topology.ChunkOf(block)}   local {_topology.LocalInChunk(block)}\n")
            .Append($"In world  {(_topology.Contains(block) ? "yes" : "no (outside bounds)")}\n")
            .Append($"World     {settings.WidthBlocks}×{settings.DepthBlocks} m, Y {settings.MinY}..{settings.MaxY}, wrap {(settings.WrapEastWest ? "on" : "off")}\n")
            .Append($"Camera    speed {_camera.Speed:0.0} m/s (wheel to change, Shift ×4)\n")
            .Append("Move: right mouse to look, WASD, Space/Ctrl up/down");
        _label.Text = _text.ToString();
    }
}
