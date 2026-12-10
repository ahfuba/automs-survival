using System.Globalization;
using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.World;
using Automs.Core.World.Generation;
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
/// <item><c>--port=N</c>, <c>--name=Name</c>, <c>--seed=N</c> (new worlds only),
/// <c>--creative</c> (single-player or host), <c>--no-falling-blocks</c> (blocks stay put when what holds them is broken), <c>--demo-walk</c> (walks forward over the steps, printing the feet).</item>
/// <item>Saves: <c>--world=name</c> (default "world"), <c>--save-dir=folder</c>.</item>
/// <item>Checks: <c>--screenshot=path.png --at=x,y,z --look=yaw,pitch --no-overlay --wait=frames --demo-edits --demo-drops --demo-crack --demo-fell[=seconds] --demo-fell-again[=seconds] --demo-float[=seconds] [--sand-on-top] --demo-undercut[=seconds] --demo-sand[=seconds] --demo-impact --demo-fluids[=seconds] --demo-trees[=oak|pine] --demo-far-build --demo-light --demo-fly[=seconds] --demo-fly-speed=metres --debug-bodies --debug-hitches --render-distance=metres --no-far --inventory --demo-craft
/// --third-person --quit-in=seconds</c>.</item>
/// <item>Physics checks: <c>--physics-checks[=name,name]</c> with <c>--creative</c> (see <see cref="PhysicsChecks"/>); quits with the number that failed.</item>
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
    private bool _walkPending;
    private double _statEvery = 5;
    private double _flyPending;
    private List<float>? _walkCamera, _walkAvatar;
    private int _statFrames;
    private double _statSeconds, _statProcess;
    private InventoryScreen? _openInventory;

    public override void _Ready()
    {
        JitWarmup.Start();
        // Full garbage collections run in the background while the game runs instead of stopping
        // every thread: loading land allocates a lot, and a blocking collection of a few hundred
        // MB was a 50–75 ms freeze mid-flight.
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        _args = ParseArgs();
        _content = GameContent.CreateBase();
        _status = CreateStatusLabel();

        _net = new NetSession(_content) { Name = "Net" };
        AddChild(_net);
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

    /// <summary>
    /// Debug: pours water from 5 m up, 8 m in front of the player, for a few seconds (a flood
    /// running down the land), and lava 8 m to the right of it; they meet if the ground lets them.
    /// </summary>
    private void DemoFluids(VoxelWorld world, double seconds)
    {
        var feet = _player!.GlobalPosition;
        var x = Mathf.FloorToInt(feet.X);
        var z = Mathf.FloorToInt(feet.Z) - 8;
        var water = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 5, z);
        var lava = new BlockPos(x + 8, world.Generator.SurfaceHeight(x + 8, z) + 3, z);
        var waterId = world.Content.FluidId(Core.Fluids.BaseFluids.WaterId);
        var lavaId = world.Content.FluidId(Core.Fluids.BaseFluids.LavaId);
        var timer = new Godot.Timer { WaitTime = 0.1, Autostart = true };
        var left = (int)(seconds * 10);
        timer.Timeout += () =>
        {
            _net.Fluids?.Pour(water, waterId, Core.Fluids.Fluid.Full);
            if (left % 3 == 0)
                _net.Fluids?.Pour(lava, lavaId, Core.Fluids.Fluid.Full);
            if (--left <= 0)
                timer.QueueFree();
        };
        AddChild(timer);
        GD.Print($"Demo fluids: water at {water.X},{water.Y},{water.Z}, lava at {lava.X},{lava.Y},{lava.Z}");
    }

    private void OnWorldReady(VoxelWorld world)
    {
        if (_args.ContainsKey("demo-edits") && _net.IsAuthority)
            MakeDemoEdits(world);
        if (_args.ContainsKey("demo-far-build") && _net.IsAuthority)
            MakeDemoFarBuild(world);
        if (_args.ContainsKey("demo-drops") && _net.IsAuthority)
            MakeDemoDrops(world);
        if (_args.ContainsKey("demo-light") && _net.IsAuthority)
            MakeDemoLight(world);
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
        if (_args.TryGetValue("render-distance", out var distanceArg) && int.TryParse(distanceArg, out var distance))
            streamer.HorizontalRadius = Cells.Chunks(Math.Clamp(distance, 32, 1024), world.ChunkSize);
        AddChild(streamer);
        if (!_args.ContainsKey("no-far"))
            AddChild(new FarTerrain(world, streamer, _net.FarEdits) { Name = "FarTerrain" });
        AddChild(new FluidView(world, streamer) { Name = "Fluids" });
        var cracks = new BreakCracks(world) { Name = "Cracks" };
        AddChild(cracks);
        _net.Cracks = cracks;
        _net.Bodies.Cracks = cracks;
        if (_args.ContainsKey("demo-crack"))
        {
            // Debug: cracks at three stages on metres in front of spawn.
            for (var i = 0; i < 3; i++)
            {
                var x = (-1 + i) * Grid.BlockCells;
                var z = -3 * Grid.BlockCells;
                var pos = new BlockPos(x, world.Generator.SurfaceHeight(x, z) - Grid.BlockCells + 1, z);
                cracks.Show(-1 - i, pos, pos.Offset(Grid.BlockCells - 1, Grid.BlockCells - 1, Grid.BlockCells - 1), 0.3f + i * 0.3f);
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

        AddChild(new PhysgunBeams(_net, _player) { Name = "PhysgunBeams" });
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
        if (_args.TryGetValue("demo-sand", out var sandDelay) && _net.IsAuthority)
            DemoSand(world, double.TryParse(sandDelay, CultureInfo.InvariantCulture, out var s) ? s : 1.0);
        if (_args.TryGetValue("demo-trees", out var treeKind) && _net.IsAuthority)
            DemoTrees(world, treeKind);
        if (_args.ContainsKey("demo-sneak") && _net.IsAuthority)
            DemoSneak(world);
        if (_args.ContainsKey("demo-crush") && _net.IsAuthority)
            DemoCrush(world);
        if (_args.ContainsKey("demo-impact") && _net.IsAuthority)
            DemoImpact(world);
        if (_args.TryGetValue("demo-fluids", out var fluidSeconds) && _net.IsAuthority)
            DemoFluids(world, double.TryParse(fluidSeconds, CultureInfo.InvariantCulture, out var s) ? s : 3);
        if (_args.TryGetValue("physics-checks", out var checks) && _net.IsAuthority)
            AddChild(new PhysicsChecks(_net, world, _player, checks) { Name = "PhysicsChecks" });
        _walkPending = _args.ContainsKey("demo-walk");
        _flySpeed = _args.TryGetValue("demo-fly-speed", out var speedArg) && float.TryParse(speedArg, CultureInfo.InvariantCulture, out var speed) ? speed : 10f;
        _flyPending = _args.TryGetValue("demo-fly", out var fly) && double.TryParse(fly, CultureInfo.InvariantCulture, out var flySeconds) ? flySeconds : _args.ContainsKey("demo-fly") ? 30 : 0;
        if (_args.ContainsKey("third-person"))
            _player.SetThirdPerson(true);
        if (_args.ContainsKey("inventory"))
            _openInventory = hud.GetNode<InventoryScreen>("Inventory");
        _debugHitches = _args.TryGetValue("debug-hitches", out var hitchEvery);
        FrameTimers.Enabled = _debugHitches;
        if (_debugHitches)
            _allocations = new AllocationSampler();
        _statEvery = double.TryParse(hitchEvery, CultureInfo.InvariantCulture, out var every) && every > 0 ? every : 5;
        if (_debugHitches)
        {
            RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);
            // Brackets every node's _Process: this runs first, the probe last.
            ProcessPriority = int.MinValue;
            AddChild(_probe = new FrameProbe { ProcessPriority = int.MaxValue });
        }
        _screenshotPath = _args.GetValueOrDefault("screenshot");
        if (_args.TryGetValue("wait", out var w) && int.TryParse(w, out var frames))
            _screenshotWait = frames;
    }

    public override void _PhysicsProcess(double delta)
    {
        if (_debugHitches)
        {
            // How long the last physics step took, start to start (the engine's step and every script's).
            var now = Time.GetTicksUsec();
            if (_lastTickFrame == Engine.GetProcessFrames())
                _longestTick = Math.Max(_longestTick, (now - _lastTickAt) / 1000.0);
            (_lastTickAt, _lastTickFrame) = (now, Engine.GetProcessFrames());
        }
        FlyStep(delta);
        if (_walkCamera is not null && _player is not null)
        {
            _walkCamera.Add(_player.Camera.GlobalPosition.Y);
            if (_player.GetChildren().OfType<PlayerAvatar>().FirstOrDefault() is { Visible: true } avatar)
                (_walkAvatar ??= []).Add(avatar.GlobalPosition.Y);
        }
    }

    private (int, int, int) _lastGc;
    private double _lastGcPause;
    private ulong _lastPhysicsFrames;
    private ulong _lastTickAt, _lastTickFrame;
    private FrameProbe? _probe;
    private AllocationSampler? _allocations;

    /// <summary>Notes when every node's _Process is done (see --debug-hitches).</summary>
    private sealed partial class FrameProbe : Node
    {
        public double LastProcessMs;
        public ulong Start;

        public override void _Process(double delta) => LastProcessMs = (Time.GetTicksUsec() - Start) / 1000.0;
    }
    private double _longestTick;

    public override void _Process(double delta)
    {
        if (_debugHitches && delta > 0.025 && _player is { TerrainReady: true })
        {
            // With what the .NET garbage collector did since the last frame: a full collection of
            // a big heap is a pause no script timing shows.
            var gc = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
            var since = (gc.Item1 - _lastGc.Item1, gc.Item2 - _lastGc.Item2, gc.Item3 - _lastGc.Item3);
            GD.Print($"Hitch: {delta * 1000:0} ms frame at {Time.GetTicksMsec() / 1000.0:0.00} s, " +
                $"scripts {_probe?.LastProcessMs:0} ms, render cpu {RenderingServer.ViewportGetMeasuredRenderTimeCpu(GetViewport().GetViewportRid()) + RenderingServer.GetFrameSetupTimeCpu():0} ms, " +
                $"gpu {RenderingServer.ViewportGetMeasuredRenderTimeGpu(GetViewport().GetViewportRid()):0} ms, physics ticks {Engine.GetPhysicsFrames() - _lastPhysicsFrames} (longest {_longestTick:0} ms), slowest: {FrameTimers.TakeTop()}" +
                (since != (0, 0, 0) ? $" (GC {since.Item1}/{since.Item2}/{since.Item3}, paused {GC.GetTotalPauseDuration().TotalMilliseconds - _lastGcPause:0} ms)" : ""));
        }
        if (_debugHitches)
        {
            if (_probe is not null)
                _probe.Start = Time.GetTicksUsec();
            FrameTimers.Clear();
            _lastPhysicsFrames = Engine.GetPhysicsFrames();
            _longestTick = 0;
            _lastGc = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
            _lastGcPause = GC.GetTotalPauseDuration().TotalMilliseconds;
        }
        if (_debugHitches && (_statFrames++, _statSeconds += delta, _statProcess += Performance.GetMonitor(Performance.Monitor.TimeProcess)) is var _ && _statSeconds >= _statEvery)
        {
            GD.Print($"Frames: {_statFrames / _statSeconds:0} fps, process {_statProcess / _statFrames * 1000:0.0} ms avg, " +
                $"physics {Performance.GetMonitor(Performance.Monitor.TimePhysicsProcess) * 1000:0.0} ms ({Performance.GetMonitor(Performance.Monitor.Physics3DActiveObjects):0} active, {Performance.GetMonitor(Performance.Monitor.Physics3DCollisionPairs):0} pairs), " +
                $"{Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame) / 1e6:0.00}M triangles, {Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame):0} draws, " +
                $"{Performance.GetMonitor(Performance.Monitor.RenderVideoMemUsed) / 1048576:0} MB video, " +
                $"{OS.GetStaticMemoryUsage() / 1048576} MB static, {GC.GetTotalMemory(false) / 1048576} MB managed, at {Time.GetTicksMsec() / 1000.0:0} s");
            if (_allocations is not null)
                GD.Print($"Allocated most: {_allocations.TakeTop()}");
            (_statFrames, _statSeconds, _statProcess) = (0, 0, 0);
        }
        _quitIn -= delta;
        if (_quitIn <= 0)
        {
            GD.Print("Quit timer reached; exiting.");
            GetTree().Quit();
            return;
        }
        if (_flyPending > 0 && _player is { TerrainReady: true })
        {
            DemoFly(_flyPending);
            _flyPending = 0;
        }
        if (_walkPending && _player is { TerrainReady: true })
        {
            _walkPending = false;
            DemoWalk();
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

    private const int B = Grid.BlockCells; // cells in a metre

    /// <summary>The cells of the 1 m block whose lowest cell is <paramref name="corner"/>.</summary>
    private static List<BlockPos> Metre(BlockPos corner) => VoxelWorld.Box(corner, corner.Offset(B - 1, B - 1, B - 1)).ToList();

    /// <summary>The cells in a box, each with what it holds now (for <see cref="NetSession.AfterRemoved"/>).</summary>
    private static List<(BlockPos Pos, ushort Id)> Holding(VoxelWorld world, IEnumerable<BlockPos> cells) =>
        cells.Select(p => (p, world.GetBlock(p))).Where(c => world.Content.IsSolid(c.Item2)).ToList();

    /// <summary>The top of the ground at a cell column, in metres.</summary>
    private static float GroundMeters(VoxelWorld world, int x, int z) => (world.Generator.SurfaceHeight(x, z) + 1) * Cells.Size;

    /// <summary>
    /// Debug: finds the tree nearest spawn, stands the player a little way south of it looking at
    /// it, and after <paramref name="delay"/> seconds chops a metre into its trunk so it falls east, across the view.
    /// </summary>
    private void DemoFell(VoxelWorld world, double delay, BlockPos? skip = null)
    {
        var logs = new[] { _content.BlockId(BaseBlocks.OakLogId), _content.BlockId(BaseBlocks.PineLogId) };
        var spawn = Cells.At(_net.LocalSpawn.Feet);
        BlockPos? found = null;
        for (var r = 0; r <= 40 * B && found is null; r++)
        for (var dz = -r; dz <= r && found is null; dz++)
        for (var dx = -r; dx <= r && found is null; dx++)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != r)
                continue;
            var x = spawn.X + dx;
            var z = spawn.Z + dz;
            var pos = new BlockPos(x, world.Generator.SurfaceHeight(x, z) + 1, z);
            // A trunk's foot (not a root): wood with wood above it.
            if (logs.Contains(world.GetBlock(pos)) && logs.Contains(world.GetBlock(pos.Offset(0, 1, 0))) &&
                (skip is not { } s || Math.Abs(s.X - x) + Math.Abs(s.Z - z) > 6 * B))
                found = pos;
        }
        if (found is not { } bottom)
        {
            GD.Print("Demo fell: no tree near spawn.");
            return;
        }
        var stand = Cells.Corner(bottom) + new Vector3(0.5f, 0, 14);
        if (!_args.ContainsKey("at") && skip is null)
        {
            _player!.PlaceAt(new Vector3(stand.X, GroundMeters(world, Grid.Cell(stand.X), Grid.Cell(stand.Z)) + 0.5f, stand.Z));
            _player.Look(0, 12);
        }
        GD.Print($"Demo fell: tree at {bottom.X},{bottom.Y},{bottom.Z}.");
        GetTree().CreateTimer(delay).Timeout += () =>
        {
            // One chop through the trunk, a metre up, as a player would.
            var cut = new List<BlockPos> { bottom.Offset(0, 1, 0) };
            var removed = Holding(world, cut);
            _net.SetCellsEverywhere(cut, GameContent.Air);
            _net.AfterRemoved(removed, Cells.Corner(bottom) + new Vector3(-2, 0, 0.125f), drops: true);
            // --demo-fell-again=seconds: then the next tree, to see what a fell costs once
            // everything has run once (the first in a session also pays one-time setup).
            if (skip is null && _args.TryGetValue("demo-fell-again", out var again))
                DemoFell(world, double.TryParse(again, CultureInfo.InvariantCulture, out var next) ? next : 8.0, bottom);
        };
    }

    /// <summary>
    /// Debug: builds a plank post with a plank beam on top in front of spawn, then after
    /// <paramref name="delay"/> seconds knocks out the post's second metre, so the rest comes loose.
    /// (Planks, and a shorter deck with sand on top, so the beam is within what the joints hold: see
    /// <see cref="StructureLimits"/>.)
    /// </summary>
    private void DemoFloat(VoxelWorld world, double delay)
    {
        var planks = _content.BlockId(BaseBlocks.OakPlanksId);
        var cobble = _content.BlockId(BaseBlocks.CobblestoneId);
        var spawn = Cells.At(_net.LocalSpawn.Feet);
        // Somewhere near spawn with clear air for the post and beam (not under a tree, which would hold the beam up).
        bool Clear(int px, int pz)
        {
            var g = world.Generator.SurfaceHeight(px, pz);
            for (var dx = -1; dx <= 7; dx++)
            for (var dz = -2; dz <= 2; dz++)
            {
                int cx = px + dx * B + B / 2, cz = pz + dz * B + B / 2;
                if (world.Generator.SurfaceHeight(cx, cz) >= g + 4 * B)
                    return false;
                for (var y = g + 1; y <= g + 10 * B; y += Math.Max(1, B / 2))
                    if (world.IsSolid(new BlockPos(cx, y, cz)))
                        return false;
            }
            return true;
        }
        var (x, z) = (spawn.X, spawn.Z - 8 * B);
        foreach (var (cx, cz) in new[] { (0, -8), (8, -8), (-8, -8), (0, -16), (8, -16), (-8, -16), (0, 8), (8, 8), (-8, 8) })
            if (Clear(spawn.X + cx * B, spawn.Z + cz * B))
            {
                (x, z) = (spawn.X + cx * B, spawn.Z + cz * B);
                break;
            }
        var ground = world.Generator.SurfaceHeight(x, z) + 1;
        var top = ground + 6 * B;
        for (var y = ground; y <= top; y += B)
            _net.SetCellsEverywhere(Metre(new BlockPos(x, y, z)), planks);
        var sandy = _args.ContainsKey("sand-on-top");
        var reach = sandy ? 4 : 5;
        for (var dx = 1; dx <= reach; dx++)
            _net.SetCellsEverywhere(Metre(new BlockPos(x + dx * B, top, z)), planks);
        _net.SetCellsEverywhere(Metre(new BlockPos(x + reach * B, top - B, z)), planks);
        if (sandy)
        {
            // Sand on the beam, to ride it down and pour off when it lands tipped; and more dropped onto it after.
            // The beam is a deck three wide here, or the sand would slide off its sides before it comes loose.
            var sand = _content.BlockId(BaseBlocks.SandId);
            for (var dx = 1; dx <= reach; dx++)
            for (var dz = -1; dz <= 1; dz += 2)
                _net.SetCellsEverywhere(Metre(new BlockPos(x + dx * B, top, z + dz * B)), planks);
            for (var dx = 1; dx <= reach; dx++)
                _net.SetCellsEverywhere(Metre(new BlockPos(x + dx * B, top + B, z)), sand, worked: false);
            // And a flat slab dropped beside it, level, for sand to land on and stay.
            // (From just over the ground: from higher it would break on landing.)
            var slab = new List<(BlockPos, ushort, bool, byte, byte)>();
            var over = 0;
            for (var dx = 0; dx < 4; dx++)
            for (var dz = 0; dz < 4; dz++)
                over = Math.Max(over, world.Generator.SurfaceHeight(x + dx * B, z + (4 + dz) * B) + 2 * B);
            for (var dx = 0; dx < 4; dx++)
            for (var dz = 0; dz < 4; dz++)
                slab.AddRange(Metre(new BlockPos(x + dx * B, over, z + (4 + dz) * B)).Select(p => (p, cobble, true, (byte)0, (byte)0)));
            GetTree().CreateTimer(delay).Timeout += () => _net.Bodies.Spawn(slab, drops: true);
            GetTree().CreateTimer(delay + 2.5).Timeout += () =>
            {
                for (var k = 0; k < 2; k++)
                    _net.SetCellsEverywhere(Metre(new BlockPos(x + B, top + (8 + k) * B, z + 5 * B)), sand, worked: false);
            };
            GetTree().CreateTimer(delay + 4).Timeout += () =>
            {
                // Over wherever the beam ended up: the first column, looking down, with a body under it.
                var space = _player!.GetWorld3D().DirectSpaceState;
                for (var dx = -2; dx <= 8; dx++)
                for (var dz = -4; dz <= 4; dz++)
                {
                    var middle = Cells.Corner(new BlockPos(x + dx * B, top + 3 * B, z + dz * B)) + new Vector3(0.5f, 0, 0.5f) * Cells.Size * B;
                    var hit = space.IntersectRay(PhysicsRayQueryParameters3D.Create(middle, middle + Vector3.Down * 20 * Cells.Size * B, PhysicsLayers.Bodies));
                    if (hit.Count == 0)
                        continue;
                    GD.Print($"Demo float: dropping sand over the beam at {x + dx * B},{z + dz * B}.");
                    for (var k = 0; k < 3; k++)
                        _net.SetCellsEverywhere(Metre(new BlockPos(x + dx * B, top + (3 + k) * B, z + dz * B)), sand, worked: false);
                    return;
                }
            };
        }
        if (!_args.ContainsKey("at"))
        {
            _player!.PlaceAt(Cells.Corner(new BlockPos(x, ground, z)) + new Vector3(2.5f, 1.5f, 9.5f));
            _player.Look(0, 12);
        }
        GD.Print($"Demo float: post at {x},{ground},{z}.");
        var cut = Metre(new BlockPos(x, ground + B, z));
        GetTree().CreateTimer(delay).Timeout += () =>
        {
            var removed = Holding(world, cut);
            _net.SetCellsEverywhere(cut, GameContent.Air);
            _net.AfterRemoved(removed, null, drops: true);
        };
    }

    /// <summary>
    /// Debug: in front of spawn, after <paramref name="delay"/> seconds, drops a 1 × 3 × 1 m column
    /// of sand from 4 m up, and puts a 2 m wide block of sand on a 2 m plank post so half of it
    /// hangs over. Both should fall and heap up at about 45°.
    /// </summary>
    private void DemoSand(VoxelWorld world, double delay)
    {
        var sand = _content.BlockId(BaseBlocks.SandId);
        var planks = _content.BlockId(BaseBlocks.OakPlanksId);
        var spawn = Cells.At(_net.LocalSpawn.Feet);
        var (x, z) = (spawn.X, spawn.Z - 6 * B);
        var ground = world.Generator.SurfaceHeight(x, z) + 1;
        if (!_args.ContainsKey("at"))
        {
            _player!.PlaceAt(Cells.Corner(new BlockPos(x, ground, z)) + new Vector3(2.5f, 4f, 12f));
            _player.Look(0, -25);
        }
        var postX = x + 4 * B;
        var postGround = world.Generator.SurfaceHeight(postX, z) + 1;
        for (var y = postGround; y < postGround + 2 * B; y += B)
            _net.SetCellsEverywhere(Metre(new BlockPos(postX, y, z)), planks);
        GD.Print($"Demo sand: column at {x},{ground + 4 * B},{z}; post at {postX},{postGround},{z}.");
        GetTree().CreateTimer(delay).Timeout += () =>
        {
            var column = VoxelWorld.Box(new BlockPos(x, ground + 4 * B, z), new BlockPos(x + B - 1, ground + 7 * B - 1, z + B - 1)).ToList();
            _net.SetCellsEverywhere(column, sand, worked: false);
            var top = postGround + 2 * B;
            var slab = VoxelWorld.Box(new BlockPos(postX, top, z), new BlockPos(postX + 2 * B - 1, top + B - 1, z + B - 1)).ToList();
            _net.SetCellsEverywhere(slab, sand, worked: false);
        };
    }

    /// <summary>
    /// Debug: a grass platform high in the air with a row of grown trees on it (three oaks and
    /// three pines, or six of one kind), and the player at the front looking at them.
    /// </summary>
    private void DemoTrees(VoxelWorld world, string kind)
    {
        var species = kind switch
        {
            "oak" => Enumerable.Repeat(TreeSpecies.Oak, 6).ToList(),
            "pine" => Enumerable.Repeat(TreeSpecies.Pine, 6).ToList(),
            _ => [TreeSpecies.Oak, TreeSpecies.Oak, TreeSpecies.Oak, TreeSpecies.Pine, TreeSpecies.Pine, TreeSpecies.Pine],
        };
        var spawn = Cells.At(_net.LocalSpawn.Feet);
        var y = world.Generator.SurfaceHeight(spawn.X, spawn.Z) + 60 * B;
        const int spacing = 14 * B;
        var width = species.Count * spacing;
        var (x0, z0) = (spawn.X - width / 2, spawn.Z - 12 * B);
        var grass = _content.BlockId(BaseBlocks.GrassId);
        _net.SetCellsEverywhere(VoxelWorld.Box(new BlockPos(x0 - 2 * B, y, z0 - 12 * B), new BlockPos(x0 + width + 2 * B, y, z0 + 26 * B)).ToList(), grass);
        for (var i = 0; i < species.Count; i++)
            _net.GrowTree(species[i], (ulong)(i * 7919 + 17), new BlockPos(x0 + spacing / 2 + i * spacing, y + 1, z0));
        if (!_args.TryGetValue("at", out var at))
        {
            _player!.PlaceAt(Cells.Corner(new BlockPos(spawn.X, y + 1, z0 + 25 * B)));
            _player.Look(0, 8);
        }
        else if (at.Split(',') is [var ax, var ay, var az] &&
            float.TryParse(ax, CultureInfo.InvariantCulture, out var atX) &&
            float.TryParse(ay, CultureInfo.InvariantCulture, out var atY) &&
            float.TryParse(az, CultureInfo.InvariantCulture, out var atZ))
            _player!.PlaceAt(new Vector3(atX, atY, atZ)); // again, now the platform is there
        GD.Print($"Demo trees: {string.Join(", ", species)}, from x = {x0 + spacing / 2} every {spacing} m, at y = {y + 1}, z = {z0}.");
    }

    /// <summary>
    /// Checks sneaking at an edge: the player stands on a pillar, then sneaks forward off it for
    /// three seconds. They should stop at the edge, not fall. Prints where they ended up.
    /// </summary>
    private void DemoSneak(VoxelWorld world)
    {
        var spawn = Cells.At(_net.LocalSpawn.Feet);
        var (x, z) = (spawn.X, spawn.Z);
        var ground = world.Generator.SurfaceHeight(x, z);
        var top = ground + 4 * B; // first air cell above the pillar
        var pillar = VoxelWorld.Box(new BlockPos(x - 6, ground - 2 * B, z - 6), new BlockPos(x + 5, top - 1, z + 5)).ToList();
        _net.SetCellsEverywhere(pillar, _content.BlockId(BaseBlocks.CobblestoneId));
        var topMeters = top * Cells.Size;
        _player!.PlaceAt(new Vector3(x * Cells.Size, topMeters + 0.1f, z * Cells.Size));
        _player.Look(0, -30);
        GD.Print($"Demo sneak: pillar top at y {topMeters:0.00} m, edge at z {(z - 6) * Cells.Size:0.00} m.");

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
                    GD.Print($"Demo sneak: after 3 s of sneaking forward, feet at {feet:0.00}: {(feet.Y > topMeters - 0.2f ? "stopped at the edge" : "FELL OFF")}.");
                };
            };
        };
    }

    /// <summary>
    /// Debug (<c>--demo-fly[=seconds]</c>, 30 s by default): carries the player north 20 m above
    /// the ground at 10 m/s, to see how loading new land holds up.
    /// </summary>
    private void DemoFly(double seconds)
    {
        if (!_player!.Flying)
        {
            Input.ParseInputEvent(new InputEventKey { Keycode = Godot.Key.F, PhysicalKeycode = Godot.Key.F, Pressed = true });
            Input.ParseInputEvent(new InputEventKey { Keycode = Godot.Key.F, PhysicalKeycode = Godot.Key.F, Pressed = false });
        }
        _flyLeft = seconds;
        GD.Print($"Demo fly: start {_player.GlobalPosition:0}");
    }

    private double _flyLeft;
    private float _flySpeed = 10f; // --demo-fly-speed=metres a second (sprint-flying is 44)

    private void FlyStep(double delta)
    {
        if (_flyLeft <= 0 || _player is null)
            return;
        _flyLeft -= delta;
        var p = _player.GlobalPosition + new Vector3(0, 0, -_flySpeed * (float)delta);
        var ground = GroundMeters(_net.World!, Grid.Cell(p.X), Grid.Cell(p.Z));
        _player.PlaceAt(new Vector3(p.X, ground + 20, p.Z));
        _player.Look(0, -15);
        if (_flyLeft <= 0)
            GD.Print($"Demo fly: end {_player.GlobalPosition:0}");
    }

    private void DemoWalk()
    {
        void Key(Godot.Key key, bool down) => Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = down });
        GetTree().CreateTimer(1.0).Timeout += () =>
        {
            if (_player!.Flying)
            {
                Key(Godot.Key.F, true); // stop flying
                Key(Godot.Key.F, false);
            }
            GetTree().CreateTimer(1.5).Timeout += () =>
            {
                var start = _player!.GlobalPosition;
                GD.Print($"Demo walk: start {start:0.00}");
                Key(Godot.Key.W, true);
                for (var i = 1; i <= 8; i++)
                {
                    var t = i * 0.5;
                    GetTree().CreateTimer(t).Timeout += () =>
                        GD.Print($"Demo walk: t {t:0.0}s feet {_player.GlobalPosition:0.00}, walked {new Vector2(_player.GlobalPosition.X - start.X, _player.GlobalPosition.Z - start.Z).Length():0.00} m, rose {_player.GlobalPosition.Y - start.Y:0.00} m");
                }
                _walkCamera = [];
                GetTree().CreateTimer(4.2).Timeout += () =>
                {
                    Key(Godot.Key.W, false);
                    // How smooth the view (and the avatar, in third person) was: big jumps and sharp changes in height show as jitter.
                    void Report(string what, List<float> ys)
                    {
                        double bump = 0, biggest = 0;
                        for (var i = 2; i < ys.Count; i++)
                            bump += Math.Abs(ys[i] - 2 * ys[i - 1] + ys[i - 2]);
                        for (var i = 1; i < ys.Count; i++)
                            biggest = Math.Max(biggest, Math.Abs(ys[i] - ys[i - 1]));
                        GD.Print($"Demo walk: {what} rose {ys[^1] - ys[0]:0.00} m over {ys.Count} ticks; bumpiness {bump:0.000} m, biggest tick jump {biggest * 100:0.0} cm");
                    }
                    Report("view", _walkCamera!);
                    if (_walkAvatar is { Count: > 2 })
                        Report("avatar", _walkAvatar);
                    _walkCamera = _walkAvatar = null;
                };
            };
        };
    }

    /// <summary>
    /// Checks being crushed: a slab of cobblestone drops onto the player. They must never be
    /// pushed into or through the ground: at worst stuck inside it, suffocating. Prints their
    /// height and state over time.
    /// </summary>
    /// <summary>
    /// Debug: impact damage in front of spawn. A stone block dropped onto a cobblestone pad cracks
    /// both; one dropped lower onto the grass cracks it; a plank block dropped onto the grass
    /// cracks itself; a stone dart drops through a glass pane on posts. Then look (or take a screenshot).
    /// </summary>
    private void DemoImpact(VoxelWorld world)
    {
        var spawn = Cells.At(_net.LocalSpawn.Feet);
        var (x, z) = (spawn.X, spawn.Z - 7);
        var ground = world.Generator.SurfaceHeight(x, z) + 1;
        var cobble = _content.BlockId(BaseBlocks.CobblestoneId);
        var stone = _content.BlockId(BaseBlocks.StoneId);
        var glass = _content.BlockId(BaseBlocks.GlassId);
        _net.SetCellsEverywhere(VoxelWorld.Box(new BlockPos(x - 1, ground, z - 1), new BlockPos(x + 1, ground, z + 1)).ToList(), cobble);
        foreach (var (dx, dz) in new[] { (4, -1), (6, -1), (4, 1), (6, 1) })
            _net.SetCellsEverywhere(VoxelWorld.Box(new BlockPos(x + dx, ground, z + dz), new BlockPos(x + dx, ground + 2, z + dz)).ToList(), cobble);
        _net.SetCellsEverywhere(VoxelWorld.Box(new BlockPos(x + 4, ground + 3, z - 1), new BlockPos(x + 6, ground + 3, z + 1)).ToList(), glass);
        _player!.PlaceAt(new Vector3(x + 1.5f, ground + 2.5f, z + 5));
        if (!_args.ContainsKey("at"))
            _player.Look(0, -35);
        void Drop(int dx, int height, int dz, ushort? block = null) =>
            _net.Bodies.Spawn([(new BlockPos(x + dx, ground + height, z + dz), block ?? stone, true, (byte)0, (byte)0)], drops: true);
        GetTree().CreateTimer(1.0).Timeout += () =>
        {
            Drop(0, 9, 0);   // onto the pad: cracks both
            Drop(-4, 5, 0);  // onto the grass, gently: cracks it
            Drop(5, 9, 0);   // a dart through the glass
            Drop(-2, 7, 2, _content.BlockId(BaseBlocks.OakPlanksId)); // a plank block onto the grass: the plank cracks
        };
        GetTree().CreateTimer(4.0).Timeout += () => Drop(0, 9, 1); // the pad again, beside: cracks run on
        GD.Print($"Demo impact: pad at {x},{ground},{z}.");
    }

    private void DemoCrush(VoxelWorld world)
    {
        var spawn = Cells.At(_net.LocalSpawn.Feet);
        var (x, z) = (spawn.X, spawn.Z);
        var ground = world.Generator.SurfaceHeight(x, z) + 1;
        var cobble = _content.BlockId(BaseBlocks.CobblestoneId);
        var slab = VoxelWorld.Box(new BlockPos(x - 6, ground + 4 * B, z - 6), new BlockPos(x + 5, ground + 6 * B - 1, z + 5)).ToList();
        var hook = VoxelWorld.Box(new BlockPos(x + 6, ground + 5 * B, z - 2), new BlockPos(x + 9, ground + 6 * B - 1, z + 1)).ToList();
        _net.SetCellsEverywhere(slab, cobble);
        _net.SetCellsEverywhere(hook, cobble);
        var groundMeters = ground * Cells.Size;
        _player!.PlaceAt(new Vector3(x * Cells.Size, groundMeters + 0.2f, z * Cells.Size));
        if (!_args.ContainsKey("at"))
            _player.Look(0, 0);
        GD.Print($"Demo crush: ground at y {groundMeters:0.00} m, slab at y {groundMeters + 4:0.00} m.");

        void Key(Godot.Key key, bool down) => Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = down });
        GetTree().CreateTimer(1.5).Timeout += () =>
        {
            Key(Godot.Key.F, true); // stop flying
            Key(Godot.Key.F, false);
            GetTree().CreateTimer(1.0).Timeout += () =>
            {
                var removed = Holding(world, hook);
                _net.SetCellsEverywhere(hook, GameContent.Air);
                _net.AfterRemoved(removed, null, drops: true);
                for (var i = 1; i <= 12; i++)
                {
                    var t = i * 0.25;
                    GetTree().CreateTimer(t).Timeout += () =>
                        GD.Print($"Demo crush: t {t:0.00}s feet y {_player.GlobalPosition.Y:0.00} inside {_player.InsideBody} suffocation {_player.Suffocation:0.00}"
                            + (_player.GlobalPosition.Y < groundMeters - 0.5f ? "  BELOW GROUND" : ""));
                }
            };
        };
    }

    /// <summary>
    /// Debug: in front of spawn, digs a trench around a 2 × 2 m patch of natural ground and under
    /// it, then after <paramref name="delay"/> seconds removes the last metre holding it, so the
    /// patch drops into the hole. Then, a little later, digs out what it landed on.
    /// </summary>
    private void DemoUndercut(VoxelWorld world, double delay)
    {
        var spawn = Cells.At(_net.LocalSpawn.Feet);
        var x0 = spawn.X;
        var z0 = spawn.Z - 7 * B;
        var top = world.Generator.SurfaceHeight(x0, z0);
        var under = top - 2 * B; // the patch is the two metres above this
        // A 4 × 4 m ring around the patch, from 2 m above the ground to 6 m down, and the 4 m under the patch, except one metre.
        var dig = new List<BlockPos>();
        foreach (var p in VoxelWorld.Box(new BlockPos(x0 - B, under - 4 * B + 1, z0 - B), new BlockPos(x0 + 3 * B - 1, top + 2 * B, z0 + 3 * B - 1)))
        {
            var inPatch = p.X >= x0 && p.X < x0 + 2 * B && p.Z >= z0 && p.Z < z0 + 2 * B;
            if (!inPatch || p.Y <= under)
                dig.Add(p);
        }
        var last = Metre(new BlockPos(x0, under - B + 1, z0));
        var keep = last.ToHashSet();
        dig.RemoveAll(keep.Contains);
        _net.SetCellsEverywhere(dig, GameContent.Air);
        if (!_args.ContainsKey("at"))
        {
            _player!.PlaceAt(Cells.Corner(new BlockPos(x0, top, z0)) + new Vector3(1f, 3f, 7f));
            _player.Look(0, -25);
        }
        GD.Print($"Demo undercut: patch at {x0},{top},{z0}.");
        GetTree().CreateTimer(delay).Timeout += () =>
        {
            var removed = Holding(world, last);
            _net.SetCellsEverywhere(last, GameContent.Air);
            _net.AfterRemoved(removed, null, drops: true);
        };
        GetTree().CreateTimer(delay + 2.5).Timeout += () =>
        {
            var floor = VoxelWorld.Box(new BlockPos(x0 - B, under - 8 * B + 1, z0 - B), new BlockPos(x0 + 3 * B - 1, under - 4 * B, z0 + 3 * B - 1)).ToList();
            GD.Print("Demo undercut: digging out the floor under it.");
            _net.SetCellsEverywhere(floor, GameContent.Air);
        };
    }

    /// <summary>Debug: digs a pit and builds a small wall in front of spawn, to check how player work looks.</summary>
    /// <summary>
    /// <c>--demo-far-build</c>: past the render distance, 350 m north of spawn, a hollow cobblestone
    /// tower 12 m across and 40 m tall in a clearing 80 m wide (the trees cut down) beside a pit
    /// 16 m across and 6 deep: the long view should show all three.
    /// </summary>
    private static void MakeDemoFarBuild(VoxelWorld world)
    {
        var generator = world.Generator;
        var content = world.Content;
        var cobble = content.BlockId(BaseBlocks.CobblestoneId);
        const int cx = 0, cz = -350;
        for (var z = cz - 40; z <= cz + 40; z++)
        for (var x = cx - 40; x <= cx + 40; x++)
        {
            var ground = generator.SurfaceHeight(x, z);
            for (var y = ground - 2; y <= ground + 40; y++)
            {
                var pos = new BlockPos(x, y, z);
                var id = world.GetBlock(pos);
                if (content.BranchTable[id] || content.Block(id).Sound == BlockSound.Leaves)
                    world.SetBlock(pos, GameContent.Air);
            }
            if (Math.Abs(x - cx - 22) <= 8 && Math.Abs(z - cz) <= 8)
                for (var y = ground - 6; y <= ground; y++)
                    world.SetBlock(new BlockPos(x, y, z), GameContent.Air);
        }
        var floor = generator.SurfaceHeight(cx, cz) + 1;
        for (var y = floor; y < floor + 40; y++)
        for (var z = cz - 6; z < cz + 6; z++)
        for (var x = cx - 6; x < cx + 6; x++)
            if (x == cx - 6 || x == cx + 5 || z == cz - 6 || z == cz + 5 || y == floor + 39)
                world.SetBlock(new BlockPos(x, y, z), cobble);
        GD.Print($"Demo far build: a tower at {cx},{floor},{cz}, a clearing round it, a pit to its east");
    }

    private static void MakeDemoEdits(VoxelWorld world)
    {
        var content = world.Content;
        var stone = content.BlockId(BaseBlocks.StoneId);
        var sand = content.BlockId(BaseBlocks.SandId);
        for (var x = -2 * B; x < B; x++)
        for (var z = -6 * B; z < -3 * B; z++)
        {
            var top = world.Generator.SurfaceHeight(x, z);
            world.SetCells(VoxelWorld.Box(new BlockPos(x, top - 3 * B + 1, z), new BlockPos(x, top, z)), GameContent.Air);
        }
        for (var bx = 2; bx <= 4; bx++)
        {
            var x = bx * B;
            var top = world.Generator.SurfaceHeight(x, -5 * B) + 1;
            for (var by = 0; by < 2; by++)
                world.SetCells(Metre(new BlockPos(x, top + by * B, -5 * B)), bx == 3 ? sand : stone);
        }
    }

    /// <summary>Debug: rains a mix of items onto the slope in front of spawn, and a few onto the player.</summary>
    /// <summary>
    /// Debug: a stone hall 20 m under spawn (x −10…10, z −10…10, floor at ground − 20), lit by a
    /// warm lamp and red, green and blue lamps, with a shaft of daylight in one corner.
    /// </summary>
    private void MakeDemoLight(VoxelWorld world)
    {
        var content = world.Content;
        var stone = content.BlockId(BaseBlocks.StoneId);
        var floor = world.Generator.SurfaceHeight(0, 0) - 20;
        void Fill(int x0, int y0, int z0, int x1, int y1, int z1, ushort id) =>
            world.SetCells(VoxelWorld.Box(new BlockPos(x0, y0, z0), new BlockPos(x1, y1, z1)), id);
        Fill(-11, floor - 1, -11, 11, floor + 7, 11, stone);
        Fill(-10, floor, -10, 10, floor + 6, 10, GameContent.Air);
        Fill(-3, floor, -3, 3, floor + 2, 3, stone); // a block in the middle to cast colours round
        world.SetBlock(new BlockPos(-8, floor + 1, 0), content.BlockId(BaseBlocks.RedLampId));
        world.SetBlock(new BlockPos(8, floor + 1, 0), content.BlockId(BaseBlocks.BlueLampId));
        world.SetBlock(new BlockPos(0, floor + 1, -8), content.BlockId(BaseBlocks.GreenLampId));
        world.SetBlock(new BlockPos(0, floor + 5, 6), content.BlockId(BaseBlocks.LampId));
        Fill(8, floor + 7, 8, 9, floor + 40, 9, GameContent.Air); // daylight down a shaft
    }

    private void MakeDemoDrops(VoxelWorld world)
    {
        var content = world.Content;
        var items = content.Items.Select(e => e.RuntimeId).ToArray();
        var random = new Random(7);
        for (var i = 0; i < 40; i++)
        {
            var x = -3 + random.NextSingle() * 6;
            var z = -9 + random.NextSingle() * 5;
            var y = GroundMeters(world, Grid.Cell(x), Grid.Cell(z)) + 1 + random.NextSingle() * 3;
            var item = items[i % items.Length];
            var stack = new ItemStack(item, (1 + random.Next(i % 3 == 0 ? 40 : 3)) * content.Item(item).Unit / (i % 2 == 0 ? 1 : 8));
            _net.Items.Spawn(stack, new Vector3(x, y, z), Quaternion.Identity,
                new Vector3(random.NextSingle() - 0.5f, 0, random.NextSingle() - 0.5f), Vector3.One * (random.NextSingle() * 4), 0.5);
        }
        var feet = _net.LocalSpawn.Feet;
        for (var i = 0; i < 6; i++)
        {
            var item = items[i % items.Length];
            _net.Items.Spawn(new ItemStack(item, (i + 1) * 11 + i % 3 * 9 * content.Item(item).Unit), feet + new Vector3(0, 2 + i * 0.3f, 0),
                Quaternion.Identity, Vector3.Zero, Vector3.Zero, 0.5);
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

    /// <summary>The colours of a clear sky and of the haze it shades distant land with.</summary>
    private static class Haze
    {
        public static readonly Color Top = new(0.26f, 0.45f, 0.78f);
        public static readonly Color Horizon = new(0.70f, 0.79f, 0.89f);
    }

    private static WorldEnvironment CreateEnvironment()
    {
        var environment = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky
            {
                // A clear day: deep blue overhead, paling to a bright hazy blue at the horizon. Below
                // the horizon the same haze (past the edge of the drawn world there is no dark band).
                SkyMaterial = new ProceduralSkyMaterial
                {
                    SkyTopColor = Haze.Top,
                    SkyHorizonColor = Haze.Horizon,
                    SkyCurve = 0.12f,
                    GroundHorizonColor = Haze.Horizon,
                    GroundBottomColor = Haze.Horizon,
                    GroundCurve = 0.02f,
                    SunAngleMax = 30f,
                    SunCurve = 0.12f,
                },
            },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            TonemapMode = Godot.Environment.ToneMapper.Filmic,
            // Bloom round what is brighter than white (lamps, lava), nothing else.
            GlowEnabled = true,
            GlowHdrThreshold = 1.1f,
            GlowIntensity = 0.6f,
            GlowBloom = 0.05f,
            // The air of a clear day: haze thickens with distance, a quarter of the way to the sky's
            // colour at 2 km, half at 6 km, nearly all of it past 20 km, so ranges a few kilometres
            // off stand out pale and blue and the land melts into the horizon long before the drawn
            // world (FarTerrain) ends. It is the colour of the sky behind it (aerial perspective),
            // so a far hill and the sky beside it meet without a seam.
            FogEnabled = true,
            FogMode = Godot.Environment.FogModeEnum.Exponential,
            FogDensity = 0.00013f,
            FogLightColor = Haze.Horizon,
            FogSkyAffect = 0f,
            FogAerialPerspective = 1f,
        };
        return new WorldEnvironment { Name = "Environment", Environment = environment };
    }
}
