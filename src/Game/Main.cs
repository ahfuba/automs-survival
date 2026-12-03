using System.Globalization;
using Automs.Core.Content;
using Automs.Core.Meshing;
using Automs.Core.World;
using Automs.Game.Debug;
using Automs.Game.Net;
using Automs.Game.Player;
using Automs.Game.World;
using Godot;

namespace Automs.Game;

/// <summary>
/// Boots the game in one of its modes, then builds the visible world once it exists.
/// </summary>
/// <remarks>
/// Command-line options (after <c>++</c>):
/// <list type="bullet">
/// <item>Mode: none (single-player), <c>--host</c>, <c>--server</c> (dedicated, run with --headless),
/// <c>--join=address</c>, or <c>--bot=address</c> (a scripted test player).</item>
/// <item><c>--port=N</c>, <c>--name=Name</c>, <c>--seed=N</c> (new worlds only), <c>--shaping=0..1</c>.</item>
/// <item>Saves: <c>--world=name</c> (default "world"), <c>--save-dir=folder</c>.</item>
/// <item>Checks: <c>--screenshot=path.png --look=yaw,pitch --wait=frames --demo-edits --third-person --quit-in=seconds</c>.</item>
/// </list>
/// </remarks>
public partial class Main : Node3D
{
    private const long DefaultSeed = 20261202;

    private Dictionary<string, string> _args = [];
    private GameContent _content = null!;
    private NetSession _net = null!;
    private Label _status = null!;
    private PlayerController? _player;
    private string? _screenshotPath;
    private int _framesAfterReady;
    private int _screenshotWait = 120;
    private double _quitIn = double.PositiveInfinity;

    public override void _Ready()
    {
        _args = ParseArgs();
        _content = GameContent.CreateBase();
        _status = CreateStatusLabel();

        _net = new NetSession(_content) { Name = "Net" };
        AddChild(_net);
        _net.StatusChanged += text => _status.Text = text;
        _net.WorldReady += OnWorldReady;

        if (_args.TryGetValue("quit-in", out var q) && double.TryParse(q, CultureInfo.InvariantCulture, out var seconds))
            _quitIn = seconds;

        var seed = _args.TryGetValue("seed", out var s) && long.TryParse(s, out var parsed) ? parsed : DefaultSeed;
        var port = _args.TryGetValue("port", out var p) && int.TryParse(p, out var parsedPort) ? parsedPort : NetSession.DefaultPort;
        var name = _args.GetValueOrDefault("name") is { Length: > 0 } n ? n : "Player";

        // Servers (single-player included) keep the world on disk.
        if (!_args.ContainsKey("join") && !_args.ContainsKey("bot"))
            _net.SaveDirectory = SaveDirectoryFor(_args.GetValueOrDefault("world") is { Length: > 0 } w ? w : "world");

        var error = Error.Ok;
        if (_args.ContainsKey("server"))
            error = _net.StartDedicated(seed, port);
        else if (_args.ContainsKey("host"))
            error = _net.StartHost(seed, port, name);
        else if (_args.TryGetValue("join", out var address))
            error = _net.StartClient(Address(address), port, name);
        else if (_args.TryGetValue("bot", out var botAddress))
            error = _net.StartClient(Address(botAddress), port, "Bot", bot: true);
        else
            _net.StartOffline(seed, name);

        if (error != Error.Ok)
        {
            _status.Text = $"Could not start network ({error}). Is the port already in use?";
            GD.PrintErr(_status.Text);
        }
    }

