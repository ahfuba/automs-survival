using Automs.Core.Content;
using Automs.Core.Meshing;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Automs.Game.Debug;
using Automs.Game.Player;
using Automs.Game.World;
using Godot;

namespace Automs.Game;

/// <summary>
/// Boots a single-player world: content, terrain, chunk streaming, the player and UI.
/// </summary>
/// <remarks>
/// Command-line options (after <c>++</c>): <c>--seed=N</c>, <c>--shaping=0..1</c>, and for automated checks
/// <c>--screenshot=path.png --look=yaw,pitch --wait=frames</c>, which saves one frame once terrain is loaded and quits.
/// </remarks>
public partial class Main : Node3D
{
    private const long DefaultSeed = 20261202;

    private string? _screenshotPath;
    private int _framesAfterReady;
    private int _screenshotWait = 120;
    private PlayerController _player = null!;

    public override void _Ready()
    {
        var args = ParseArgs();
        var seed = args.TryGetValue("seed", out var s) && long.TryParse(s, out var parsed) ? parsed : DefaultSeed;

        var content = GameContent.CreateBase();
        var settings = new WorldSettings { Seed = seed };
        var topology = new WorldTopology(settings);
        var generator = new TerrainGenerator(settings, content);
        var world = new VoxelWorld(topology, content, generator);

        AddChild(CreateEnvironment());
        AddChild(new DirectionalLight3D
        {
            Name = "Sun",
            RotationDegrees = new Vector3(-55, -35, 0),
            ShadowEnabled = true,
            DirectionalShadowMaxDistance = 120,
        });

        var mesher = new SurfaceNetsMesher(content);
        if (args.TryGetValue("shaping", out var sh) &&
            float.TryParse(sh, System.Globalization.CultureInfo.InvariantCulture, out var shaping))
            mesher.Shaping = shaping;
        var streamer = new ChunkStreamer(world, mesher) { Name = "Terrain" };
        AddChild(streamer);

        _player = new PlayerController(world, streamer)
        {
            Name = "Player",
            Position = new Vector3(0.5f, generator.SurfaceHeight(0, 0) + 1.5f, 0.5f),
        };
        AddChild(_player);
        streamer.Target = _player;

        AddChild(new Hud(_player, content) { Name = "Hud" });
        AddChild(new DebugOverlay(world, _player, streamer) { Name = "DebugOverlay" });

        if (args.TryGetValue("look", out var look) && look.Split(',') is [var yaw, var pitch] &&
            float.TryParse(yaw, System.Globalization.CultureInfo.InvariantCulture, out var y) &&
            float.TryParse(pitch, System.Globalization.CultureInfo.InvariantCulture, out var p))
            _player.Look(y, p);
        _screenshotPath = args.GetValueOrDefault("screenshot");
        if (args.ContainsKey("demo-edits"))
            MakeDemoEdits(world, generator);
        if (args.TryGetValue("wait", out var w) && int.TryParse(w, out var frames))
            _screenshotWait = frames;
    }

    public override void _Process(double delta)
    {
        if (_screenshotPath is null || !_player.TerrainReady || ++_framesAfterReady < _screenshotWait)
            return;
        GetViewport().GetTexture().GetImage().SavePng(_screenshotPath);
        GD.Print($"Saved screenshot to {_screenshotPath}");
        GetTree().Quit();
    }

    /// <summary>Debug: digs a pit and builds a small wall in front of spawn, to check how player work looks.</summary>
    private static void MakeDemoEdits(VoxelWorld world, TerrainGenerator generator)
    {
        var content = world.Content;
        var stone = content.BlockId(BaseBlocks.StoneId);
        var sand = content.BlockId(BaseBlocks.SandId);
        for (var x = -2; x <= 0; x++)
        for (var z = -6; z <= -4; z++)
        {
            var top = generator.SurfaceHeight(x, z);
            for (var y = top - 2; y <= top; y++)
                world.SetBlock(new BlockPos(x, y, z), GameContent.Air);
        }
        for (var x = 2; x <= 4; x++)
        {
            var top = generator.SurfaceHeight(x, -5);
            for (var y = top + 1; y <= top + 2; y++)
                world.SetBlock(new BlockPos(x, y, -5), x == 3 ? sand : stone);
        }
    }

    private static Dictionary<string, string> ParseArgs()
    {
        var result = new Dictionary<string, string>();
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            var trimmed = arg.TrimStart('-');
            var eq = trimmed.IndexOf('=');
            if (eq > 0)
                result[trimmed[..eq]] = trimmed[(eq + 1)..];
        }
        return result;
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
