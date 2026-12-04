using System.Globalization;
using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.World;
using Automs.Game.Debug;
using Automs.Game.Net;
using Automs.Game.Player;
using Automs.Game.Ui;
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
/// <item><c>--port=N</c>, <c>--name=Name</c>, <c>--seed=N</c> (new worlds only), <c>--shaping=0..1</c>,
/// <c>--creative</c> (single-player or host), <c>--no-falling-blocks</c> (blocks stay put when what holds them is broken).</item>
/// <item>Saves: <c>--world=name</c> (default "world"), <c>--save-dir=folder</c>.</item>
/// <item>Checks: <c>--screenshot=path.png --at=x,y,z --look=yaw,pitch --no-overlay --wait=frames --demo-edits --demo-drops --demo-crack --demo-fell[=seconds] --demo-float[=seconds] --demo-undercut[=seconds] --debug-bodies --debug-hitches --inventory --demo-craft
/// --third-person --quit-in=seconds</c>.</item>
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
    private bool _debugHitches; // --debug-hitches: log frames slower than 25 ms
    private int _framesAfterReady;
    private int _screenshotWait = 120;
    private double _quitIn = double.PositiveInfinity;
    private InventoryScreen? _openInventory;

    public override void _Ready()
    {
        _args = ParseArgs();
        _content = GameContent.CreateBase();
        _content.TreeDesigns = TreeDesignFiles.Load(_content);
        _status = CreateStatusLabel();

        _net = new NetSession(_content) { Name = "Net" };
        AddChild(_net);
        if (_args.TryGetValue("shaping", out var sh) && float.TryParse(sh, CultureInfo.InvariantCulture, out var shaping))
            _net.Mesher.Shaping = shaping;
        _net.StartCreative = _args.ContainsKey("creative");
        _net.FallingBlocks = !_args.ContainsKey("no-falling-blocks");
        _net.Bodies.DebugLog = _args.ContainsKey("debug-bodies");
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
        if (_args.ContainsKey("demo-drops") && _net.IsAuthority)
            MakeDemoDrops(world);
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

        var streamer = new ChunkStreamer(world, _net.Mesher) { Name = "Terrain" };
        AddChild(streamer);
        var cracks = new BreakCracks(world) { Name = "Cracks" };
        AddChild(cracks);
        _net.Cracks = cracks;
        if (_args.ContainsKey("demo-crack"))
        {
            // Debug: cracks at three stages on blocks in front of spawn.
            for (var i = 0; i < 3; i++)
            {
                var x = -1 + i;
                var pos = new BlockPos(x, world.Generator.SurfaceHeight(x, -3), -3);
                cracks.Show(-1 - i, pos, 0.3f + i * 0.3f);
                GD.Print($"Demo crack at {pos.X},{pos.Y},{pos.Z}");
            }
        }

        _player = new PlayerController(world, streamer, _net, PlayerAvatar.ColorFor(_net.LocalId))
        {
            Name = "Player",
            Position = _net.LocalSpawn.Feet,
        };
        AddChild(_player);
        _player.Look(Mathf.RadToDeg(_net.LocalSpawn.Yaw), Mathf.RadToDeg(_net.LocalSpawn.Pitch));
        streamer.Target = _player;
        _net.LocalPlayer = _player;
        _net.AvatarParent = this;

        var hud = new Hud(_player, _net, _content) { Name = "Hud" };
        AddChild(hud);
        AddChild(new DebugOverlay(world, _player, streamer, _net) { Name = "DebugOverlay", Visible = !_args.ContainsKey("no-overlay") });

        if (_args.TryGetValue("look", out var look) && look.Split(',') is [var yaw, var pitch] &&
            float.TryParse(yaw, CultureInfo.InvariantCulture, out var yawDegrees) &&
            float.TryParse(pitch, CultureInfo.InvariantCulture, out var pitchDegrees))
            _player.Look(yawDegrees, pitchDegrees);
        if (_args.TryGetValue("at", out var at) && at.Split(',') is [var ax, var ay, var az] &&
            float.TryParse(ax, CultureInfo.InvariantCulture, out var atX) &&
            float.TryParse(ay, CultureInfo.InvariantCulture, out var atY) &&
            float.TryParse(az, CultureInfo.InvariantCulture, out var atZ))
            _player.PlaceAt(new Vector3(atX, atY, atZ));
        if (_args.TryGetValue("demo-fell", out var fell) && _net.IsAuthority)
            DemoFell(world, double.TryParse(fell, CultureInfo.InvariantCulture, out var delay) ? delay : 1.0);
        if (_args.TryGetValue("demo-float", out var floatDelay) && _net.IsAuthority)
            DemoFloat(world, double.TryParse(floatDelay, CultureInfo.InvariantCulture, out var d) ? d : 1.0);
        if (_args.TryGetValue("demo-undercut", out var undercutDelay) && _net.IsAuthority)
            DemoUndercut(world, double.TryParse(undercutDelay, CultureInfo.InvariantCulture, out var u) ? u : 1.0);
        if (_args.ContainsKey("demo-sneak") && _net.IsAuthority)
            DemoSneak(world);
        if (_args.ContainsKey("demo-crush") && _net.IsAuthority)
            DemoCrush(world);
        if (_args.ContainsKey("third-person"))
            _player.SetThirdPerson(true);
        if (_args.ContainsKey("inventory"))
            _openInventory = hud.GetNode<InventoryScreen>("Inventory");
        _debugHitches = _args.ContainsKey("debug-hitches");
        _screenshotPath = _args.GetValueOrDefault("screenshot");
        if (_args.TryGetValue("wait", out var w) && int.TryParse(w, out var frames))
            _screenshotWait = frames;
    }

    public override void _Process(double delta)
    {
        if (_debugHitches && delta > 0.025 && _player is { TerrainReady: true })
            GD.Print($"Hitch: {delta * 1000:0} ms frame at {Time.GetTicksMsec() / 1000.0:0.00} s");
        _quitIn -= delta;
        if (_quitIn <= 0)
        {
            GD.Print("Quit timer reached; exiting.");
            GetTree().Quit();
            return;
        }
        if (_openInventory is not null && _player is { TerrainReady: true })
        {
            _openInventory.Open();
            _openInventory = null;
            if (_args.ContainsKey("demo-craft") && _net.LocalCreative)
                FillDemoGrid();
        }
        if (_screenshotPath is null || _player is not { TerrainReady: true } || ++_framesAfterReady < _screenshotWait)
            return;
        GetViewport().GetTexture().GetImage().SavePng(_screenshotPath);
        GD.Print($"Saved screenshot to {_screenshotPath}");
        GetTree().Quit();
    }

    /// <summary>Debug (creative): lays the workbench recipe into the 2 × 2 grid, planks over logs.</summary>
    private void FillDemoGrid()
    {
        var content = _net.World!.Content;
        foreach (var (item, row, park) in new[] { (BaseBlocks.OakPlanksId, 0, 0), (BaseBlocks.OakLogId, 1, 1) })
        {
            _net.Act(new InventoryAction(InventoryActionKind.TakeCreative, 0, content.ItemId(item)));
            _net.Act(new InventoryAction(InventoryActionKind.Distribute, Arg: 1,
                Slots: [Inventory.CraftSlot(0, row), Inventory.CraftSlot(1, row)]));
            _net.Act(new InventoryAction(InventoryActionKind.Click, park));
        }
    }

    /// <summary>
    /// Debug: finds the tree nearest spawn, stands the player a little way south of it looking at
    /// it, and after <paramref name="delay"/> seconds cuts its bottom log so it falls east, across the view.
    /// </summary>
    private void DemoFell(VoxelWorld world, double delay)
    {
        var logs = new[] { _content.BlockId(BaseBlocks.OakLogId), _content.BlockId(BaseBlocks.PineLogId) };
        var spawn = _net.LocalSpawn.Feet;
        BlockPos? found = null;
        for (var r = 0; r <= 40 && found is null; r++)
        for (var dz = -r; dz <= r && found is null; dz++)
        for (var dx = -r; dx <= r && found is null; dx++)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != r)
                continue;
            var x = Mathf.FloorToInt(spawn.X) + dx;
            var z = Mathf.FloorToInt(spawn.Z) + dz;
            var pos = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 1, z);
            if (logs.Contains(world.GetBlock(pos)))
                found = pos;
        }
        if (found is not { } bottom)
        {
            GD.Print("Demo fell: no tree near spawn.");
            return;
        }
        var standX = bottom.X;
        var standZ = bottom.Z + 10;
        if (!_args.ContainsKey("at"))
        {
            _player!.PlaceAt(new Vector3(standX + 0.5f, world.Generator.SurfaceHeight(standX, standZ) + 1.5f, standZ + 0.5f));
            _player.Look(0, 12);
        }
        GD.Print($"Demo fell: tree at {bottom.X},{bottom.Y},{bottom.Z}.");
        GetTree().CreateTimer(delay).Timeout += () =>
        {
            var id = world.GetBlock(bottom);
            if (!logs.Contains(id))
                return;
            _net.SetBlocksEverywhere([bottom], GameContent.Air);
            _net.AfterRemoved(bottom, id, new Vector3(bottom.X - 2, bottom.Y, bottom.Z + 0.5f), drops: true);
        };
    }

    /// <summary>
    /// Debug: builds a plank post with a cobblestone beam on top in front of spawn, then after
    /// <paramref name="delay"/> seconds knocks out the post's second block, so the rest comes loose.
    /// </summary>
    private void DemoFloat(VoxelWorld world, double delay)
    {
        var planks = _content.BlockId(BaseBlocks.OakPlanksId);
        var cobble = _content.BlockId(BaseBlocks.CobblestoneId);
        var spawn = _net.LocalSpawn.Feet;
        // Somewhere near spawn with clear air for the post and beam (not under a tree, which would hold the beam up).
        bool Clear(int px, int pz)
        {
            var g = world.Generator.SurfaceHeight(px, pz);
            for (var dx = -1; dx <= 7; dx++)
            for (var dz = -2; dz <= 2; dz++)
            for (var y = g + 1; y <= g + 10; y++)
                if (world.IsSolid(new BlockPos(px + dx, y, pz + dz)) || world.Generator.SurfaceHeight(px + dx, pz + dz) >= g + 4)
                    return false;
            return true;
        }
        var sx = Mathf.FloorToInt(spawn.X);
        var sz = Mathf.FloorToInt(spawn.Z);
        var (x, z) = (sx, sz - 8);
        foreach (var (cx, cz) in new[] { (0, -8), (8, -8), (-8, -8), (0, -16), (8, -16), (-8, -16), (0, 8), (8, 8), (-8, 8) })
            if (Clear(sx + cx, sz + cz))
            {
                (x, z) = (sx + cx, sz + cz);
                break;
            }
        var ground = world.Generator.SurfaceHeight(x, z);
        var top = ground + 7;
        for (var y = ground + 1; y <= top; y++)
            _net.SetBlocksEverywhere([new BlockPos(x, y, z)], planks);
        for (var dx = 1; dx <= 5; dx++)
            _net.SetBlocksEverywhere([new BlockPos(x + dx, top, z)], cobble);
        _net.SetBlocksEverywhere([new BlockPos(x + 5, top - 1, z)], cobble);
        if (!_args.ContainsKey("at"))
        {
            _player!.PlaceAt(new Vector3(x + 2.5f, ground + 2.5f, z + 9.5f));
            _player.Look(0, 12);
        }
        GD.Print($"Demo float: post at {x},{ground + 1},{z}.");
        var cut = new BlockPos(x, ground + 2, z);
        GetTree().CreateTimer(delay).Timeout += () =>
        {
            _net.SetBlocksEverywhere([cut], GameContent.Air);
            _net.AfterRemoved(cut, planks, null, drops: true);
        };
    }

    /// <summary>
    /// Debug: in front of spawn, digs a trench around a 2 × 2 patch of natural ground and under
    /// it, then after <paramref name="delay"/> seconds removes the last block holding it, so the
    /// patch drops into the hole. Then, two seconds later, digs out what it landed on.
    /// </summary>
    /// <summary>
    /// Checks sneaking at an edge: the player stands on a pillar, then sneaks forward off it for
    /// three seconds. They should stop at the edge, not fall. Prints where they ended up.
    /// </summary>
    private void DemoSneak(VoxelWorld world)
    {
        var spawn = _net.LocalSpawn.Feet;
        var x = Mathf.FloorToInt(spawn.X);
        var z = Mathf.FloorToInt(spawn.Z);
        var ground = world.Generator.SurfaceHeight(x, z);
        var top = ground + 4;
        var pillar = new List<BlockPos>();
        for (var y = ground - 2; y < top; y++)
        for (var dx = -1; dx <= 1; dx++)
        for (var dz = -1; dz <= 1; dz++)
            pillar.Add(new BlockPos(x + dx, y, z + dz));
        _net.SetBlocksEverywhere(pillar, _content.BlockId(BaseBlocks.CobblestoneId));
        _player!.PlaceAt(new Vector3(x + 0.5f, top + 0.1f, z + 0.5f));
        _player.Look(0, -30);
        GD.Print($"Demo sneak: pillar top at y {top}, edge at z {z - 1}.");

        void Key(Godot.Key key, bool down) => Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = down });
        var timer = GetTree().CreateTimer(1.5);
        timer.Timeout += () =>
        {
            Key(Godot.Key.F, true); // stop flying
            Key(Godot.Key.F, false);
            GetTree().CreateTimer(1.0).Timeout += () =>
            {
                GD.Print($"Demo sneak: standing at {_player.GlobalPosition:0.00}, flying {_player.Flying}.");
                Key(Godot.Key.Shift, true);
                Key(Godot.Key.W, true);
                GetTree().CreateTimer(3.0).Timeout += () =>
                {
                    Key(Godot.Key.W, false);
                    Key(Godot.Key.Shift, false);
                    var feet = _player.GlobalPosition;
                    GD.Print($"Demo sneak: after 3 s of sneaking forward, feet at {feet:0.00}: {(feet.Y > top - 0.2f ? "stopped at the edge" : "FELL OFF")}.");
                };
            };
        };
    }

    /// <summary>
    /// Checks being crushed: a slab of cobblestone drops onto the player. They must never be
    /// pushed into or through the ground: at worst stuck inside it, suffocating. Prints their
    /// height and state over time.
    /// </summary>
    private void DemoCrush(VoxelWorld world)
    {
        var spawn = _net.LocalSpawn.Feet;
        var x = Mathf.FloorToInt(spawn.X);
        var z = Mathf.FloorToInt(spawn.Z);
        var ground = world.Generator.SurfaceHeight(x, z);
        var cobble = _content.BlockId(BaseBlocks.CobblestoneId);
        var slab = new List<BlockPos>();
        for (var y = ground + 5; y <= ground + 6; y++)
        for (var dx = -1; dx <= 1; dx++)
        for (var dz = -1; dz <= 1; dz++)
            slab.Add(new BlockPos(x + dx, y, z + dz));
        var hook = new BlockPos(x + 2, ground + 6, z);
        _net.SetBlocksEverywhere(slab, cobble);
        _net.SetBlocksEverywhere([hook], cobble);
        _player!.PlaceAt(new Vector3(x + 0.5f, ground + 1.2f, z + 0.5f));
        if (!_args.ContainsKey("at"))
            _player.Look(0, 0);
        GD.Print($"Demo crush: ground at y {ground + 1}, slab at y {ground + 5}.");

        void Key(Godot.Key key, bool down) => Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = down });
        GetTree().CreateTimer(1.5).Timeout += () =>
        {
            Key(Godot.Key.F, true); // stop flying
            Key(Godot.Key.F, false);
            GetTree().CreateTimer(1.0).Timeout += () =>
            {
                _net.SetBlocksEverywhere([hook], GameContent.Air);
                _net.AfterRemoved(hook, cobble, null, drops: true);
                for (var i = 1; i <= 12; i++)
                {
                    var t = i * 0.25;
                    GetTree().CreateTimer(t).Timeout += () =>
                        GD.Print($"Demo crush: t {t:0.00}s feet y {_player.GlobalPosition.Y:0.00} inside {_player.InsideBody} suffocation {_player.Suffocation:0.00}"
                            + (_player.GlobalPosition.Y < ground + 0.5f ? "  BELOW GROUND" : ""));
                }
            };
        };
    }

    private void DemoUndercut(VoxelWorld world, double delay)
    {
        var spawn = _net.LocalSpawn.Feet;
        var x0 = Mathf.FloorToInt(spawn.X);
        var z0 = Mathf.FloorToInt(spawn.Z) - 7;
        var top = world.Generator.SurfaceHeight(x0, z0);
        var dig = new List<BlockPos>();
        // A 4 × 4 ring around the patch, five deep, and the layer under the patch, except one block.
        for (var y = top - 5; y <= top + 2; y++)
        for (var dz = -1; dz <= 2; dz++)
        for (var dx = -1; dx <= 2; dx++)
        {
            var inPatch = dx is 0 or 1 && dz is 0 or 1;
            if (!inPatch || y <= top - 2)
                dig.Add(new BlockPos(x0 + dx, y, z0 + dz));
        }
        var last = new BlockPos(x0, top - 2, z0);
        dig.Remove(last);
        _net.SetBlocksEverywhere(dig, GameContent.Air);
        if (!_args.ContainsKey("at"))
        {
            _player!.PlaceAt(new Vector3(x0 + 1f, top + 3f, z0 + 7f));
            _player.Look(0, -25);
        }
        GD.Print($"Demo undercut: patch at {x0},{top},{z0}.");
        GetTree().CreateTimer(delay).Timeout += () =>
        {
            var id = world.GetBlock(last);
            _net.SetBlocksEverywhere([last], GameContent.Air);
            _net.AfterRemoved(last, id, null, drops: true);
        };
        GetTree().CreateTimer(delay + 2.5).Timeout += () =>
        {
            var floor = new List<BlockPos>();
            for (var y = top - 9; y <= top - 6; y++)
            for (var dz = -1; dz <= 2; dz++)
            for (var dx = -1; dx <= 2; dx++)
                floor.Add(new BlockPos(x0 + dx, y, z0 + dz));
            GD.Print("Demo undercut: digging out the floor under it.");
            _net.SetBlocksEverywhere(floor, GameContent.Air);
        };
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

    /// <summary>Debug: rains a mix of items onto the slope in front of spawn, and a few onto the player.</summary>
    private void MakeDemoDrops(VoxelWorld world)
    {
        var content = world.Content;
        var items = content.Items.Select(e => e.RuntimeId).ToArray();
        var random = new Random(7);
        for (var i = 0; i < 40; i++)
        {
            var x = -3 + random.NextSingle() * 6;
            var z = -9 + random.NextSingle() * 5;
            var y = world.Generator.SurfaceHeight((int)MathF.Floor(x), (int)MathF.Floor(z)) + 2 + random.NextSingle() * 3;
            var stack = new ItemStack(items[i % items.Length], 1 + random.Next(i % 3 == 0 ? 40 : 3));
            _net.Items.Spawn(stack, new Vector3(x, y, z), Quaternion.Identity,
                new Vector3(random.NextSingle() - 0.5f, 0, random.NextSingle() - 0.5f), Vector3.One * (random.NextSingle() * 4), 0.5);
        }
        var feet = _net.LocalSpawn.Feet;
        for (var i = 0; i < 6; i++)
            _net.Items.Spawn(new ItemStack(items[i % items.Length], 10 + i * 9), feet + new Vector3(0, 2 + i * 0.3f, 0),
                Quaternion.Identity, Vector3.Zero, Vector3.Zero, 0.5);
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