    /// <summary>Saves live in the game's user folder (or <c>--save-dir</c>), one folder per world name.</summary>
    private string SaveDirectoryFor(string worldName)
    {
        var root = _args.GetValueOrDefault("save-dir") is { Length: > 0 } dir
            ? dir
            : ProjectSettings.GlobalizePath("user://saves");
        var safe = string.Concat(worldName.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return Path.Combine(root, safe);
    }

    private static string Address(string value) => string.IsNullOrEmpty(value) ? "127.0.0.1" : value;

    private void OnWorldReady(VoxelWorld world)
    {
        if (_args.ContainsKey("demo-edits") && _net.IsAuthority)
            MakeDemoEdits(world);
        if (_net.Mode is NetSession.Role.DedicatedServer or NetSession.Role.Bot)
            return; // nothing to draw

        AddChild(CreateEnvironment());
        AddChild(new DirectionalLight3D
        {
            Name = "Sun",
            RotationDegrees = new Vector3(-55, -35, 0),
            ShadowEnabled = true,
            DirectionalShadowMaxDistance = 120,
        });

        var mesher = new SurfaceNetsMesher(_content);
        if (_args.TryGetValue("shaping", out var sh) && float.TryParse(sh, CultureInfo.InvariantCulture, out var shaping))
            mesher.Shaping = shaping;
        var streamer = new ChunkStreamer(world, mesher) { Name = "Terrain" };
        AddChild(streamer);

        _player = new PlayerController(world, streamer, _net.RequestEdit, PlayerAvatar.ColorFor(_net.LocalId))
        {
            Name = "Player",
            Position = _net.LocalSpawn.Feet,
        };
        AddChild(_player);
        _player.Look(Mathf.RadToDeg(_net.LocalSpawn.Yaw), Mathf.RadToDeg(_net.LocalSpawn.Pitch));
        streamer.Target = _player;
        _net.LocalPlayer = _player;
        _net.AvatarParent = this;

        AddChild(new Hud(_player, _content) { Name = "Hud" });
        AddChild(new DebugOverlay(world, _player, streamer, _net) { Name = "DebugOverlay" });

        if (_args.TryGetValue("look", out var look) && look.Split(',') is [var yaw, var pitch] &&
            float.TryParse(yaw, CultureInfo.InvariantCulture, out var yawDegrees) &&
            float.TryParse(pitch, CultureInfo.InvariantCulture, out var pitchDegrees))
            _player.Look(yawDegrees, pitchDegrees);
        if (_args.ContainsKey("third-person"))
            _player.SetThirdPerson(true);
        _screenshotPath = _args.GetValueOrDefault("screenshot");
        if (_args.TryGetValue("wait", out var w) && int.TryParse(w, out var frames))
            _screenshotWait = frames;
    }

    public override void _Process(double delta)
    {
        _quitIn -= delta;
        if (_quitIn <= 0)
        {
            GD.Print("Quit timer reached; exiting.");
            GetTree().Quit();
            return;
        }
        if (_screenshotPath is null || _player is not { TerrainReady: true } || ++_framesAfterReady < _screenshotWait)
            return;
        GetViewport().GetTexture().GetImage().SavePng(_screenshotPath);
        GD.Print($"Saved screenshot to {_screenshotPath}");
        GetTree().Quit();
    }

    /// <summary>Debug: digs a pit and builds a small wall in front of spawn, to check how player work looks.</summary>
    private static void MakeDemoEdits(VoxelWorld world)
    {
        var content = world.Content;
        var stone = content.BlockId(BaseBlocks.StoneId);
        var sand = content.BlockId(BaseBlocks.SandId);
        for (var x = -2; x <= 0; x++)
        for (var z = -6; z <= -4; z++)
        {
            var top = world.Generator.SurfaceHeight(x, z);
            for (var y = top - 2; y <= top; y++)
                world.SetBlock(new BlockPos(x, y, z), GameContent.Air);
        }
        for (var x = 2; x <= 4; x++)
        {
            var top = world.Generator.SurfaceHeight(x, -5);
            for (var y = top + 1; y <= top + 2; y++)
                world.SetBlock(new BlockPos(x, y, -5), x == 3 ? sand : stone);
        }
    }

    /// <summary>Reads <c>--key=value</c> and bare <c>--flag</c> arguments given after <c>++</c>.</summary>
    private static Dictionary<string, string> ParseArgs()
    {
        var result = new Dictionary<string, string>();
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            var trimmed = arg.TrimStart('-');
            var eq = trimmed.IndexOf('=');
            if (eq > 0)
                result[trimmed[..eq]] = trimmed[(eq + 1)..];
            else if (trimmed.Length > 0)
                result[trimmed] = "";
        }
        return result;
    }

    private Label CreateStatusLabel()
    {
        var layer = new CanvasLayer { Name = "Status", Layer = 10 };
        var label = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        label.AddThemeFontSizeOverride("font_size", 22);
        label.AddThemeConstantOverride("outline_size", 6);
        label.AddThemeColorOverride("font_outline_color", Colors.Black);
        layer.AddChild(label);
        AddChild(layer);
        return label;
    }

    private static WorldEnvironment CreateEnvironment()
    {
        var environment = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            TonemapMode = Godot.Environment.ToneMapper.Filmic,
            FogEnabled = true,
            FogLightColor = new Color(0.62f, 0.7f, 0.8f),
            FogDensity = 0.006f,
            FogSkyAffect = 0.3f,
        };
        return new WorldEnvironment { Name = "Environment", Environment = environment };
    }
}
