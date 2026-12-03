using System.Text;
using Automs.Core.World;
using Automs.Game.Net;
using Automs.Game.Player;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Debug;

/// <summary>F3 debug overlay: performance, position, chunk and streaming info, targeted block.</summary>
public partial class DebugOverlay : CanvasLayer
{
    private const double RefreshInterval = 0.2;

    private readonly VoxelWorld _world;
    private readonly PlayerController _player;
    private readonly ChunkStreamer _streamer;
    private readonly NetSession _net;
    private readonly StringBuilder _text = new();
    private Label _label = null!;
    private double _sinceRefresh = RefreshInterval;

    public DebugOverlay(VoxelWorld world, PlayerController player, ChunkStreamer streamer, NetSession net)
    {
        _world = world;
        _player = player;
        _streamer = streamer;
        _net = net;
    }

    // Godot needs a parameterless constructor for every node type it may instantiate.
    public DebugOverlay() : this(null!, null!, null!, null!) { }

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
        if (!Visible || _sinceRefresh < RefreshInterval)
            return;
        _sinceRefresh = 0;

        var topology = _world.Topology;
        var p = _player.GlobalPosition;
        var block = topology.BlockAt(p.X, p.Y, p.Z);
        var target = _player.Target is { } hit
            ? $"{_world.Content.Blocks.Get(_world.GetBlock(hit.Block)).Id} at {hit.Block}"
            : "none";

        _text.Clear()
            .Append("Automs Survival · Phase 2   (F3 to hide)\n")
            .Append($"FPS {Engine.GetFramesPerSecond():0}   frame {Performance.GetMonitor(Performance.Monitor.TimeProcess) * 1000:0.0} ms\n")
            .Append($"Feet      {p.X:0.00}, {p.Y:0.00}, {p.Z:0.00}\n")
            .Append($"Block     {block}   chunk {topology.ChunkOf(block)}\n")
            .Append($"Surface   y {_world.Generator.SurfaceHeight(block.X, block.Z)} here\n")
            .Append($"Target    {target}\n")
            .Append($"Chunks    {_streamer.ViewCount} shown, {_world.LoadedChunkCount} in memory, ")
            .Append($"{_streamer.InFlightCount} meshing, {_streamer.QueuedCount} queued\n")
            .Append($"Mode      {(_player.Flying ? "flying" : _player.Sneaking ? "sneaking" : _player.Sprinting ? "sprinting" : "walking")}{(_player.ThirdPerson ? ", third person" : "")}   seed {topology.Settings.Seed}\n")
            .Append($"Network   {_net.Describe()}\n")
            .Append($"Shaping   {_streamer.Mesher.Shaping:0.0}   ([ and ] to change: 1 = per material, 0 = all cubes)\n")
            .Append("WASD move · Space jump · Ctrl sprint · Shift sneak · F fly (Space/Shift up/down) · F5 third person\n")
            .Append("Left click break · Right click place · Middle click pick block · 1–9 or wheel select · Q throw (Ctrl: stack)\n")
            .Append("E inventory · Right click workbench to craft (sneak to place on it) · F4 creative (single-player/host) · Esc free mouse");
        _label.Text = _text.ToString();
    }
}
