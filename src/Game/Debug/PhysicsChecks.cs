using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Automs.Game.Net;
using Automs.Game.Player;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Debug;

/// <summary>
/// Physics checks (<c>--physics-checks[=name,name]</c>, run with <c>--creative</c>): scripted
/// scenes in the real game, each measured and reported as PASS or FAIL. The game quits when they
/// are done, with the number of failures as its exit code, so they can run headless.
/// </summary>
/// <remarks>
/// <para>Each scene gets its own stone floor high in the sky, far enough from the others that
/// they can't touch, and nothing else near it. Bodies are made directly from cells.</para>
/// <para>What is checked is behaviour you'd see, with some slack: a seesaw stays level, a weight
/// on one end tips it, the spin a push gives matches the body's real inertia, a player stepping
/// on an end tips it, and so on.</para>
/// </remarks>
public sealed partial class PhysicsChecks : Node
{
    private const float BodyGravity = 9.8f * 1.5f;

    private readonly NetSession _net;
    private readonly VoxelWorld _world;
    private readonly PlayerController _player;
    private readonly HashSet<string>? _only;
    private readonly GameContent _content;
    private int _area;

    public PhysicsChecks(NetSession net, VoxelWorld world, PlayerController player, string filter)
    {
        _net = net;
        _world = world;
        _player = player;
        _content = world.Content;
        _only = string.IsNullOrWhiteSpace(filter) ? null : filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
    }

    public PhysicsChecks() : this(null!, null!, null!, "") { }

    private ushort Stone => _content.BlockId(BaseBlocks.StoneId);
    private ushort Planks => _content.BlockId(BaseBlocks.OakPlanksId);
    private ushort Sand => _content.BlockId(BaseBlocks.SandId);
    private ushort Cobble => _content.BlockId(BaseBlocks.CobblestoneId);

    private List<(string Name, Func<BlockPos, Task<string?>> Run)> Checks() =>
    [
        ("balance", Balance),
        ("weight-on-end", WeightOnEnd),
        ("l-tips", LTips),
        ("l-stands", LStands),
        ("inertia-mixed", InertiaMixed),
        ("inertia-l", InertiaL),
        ("spin-mixed", SpinMixed),
        ("drop-impact", DropImpact),
        ("player-weight", PlayerWeight),
        ("player-landing", PlayerLanding),
        ("player-push", PlayerPush),
        ("player-push-heavy", PlayerPushHeavy),
        ("item-weight", ItemWeight),
        ("sand-impact", SandImpact),
        ("overhang-holds", OverhangHolds),
        ("overhang-breaks", OverhangBreaks),
        ("load-breaks", LoadBreaks),
        ("tree-fell", TreeFell),
        ("impact-dust", ImpactDust),
        ("impact-adds-up", ImpactAddsUp),
        ("impact-crater", ImpactCrater),
        ("glass-dart", GlassDart),
        ("glass-dart-built", GlassDartBuilt),
        ("bodies-both-hurt", BodiesBothHurt),
        ("damage-cracks-saved", DamageCracksSaved),
        ("physgun", Physgun),
    ];

    public override void _Ready() => _ = RunAll();

    private async Task RunAll()
    {
        // Let the world and the player settle in first.
        await Seconds(1.5);
        var results = new List<(string, string?)>();
        foreach (var (name, run) in Checks())
        {
            if (_only is not null && !_only.Contains(name))
                continue;
            var area = NextArea();
            string? failure;
            try
            {
                failure = await run(area);
            }
            catch (Exception e)
            {
                failure = $"threw {e.GetType().Name}: {e.Message}";
            }
            results.Add((name, failure));
            GD.Print(failure is null ? $"CHECK {name}: PASS" : $"CHECK {name}: FAIL: {failure}");
            ParkPlayer(area);
        }
        var failed = results.Count(r => r.Item2 is not null);
        GD.Print($"CHECKS: {results.Count - failed} passed, {failed} failed{(failed > 0 ? ": " + string.Join(", ", results.Where(r => r.Item2 is not null).Select(r => r.Item1)) : "")}");
        GetTree().Quit(failed);
    }

    // ── Scenes ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The physgun: a stone block is picked up, carried up into the air to where it's held,
    /// frozen there (it stays, no gravity), then unfrozen (it falls). A dropped item is carried too.
    /// </summary>
    private async Task<string?> Physgun(BlockPos at)
    {
        var id = await SpawnBody(at.Offset(0, Grid.BlockCells, 0), [(Vector3I.Zero, Stone)]);
        await Seconds(1);
        if (_net.Bodies.State(id) is not { } start)
            return "no body";
        var com = start.CenterOfMass;
        var eye = com + new Vector3(0, 1, 6);
        _player.PlaceAt(eye - new Vector3(0, 1.5f, 0));
        await PhysicsFrames(5);
        _net.PhysgunGrab(eye, (com - eye).Normalized());
        await PhysicsFrames(2);
        if (_net.LocalBeam is not { } beam || beam.Kind != NetSession.CarryKind.Body || beam.Id != id)
            return "the physgun didn't pick the block up";
        // Hold it up and to the side, 5 m out.
        var aim = new Vector3(0.4f, 0.5f, -1).Normalized();
        var target = eye + aim * 5;
        for (var i = 0; i < 90; i++)
        {
            _net.PhysgunMove(eye, aim, 5, i < 30 ? new Vector2(0.03f, 0) : Vector2.Zero);
            await PhysicsFrames(1);
        }
        if (_net.BeamEnd(beam) is not { } held)
            return "the carried block is gone";
        var off = held.DistanceTo(target);
        if (off > 0.3f)
            return $"carried to {off:0.00} m from where it's held (want under 0.3)";
        var turned = Mathf.RadToDeg(_net.Bodies.State(id)?.Cells.Basis.GetEuler().Y ?? 0);
        _net.PhysgunRelease(freeze: true);
        await Seconds(2);
        if (_net.Bodies.State(id) is not { } frozen)
            return "the block is gone once frozen";
        var drift = _net.BeamEnd(beam) is { } end ? end.DistanceTo(held) : frozen.CenterOfMass.DistanceTo(com);
        if (!frozen.Frozen || drift > 0.1f)
            return $"didn't stay frozen: drifted {drift:0.00} m";
        _net.PhysgunUnfreeze(eye, (frozen.CenterOfMass - eye).Normalized());
        await Seconds(1);
        if (_net.Bodies.State(id) is not { } after)
            return "the block is gone once unfrozen";
        var fell = frozen.CenterOfMass.Y - after.CenterOfMass.Y;
        if (fell < 1)
            return $"fell only {fell:0.00} m once unfrozen (want over 1)";

        // A dropped item, carried up 3 m.
        var cobble = _content.ItemId(BaseBlocks.CobblestoneId);
        var spot = Cells.Corner(at.Offset(4 * Grid.BlockCells, Grid.BlockCells, 0)) + new Vector3(0.5f, 0.3f, 0.5f);
        _net.Items.Spawn(new ItemStack(cobble, 64), spot, Quaternion.Identity, Vector3.Zero, Vector3.Zero, 30);
        await Seconds(1);
        var item = _net.Items.Ray(spot + new Vector3(0, 2, 4), (spot - (spot + new Vector3(0, 2, 4))).Normalized(), 20);
        if (item is null)
            return "no item to pick up";
        if (_net.Items.PositionOf(item.Value.Id) is not { } itemAt)
            return "the item is gone";
        eye = itemAt + new Vector3(0, 2, 4);
        _player.PlaceAt(eye - new Vector3(0, 1.5f, 0));
        await PhysicsFrames(5);
        _net.PhysgunGrab(eye, (itemAt - eye).Normalized());
        await PhysicsFrames(2);
        if (_net.LocalBeam is not { Kind: NetSession.CarryKind.Item })
            return "the physgun didn't pick the item up";
        target = itemAt + Vector3.Up * 3;
        for (var i = 0; i < 60; i++)
        {
            _net.PhysgunMove(eye, (target - eye).Normalized(), eye.DistanceTo(target), Vector2.Zero);
            await PhysicsFrames(1);
        }
        if (_net.Items.PositionOf(item.Value.Id) is not { } carried)
            return "the carried item is gone";
        _net.PhysgunRelease(freeze: false);
        return carried.DistanceTo(target) < 0.3f
            ? Note($"block carried to {off:0.00} m of the aim, turned {turned:0}°, frozen (drift {drift:0.000} m), fell {fell:0.0} m unfrozen; item carried to {carried.DistanceTo(target):0.00} m")
            : $"item carried to {carried.DistanceTo(target):0.00} m from where it's held (want under 0.3)";
    }

    /// <summary>A plank beam nine long, centred on a stone post three high: it stays level.</summary>
    private async Task<string?> Balance(BlockPos at)
    {
        var beam = await Seesaw(at);
        await Seconds(4);
        var tilt = Tilt(beam);
        return Math.Abs(tilt) < 3 ? Note($"tilt {tilt:0.0}°") : $"tilted {tilt:0.0}° (want under 3°)";
    }

    /// <summary>The same beam with a stone block on its +X end: that end goes down.</summary>
    private async Task<string?> WeightOnEnd(BlockPos at)
    {
        var beam = await Seesaw(at, extra: [(new Vector3I(8, 1, 0), Stone)]);
        await Seconds(4);
        var tilt = Tilt(beam);
        return tilt < -10 ? Note($"tilt {tilt:0.0}°") : $"tilt {tilt:0.0}° (want the +X end down, under −10°)";
    }

    /// <summary>
    /// A Γ: a post four high with a stone arm four long off its top, foot on the floor. It tips
    /// toward the arm (and ends up propped on the arm's tip, some 40° over).
    /// </summary>
    private async Task<string?> LTips(BlockPos at)
    {
        var cells = new List<(Vector3I, ushort)>();
        for (var y = 0; y < 4; y++)
            cells.Add((new Vector3I(0, y, 0), Planks));
        for (var x = 1; x <= 4; x++)
            cells.Add((new Vector3I(x, 3, 0), Stone));
        var id = await SpawnBody(at.Offset(0, 1, 0), cells);
        await Seconds(4);
        var up = Up(id);
        var lean = _net.Bodies.State(id)!.Value.Cells.Basis.Y.X;
        return up < 0.9f && lean > 0 ? Note($"up·Y {up:0.00}, leaning toward the arm") : $"up·Y {up:0.00}, lean {lean:0.00} (want under 0.9, toward +X)";
    }

    /// <summary>An L: the same post with its arm along the floor. It stands.</summary>
    private async Task<string?> LStands(BlockPos at)
    {
        var cells = new List<(Vector3I, ushort)>();
        for (var y = 0; y < 4; y++)
            cells.Add((new Vector3I(0, y, 0), Planks));
        for (var x = 1; x <= 4; x++)
            cells.Add((new Vector3I(x, 0, 0), Stone));
        var id = await SpawnBody(at.Offset(0, 1, 0), cells);
        await Seconds(4);
        var up = Up(id);
        return up > 0.98f ? Note($"up·Y {up:0.00}") : $"fell over (up·Y {up:0.00})";
    }

    /// <summary>
    /// A beam of four stone and four planks, in the air: the engine's inertia (world frame) is
    /// what its cells add up to, heavy end and all.
    /// </summary>
    private async Task<string?> InertiaMixed(BlockPos at)
    {
        var cells = new List<(Vector3I, ushort)>();
        for (var x = 0; x < 8; x++)
            cells.Add((new Vector3I(x, 0, 0), x < 4 ? Stone : Planks));
        var id = await SpawnBody(at.Offset(0, 8, 0), cells, waitAwake: true);
        return CompareInertia(id);
    }

    /// <summary>An L of stone and planks, in the air: its inertia has products (tilted principal axes) too.</summary>
    private async Task<string?> InertiaL(BlockPos at)
    {
        var cells = new List<(Vector3I, ushort)>();
        for (var y = 0; y < 5; y++)
            cells.Add((new Vector3I(0, y, 0), Planks));
        for (var x = 1; x < 4; x++)
            cells.Add((new Vector3I(x, 0, 0), Stone));
        cells.Add((new Vector3I(3, 0, 1), Stone));
        var id = await SpawnBody(at.Offset(0, 8, 0), cells, waitAwake: true);
        return CompareInertia(id);
    }

    /// <summary>
    /// The L again, given a twist (an angular impulse, mostly about world Y): it spins at the rate
    /// its cells' inertia says, around the axis it says (not only the twist's).
    /// </summary>
    private async Task<string?> SpinMixed(BlockPos at)
    {
        var cells = new List<(Vector3I, ushort)>();
        for (var y = 0; y < 5; y++)
            cells.Add((new Vector3I(0, y, 0), Planks));
        for (var x = 1; x < 4; x++)
            cells.Add((new Vector3I(x, 0, 0), Stone));
        var id = await SpawnBody(at.Offset(0, 8, 0), cells, waitAwake: true);
        var s = _net.Bodies.State(id)!.Value;
        var twist = new Vector3(0, 40f, 15f); // N·m·s
        // A twist is two opposite pushes either side of the centre of mass: 2 (arm × push).
        var arm = new Vector3(0.5f, 0, 0);
        var push = twist.Cross(arm) / (2 * arm.LengthSquared());
        var applied = 2 * arm.Cross(push);
        var before = s.Angular;
        _net.Bodies.Push(id, s.CenterOfMass + arm, push);
        _net.Bodies.Push(id, s.CenterOfMass - arm, -push);
        await PhysicsFrames(1);
        var after = _net.Bodies.State(id)!.Value;
        var expected = ExpectedInertia(id).Inverse() * applied + before;
        var got = after.Angular;
        var error = (got - expected).Length() / expected.Length();
        return error < 0.03f ? Note($"spin {got:0.000}, cells say {expected:0.000}") : $"spin {got:0.000}, cells say {expected:0.000} ({error:P0} off)";
    }

    /// <summary>A stone block dropped from four metres onto one end of a level seesaw tips it.</summary>
    private async Task<string?> DropImpact(BlockPos at)
    {
        var beam = await Seesaw(at, extra: [(new Vector3I(0, 1, 0), Stone)]);
        // Balanced again with a second stone on the other end: the drop is what decides.
        await AddToBody(beam, new Vector3I(8, 1, 0), Stone);
        await Seconds(2);
        var before = Tilt(beam);
        await SpawnBody(at.Offset(4, 10, 0), [(Vector3I.Zero, Stone)]);
        var peak = await PeakSpin(beam, 1.5);
        var tilt = Tilt(beam);
        return peak > 0.3f ? Note($"peak spin {peak:0.00} rad/s, tilt {before:0.0}° → {tilt:0.0}°") : $"barely moved: peak spin {peak:0.00} rad/s (want over 0.3)";
    }

    /// <summary>The player stands on one end of a level seesaw: it tips.</summary>
    private async Task<string?> PlayerWeight(BlockPos at)
    {
        var beam = await Seesaw(at);
        await Seconds(1);
        await StandPlayer(PlankTop(beam, new Vector3I(8, 0, 0)));
        await Seconds(3);
        var tilt = Tilt(beam);
        return tilt < -10 ? Note($"tilt {tilt:0.0}°") : $"tilt {tilt:0.0}° with the player on the +X end (want under −10°)";
    }

    /// <summary>
    /// A seesaw with a stone counterweight on its −X end, too heavy for the player standing on the
    /// other end: stepping on gently does nothing, landing on it from six metres rocks it.
    /// </summary>
    private async Task<string?> PlayerLanding(BlockPos at)
    {
        var beam = await Seesaw(at, extra: [(new Vector3I(0, 1, 0), Stone)]);
        await Seconds(2);
        var end = PlankTop(beam, new Vector3I(8, 0, 0));
        await StandPlayer(end);
        var gentle = await PeakSpin(beam, 1.0);
        _player.PlaceAt(end + Vector3.Up * 6);
        await StopFlying();
        var landing = await PeakSpin(beam, 1.5);
        return gentle < 0.2f && landing > 0.3f && landing > gentle * 3
            ? Note($"peak spin stepping on {gentle:0.00}, landing {landing:0.00} rad/s")
            : $"peak spin stepping on {gentle:0.00} (want under 0.2), landing {landing:0.00} rad/s (want over 0.3 and three times that)";
    }

    /// <summary>The player walks into a loose plank block: it slides away.</summary>
    private async Task<string?> PlayerPush(BlockPos at)
    {
        var id = await SpawnBody(at.Offset(0, 1, -2), [(Vector3I.Zero, Planks)]);
        await Seconds(1);
        var start = _net.Bodies.State(id)!.Value.CenterOfMass;
        await WalkInto(at, start, 2.5);
        var moved = _net.Bodies.State(id)!.Value.CenterOfMass - start;
        moved.Y = 0;
        return moved.Length() > 0.5f ? Note($"moved {moved.Length():0.00} m") : $"moved only {moved.Length():0.00} m (want over 0.5)";
    }

    /// <summary>The player walks into a 3 × 2 × 3 block of stone: it doesn't budge.</summary>
    private async Task<string?> PlayerPushHeavy(BlockPos at)
    {
        var cells = new List<(Vector3I, ushort)>();
        for (var x = -1; x <= 1; x++)
        for (var y = 0; y < 2; y++)
        for (var z = -1; z <= 1; z++)
            cells.Add((new Vector3I(x, y, z), Stone));
        var id = await SpawnBody(at.Offset(0, 1, -3), cells);
        await Seconds(1);
        var start = _net.Bodies.State(id)!.Value.CenterOfMass;
        await WalkInto(at, start, 2.5);
        var moved = _net.Bodies.State(id)!.Value.CenterOfMass - start;
        moved.Y = 0;
        return moved.Length() < 0.2f ? Note($"moved {moved.Length():0.00} m") : $"moved {moved.Length():0.00} m (want under 0.2)";
    }

    /// <summary>A stack of 64 cobblestone dropped on one end of a level seesaw tips it.</summary>
    private async Task<string?> ItemWeight(BlockPos at)
    {
        var beam = await Seesaw(at);
        await Seconds(1);
        var cobble = _content.ItemId(BaseBlocks.CobblestoneId);
        _net.Items.Spawn(new ItemStack(cobble, 64), PlankTop(beam, new Vector3I(8, 0, 0)) + Vector3.Up * 0.6f, Quaternion.Identity, Vector3.Zero, Vector3.Zero, 30);
        await Seconds(4);
        var tilt = Tilt(beam);
        return tilt < -10 ? Note($"tilt {tilt:0.0}°") : $"tilt {tilt:0.0}° with 64 cobblestone on the +X end (want under −10°)";
    }

    /// <summary>
    /// A seesaw with a stone counterweight (down on its −X end, the other end raised some 30°,
    /// gentle enough for sand to stay on) and a 3 × 3 plank pad near its other end, and one sand
    /// block falling twelve metres onto the pad: too light to tip it lying there, but the hit rocks it.
    /// </summary>
    private async Task<string?> SandImpact(BlockPos at)
    {
        var extra = new List<(Vector3I, ushort)>();
        for (var y = 1; y <= 3; y++)
            extra.Add((new Vector3I(0, y, 0), Stone));
        for (var x = 6; x <= 8; x++)
        for (var z = -1; z <= 1; z += 2)
            extra.Add((new Vector3I(x, 0, z), Planks));
        var beam = await Seesaw(at, extra, height: 2);
        await Seconds(2);
        var pad = PlankTop(beam, new Vector3I(7, 0, 0));
        _net.SetCellsEverywhere([Cells.At(pad + Vector3.Up * 12)], Sand, worked: false);
        var peak = await PeakSpin(beam, 3);
        var caught = _net.Bodies.BlocksOf(beam).Count(b => b.Id == Sand);
        return caught > 0 && peak > 0.2f ? Note($"caught {caught}, peak spin {peak:0.00} rad/s")
            : $"caught {caught} sand, peak spin {peak:0.00} rad/s (want caught, and over 0.2)";
    }

    /// <summary>A plank beam reaching three metres out from a post, in the world: it stays up.</summary>
    private async Task<string?> OverhangHolds(BlockPos at)
    {
        var (post, reach) = BuildCantilever(at, 3);
        await Seconds(2);
        var standing = reach.Count(p => _world.GetBlock(p) == Planks);
        return standing == reach.Count ? Note($"{standing} of {reach.Count} standing")
            : $"{reach.Count - standing} of {reach.Count} cells fell";
    }

    /// <summary>
    /// A plank beam reaching twelve metres out from a post: far past what planks hold, it snaps
    /// at its root (where the bending is worst) and falls; the post stands.
    /// </summary>
    private async Task<string?> OverhangBreaks(BlockPos at)
    {
        var (post, reach) = BuildCantilever(at, 12);
        await Seconds(3);
        var standing = reach.Count(p => _world.GetBlock(p) == Planks);
        var postStands = _world.GetBlock(post) == Planks;
        return standing == 0 && postStands ? Note($"the beam broke off, the post stands")
            : $"{standing} of {reach.Count} beam cells still standing, post {(postStands ? "stands" : "gone")} (want the beam off, the post standing)";
    }

    /// <summary>
    /// A plank beam four out (well within its reach), then stone piled on its end: the load
    /// is too much and it breaks off.
    /// </summary>
    private async Task<string?> LoadBreaks(BlockPos at)
    {
        var (post, reach) = BuildCantilever(at, 4);
        await Seconds(1);
        var end = reach[^1];
        for (var y = 1; y <= 4; y++)
            _net.SetCellsEverywhere([end.Offset(0, y, 0)], Stone);
        await Seconds(3);
        var standing = reach.Count(p => _world.GetBlock(p) == Planks);
        return standing < reach.Count ? Note($"{standing} of {reach.Count} still standing")
            : "the beam held four stone on its end (want it to break)";
    }

    /// <summary>An oak grown on the floor and cut at its foot: it comes down and ends up lying (or in pieces), not standing.</summary>
    private async Task<string?> TreeFell(BlockPos at)
    {
        Fill(at.Offset(-12, 0, -12), at.Offset(12, 0, 12), _content.BlockId(BaseBlocks.GrassId), worked: false);
        var count = _net.GrowTree(TreeSpecies.Oak, 7, at.Offset(0, 1, 0));
        await Seconds(1);
        var before = _net.Bodies.Ids.ToHashSet();
        var foot = at.Offset(0, 1, 0);
        var removed = new List<(BlockPos, ushort)> { (foot, _world.GetBlock(foot)) };
        _net.SetCellsEverywhere([foot], GameContent.Air);
        _net.AfterRemoved(removed, Cells.Center(foot) + new Vector3(-3, 0, 0), drops: false);
        await Seconds(8);
        var bodies = _net.Bodies.Ids.Where(i => !before.Contains(i)).ToList();
        if (bodies.Count == 0)
            return $"no body came of the {count}-block oak";
        var biggest = bodies.MaxBy(i => _net.Bodies.State(i)!.Value.Count);
        var up = Up(biggest);
        return up < 0.7f ? Note($"{bodies.Count} bodies, the biggest lying (up·Y {up:0.00})") : $"the felled tree still stands (up·Y {up:0.00})";
    }

    /// <summary>A stone block set down from a metre and a half throws up no dust; dropped from eight, it does.</summary>
    private async Task<string?> ImpactDust(BlockPos at)
    {
        var before = _net.Bodies.Puffs;
        await SpawnBody(at.Offset(-3, 2, 0), [(Vector3I.Zero, Stone)], waitAwake: true);
        await Seconds(2);
        var soft = _net.Bodies.Puffs - before;
        before = _net.Bodies.Puffs;
        await SpawnBody(at.Offset(3, 9, 0), [(Vector3I.Zero, Stone)], waitAwake: true);
        await Seconds(3);
        var hard = _net.Bodies.Puffs - before;
        return soft == 0 && hard > 0 ? Note($"{soft} puffs from the soft landing, {hard} from the hard one")
            : $"{soft} puffs from the soft landing (want none), {hard} from the hard one (want some)";
    }

    /// <summary>
    /// Stone blocks dropped eight metres onto the same spot of a stone floor: the first only
    /// cracks it (damage, nothing broken); hit again, it gives way.
    /// </summary>
    private async Task<string?> ImpactAddsUp(BlockPos at)
    {
        var spot = at;
        var firstDamage = 0f;
        for (var drop = 1; drop <= 4; drop++)
        {
            var id = await SpawnBody(at.Offset(0, 9, 0), [(Vector3I.Zero, Stone)], waitAwake: true);
            await Seconds(2.5);
            var gone = _world.GetBlock(spot) != Stone;
            if (drop == 1)
            {
                firstDamage = _net.Bodies.GroundDamage(spot);
                if (gone)
                    return "the floor broke on the first drop (want it only cracked)";
                if (firstDamage <= 0)
                    return "the first drop did the floor no damage";
            }
            else if (gone)
                return Note($"cracked by the first drop ({firstDamage:0.0}), broke on drop {drop}");
            if (_net.Bodies.State(id) is not null)
                _net.Bodies.Chop(id, new Vector3I(-50, -50, -50), new Vector3I(50, 50, 50), drops: false);
            await PhysicsFrames(5);
        }
        return $"four drops and the floor still stands (damage {_net.Bodies.GroundDamage(spot):0.0})";
    }

    /// <summary>
    /// A 2 m stone cube dropped fifteen metres onto a dirt patch: it knocks a crater into the dirt
    /// (more than the cells right under it) and comes through whole, throwing up dust.
    /// </summary>
    private async Task<string?> ImpactCrater(BlockPos at)
    {
        var dirt = _content.BlockId(BaseBlocks.DirtId);
        Fill(at.Offset(-3, 1, -3), at.Offset(3, 2, 3), dirt, worked: false);
        var patch = VoxelWorld.Box(at.Offset(-3, 1, -3), at.Offset(3, 2, 3)).ToList();
        var cube = new List<(Vector3I, ushort)>();
        for (var x = 0; x < 2; x++)
        for (var y = 0; y < 2; y++)
        for (var z = 0; z < 2; z++)
            cube.Add((new Vector3I(x, y, z), Stone));
        var puffs = _net.Bodies.Puffs;
        var id = await SpawnBody(at.Offset(0, 18, 0), cube, waitAwake: true);
        await Seconds(4);
        var dug = patch.Count(p => _world.GetBlock(p) != dirt);
        var whole = _net.Bodies.State(id) is { } s ? s.Count : 0;
        var dust = _net.Bodies.Puffs - puffs;
        return dug > 4 && whole == 8 && dust > 0 ? Note($"{dug} dirt knocked out, the cube whole, {dust} puffs")
            : $"{dug} dirt knocked out (want over 4), {whole} of 8 cube cells left (want all), {dust} puffs (want some)";
    }

    /// <summary>
    /// A stone dart dropped ten metres onto a loose 3×3 glass pane lying on the floor: the pane
    /// shatters (glass is far weaker, and takes the dart's whole blow), the dart comes through unharmed.
    /// </summary>
    private async Task<string?> GlassDart(BlockPos at)
    {
        var glass = _content.BlockId(BaseBlocks.GlassId);
        var cells = new List<(Vector3I, ushort)>();
        for (var x = 0; x < 3; x++)
        for (var z = 0; z < 3; z++)
            cells.Add((new Vector3I(x, 0, z), glass));
        var pane = await SpawnBody(at.Offset(-1, 1, -1), cells);
        await Seconds(1.5);
        var dart = await SpawnBody(at.Offset(0, 11, 0), [(Vector3I.Zero, Stone)], waitAwake: true);
        await Seconds(3);
        var left = _net.Bodies.State(pane)?.Count ?? 0;
        var dartCells = _net.Bodies.State(dart)?.Count ?? 0;
        var dartDamage = _net.Bodies.DamageOf(dart, Vector3I.Zero);
        return left < 9 && dartCells == 1 && dartDamage == 0 ? Note($"{9 - left} of 9 glass shattered, the dart unharmed")
            : $"{9 - left} of 9 glass shattered (want some), dart {dartCells} cell(s) with damage {dartDamage:0.0} (want whole, none)";
    }

    /// <summary>The same dart onto a glass pane built on four posts: it punches through and lands whole.</summary>
    private async Task<string?> GlassDartBuilt(BlockPos at)
    {
        var glass = _content.BlockId(BaseBlocks.GlassId);
        foreach (var (x, z) in new[] { (-2, -2), (2, -2), (-2, 2), (2, 2) })
            Fill(at.Offset(x, 1, z), at.Offset(x, 3, z), Stone);
        Fill(at.Offset(-2, 4, -2), at.Offset(2, 4, 2), glass);
        var pane = VoxelWorld.Box(at.Offset(-2, 4, -2), at.Offset(2, 4, 2)).ToList();
        await Seconds(1);
        // From five metres over the pane: hard enough for glass, soft enough to land on the floor after.
        var dart = await SpawnBody(at.Offset(0, 9, 0), [(Vector3I.Zero, Stone)], waitAwake: true);
        await Seconds(3);
        var shattered = pane.Count(p => _world.GetBlock(p) != glass);
        var dartCells = _net.Bodies.State(dart)?.Count ?? 0;
        var through = _net.Bodies.State(dart) is { } d && d.Cells.Origin.Y < Cells.Corner(at.Offset(0, 4, 0)).Y;
        return _world.GetBlock(at.Offset(0, 4, 0)) != glass && dartCells == 1 && through
            ? Note($"{shattered} glass shattered, the dart went through whole")
            : $"{shattered} glass shattered, centre {(_world.GetBlock(at.Offset(0, 4, 0)) != glass ? "gone" : "standing")}, dart {dartCells} cell(s), {(through ? "through" : "not through")}";
    }

    /// <summary>
    /// A stone block dropped onto a loose stone slab: both are hurt (the same blow on both sides),
    /// where before only the one moving was.
    /// </summary>
    private async Task<string?> BodiesBothHurt(BlockPos at)
    {
        var slab = new List<(Vector3I, ushort)>();
        for (var x = 0; x < 3; x++)
        for (var z = 0; z < 3; z++)
            slab.Add((new Vector3I(x, 0, z), Stone));
        var below = await SpawnBody(at.Offset(-1, 1, -1), slab);
        await Seconds(1.5);
        var block = await SpawnBody(at.Offset(0, 11, 0), [(Vector3I.Zero, Stone)], waitAwake: true);
        await Seconds(3);
        var slabHurt = Enumerable.Range(0, 3).SelectMany(x => Enumerable.Range(0, 3).Select(z => new Vector3I(x, 0, z)))
            .Count(c => _net.Bodies.DamageOf(below, BodyCell(below, c)) > 0) + (9 - (_net.Bodies.State(below)?.Count ?? 0));
        var blockHurt = _net.Bodies.DamageOf(block, Vector3I.Zero) > 0 || (_net.Bodies.State(block)?.Count ?? 0) == 0;
        return slabHurt > 0 && blockHurt ? Note($"{slabHurt} slab cell(s) hurt, and the block")
            : $"{slabHurt} slab cell(s) hurt (want some), block {(blockHurt ? "hurt" : "unhurt")} (want hurt)";
    }

    /// <summary>
    /// A stone block dropped eight metres onto the stone floor cracks both: each shows cracks, and
    /// both damages go into the save. Knocking the cracked floor cell out takes its cracks away.
    /// </summary>
    private async Task<string?> DamageCracksSaved(BlockPos at)
    {
        var block = await SpawnBody(at.Offset(0, 9, 0), [(Vector3I.Zero, Stone)], waitAwake: true);
        // Until it has landed and come to rest (far out, the ground under it can take a while to build).
        await Seconds(1);
        for (var i = 0; i < 80 && _net.Bodies.State(block) is { Sleeping: false } or { Frozen: true }; i++)
            await Seconds(0.1);
        await Seconds(0.5);
        var floor = new Vector3I(at.X, at.Y, at.Z);
        var groundCrack = _net.Bodies.ShowsCrack(0, floor);
        var bodyCrack = _net.Bodies.ShowsCrack(block, Vector3I.Zero);
        var savedGround = _net.Bodies.GroundDamageRecords().Any(r => r.X == at.X && r.Y == at.Y && r.Z == at.Z && r.Damage > 0);
        var savedBody = _net.Bodies.DamageOf(block, Vector3I.Zero) > 0 && _net.Bodies.ToRecords().Any(r => r.Blocks.Any(b => b.Damage > 0));
        _net.SetCellsEverywhere([at], GameContent.Air);
        await PhysicsFrames(3);
        var cleared = !_net.Bodies.ShowsCrack(0, floor) && !_net.Bodies.GroundDamageRecords().Any(r => r.X == at.X && r.Y == at.Y && r.Z == at.Z);
        return groundCrack && bodyCrack && savedGround && savedBody && cleared
            ? Note($"cracks on the floor and the block, both saved; gone with the cell ({_net.Bodies.CracksShown} shown)")
            : $"floor crack {groundCrack}, block crack {bodyCrack}, saved floor {savedGround}, saved block {savedBody}, cleared with the cell {cleared}"
              + $" (block {(_net.Bodies.State(block) is { } st ? $"at {st.Cells.Origin:0.0}, {(st.Frozen ? "frozen" : st.Sleeping ? "asleep" : "awake")}" : "gone")}, floor at {at.X},{at.Y},{at.Z})";
    }

    // ── Building blocks ───────────────────────────────────────────────────────

    /// <summary>
    /// A stone post <paramref name="height"/> high on the floor and a plank beam nine long (cells
    /// x 0–8) centred on it, plus <paramref name="extra"/> cells on the beam. Returns the beam's body.
    /// </summary>
    private async Task<int> Seesaw(BlockPos at, List<(Vector3I, ushort)>? extra = null, int height = 3)
    {
        Fill(at.Offset(0, 1, 0), at.Offset(0, height, 0), Stone);
        var cells = new List<(Vector3I, ushort)>();
        for (var x = 0; x <= 8; x++)
            cells.Add((new Vector3I(x, 0, 0), Planks));
        cells.AddRange(extra ?? []);
        return await SpawnBody(at.Offset(-4, height + 1, 0), cells);
    }

    /// <summary>A plank post four high and a plank beam <paramref name="length"/> out from its top along +X, placed as a player would build.</summary>
    private (BlockPos Post, List<BlockPos> Reach) BuildCantilever(BlockPos at, int length)
    {
        var top = at.Offset(0, 4, 0);
        Fill(at.Offset(0, 1, 0), top, Planks);
        var reach = new List<BlockPos>();
        for (var x = 1; x <= length; x++)
        {
            var cell = top.Offset(x, 0, 0);
            reach.Add(cell);
            // One at a time, as a player would place them.
            _net.SetCellsEverywhere([cell], Planks);
        }
        return (top, reach);
    }

    /// <summary>A body from cells (counted from <paramref name="corner"/>), resting where they are. Waits until it's in the physics world.</summary>
    private async Task<int> SpawnBody(BlockPos corner, List<(Vector3I Local, ushort Id)> cells, bool waitAwake = false)
    {
        var id = _net.Bodies.Spawn(cells.Select(c => (corner.Offset(c.Local.X, c.Local.Y, c.Local.Z), c.Id, true, (byte)0, (byte)0)).ToList(), drops: false);
        // The body counts its cells from their lowest corner; these scenes count from theirs.
        _shift[id] = new Vector3I(cells.Min(c => c.Local.X), cells.Min(c => c.Local.Y), cells.Min(c => c.Local.Z));
        // Until there's ground built around it, it's held frozen.
        for (var i = 0; i < 120 && _net.Bodies.State(id) is { Frozen: true }; i++)
            await PhysicsFrames(1);
        if (!waitAwake)
            await PhysicsFrames(2);
        return id;
    }

    /// <summary>How each body's cell coordinates are shifted from the scene's (see <see cref="SpawnBody"/>).</summary>
    private readonly Dictionary<int, Vector3I> _shift = [];

    private Vector3I BodyCell(int id, Vector3I local) => local - _shift.GetValueOrDefault(id);

    private async Task AddToBody(int id, Vector3I local, ushort block)
    {
        _net.Bodies.AddBlock(id, BodyCell(id, local), block, 0);
        await PhysicsFrames(2);
    }

    /// <summary>The top middle of a body's cell, in the world.</summary>
    private Vector3 PlankTop(int id, Vector3I local) => _net.Bodies.State(id)!.Value.Cells * (((Vector3)BodyCell(id, local) + new Vector3(0.5f, 1f, 0.5f)) * Cells.Size);

    /// <summary>How far a beam along its X has tipped, in degrees: negative when its +X end is down.</summary>
    private float Tilt(int id)
    {
        var x = _net.Bodies.State(id)!.Value.Cells.Basis.X.Normalized();
        return Mathf.RadToDeg(Mathf.Asin(Mathf.Clamp(x.Y, -1, 1)));
    }

    /// <summary>How upright a body is: its Y axis against the world's.</summary>
    private float Up(int id) => _net.Bodies.State(id)!.Value.Cells.Basis.Y.Normalized().Dot(Vector3.Up);

    /// <summary>The fastest a body spins over <paramref name="seconds"/>, in rad/s.</summary>
    private async Task<float> PeakSpin(int id, double seconds)
    {
        var peak = 0f;
        var end = Time.GetTicksMsec() + (ulong)(seconds * 1000);
        while (Time.GetTicksMsec() < end)
        {
            await PhysicsFrames(1);
            if (_net.Bodies.State(id) is { } s)
                peak = Math.Max(peak, s.Angular.Length());
        }
        return peak;
    }

    /// <summary>The engine's inertia for a body against what its cells add up to (world frame), as a failure or null.</summary>
    private string? CompareInertia(int id)
    {
        var s = _net.Bodies.State(id)!.Value;
        var state = PhysicsServer3D.BodyGetDirectState(s.Rid);
        var engine = state.InverseInertiaTensor.Inverse();
        var expected = ExpectedInertia(id);
        var error = 0f;
        var scale = 0f;
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
        {
            error += Mathf.Pow(engine[c][r] - expected[c][r], 2);
            scale += Mathf.Pow(expected[c][r], 2);
        }
        var relative = Mathf.Sqrt(error / scale);
        var massError = Math.Abs(s.Mass - ExpectedMass(id)) / ExpectedMass(id);
        var detail = $"engine diag ({engine.X.X:0}, {engine.Y.Y:0}, {engine.Z.Z:0}) off-diag ({engine.Y.X:0}, {engine.Z.X:0}, {engine.Z.Y:0}); "
            + $"cells ({expected.X.X:0}, {expected.Y.Y:0}, {expected.Z.Z:0}) ({expected.Y.X:0}, {expected.Z.X:0}, {expected.Z.Y:0})";
        return relative < 0.05f && massError < 0.01f ? Note(detail) : $"{relative:P0} off ({detail}); mass {s.Mass:0} vs {ExpectedMass(id):0}";
    }

    private float ExpectedMass(int id) => _net.Bodies.BlocksOf(id).Sum(b => _content.Block(b.Id).Material.Density);

    /// <summary>
    /// The inertia tensor (world frame, about the centre of mass) of a body's cells, each a
    /// metre cube of its material's density, worked out here on its own.
    /// </summary>
    private Basis ExpectedInertia(int id)
    {
        var s = _net.Bodies.State(id)!.Value;
        var blocks = _net.Bodies.BlocksOf(id);
        var mass = 0f;
        var sum = Vector3.Zero;
        foreach (var b in blocks)
        {
            var m = _content.Block(b.Id).Material.Density;
            mass += m;
            sum += ((Vector3)b.Local + Vector3.One * 0.5f) * m;
        }
        var center = sum / mass;
        double xx = 0, yy = 0, zz = 0, xy = 0, xz = 0, yz = 0;
        foreach (var b in blocks)
        {
            var m = _content.Block(b.Id).Material.Density;
            var r = (Vector3)b.Local + Vector3.One * 0.5f - center;
            var own = m / 6.0; // a unit cube about its own centre
            xx += own + m * (r.Y * r.Y + r.Z * r.Z);
            yy += own + m * (r.X * r.X + r.Z * r.Z);
            zz += own + m * (r.X * r.X + r.Y * r.Y);
            xy -= m * r.X * r.Y;
            xz -= m * r.X * r.Z;
            yz -= m * r.Y * r.Z;
        }
        var local = new Basis(new Vector3((float)xx, (float)xy, (float)xz), new Vector3((float)xy, (float)yy, (float)yz), new Vector3((float)xz, (float)yz, (float)zz));
        var turn = s.Cells.Basis.Orthonormalized();
        return turn * local * turn.Transposed();
    }

    private void Fill(BlockPos min, BlockPos max, ushort id, bool worked = true) => _net.SetCellsEverywhere(VoxelWorld.Box(min, max).ToList(), id, worked: worked);

    /// <summary>
    /// The next scene's floor centre: a 25 m stone floor on bedrock, 60 m from the others, 300 m up (or higher, over a hill). It counts
    /// as natural ground (not placed), so builds on it are anchored as they would be on a hill.
    /// </summary>
    private BlockPos NextArea()
    {
        var spawn = Cells.At(_net.LocalSpawn.Feet);
        // In rows of eight, so the scenes stay near spawn (well inside the world) however many there are.
        var (x, z) = (spawn.X + 60 * (_area % 8), spawn.Z - 200 - 60 * (_area / 8));
        _area++;
        // Well clear of the terrain under it (a hill can reach past 300 m), with room to drop things.
        var top = 0;
        for (var dx = -20; dx <= 20; dx += 4)
        for (var dz = -20; dz <= 20; dz += 4)
            top = Math.Max(top, _world.Generator.SurfaceHeight(x + dx, z + dz));
        var at = new BlockPos(x, Math.Max(300, top + 50), z);
        Fill(at.Offset(-12, 0, -12), at.Offset(12, 0, 12), Stone, worked: false);
        // Bedrock under it holds it up as the ground would (it floats, so knocking a cell out of it
        // would otherwise drop the whole floor).
        Fill(at.Offset(-12, -1, -12), at.Offset(12, -1, 12), _content.BlockId(BaseBlocks.BedrockId), worked: false);
        ParkPlayer(at);
        return at;
    }

    /// <summary>Puts the player, flying, at a corner of an area, out of the way (and away from items).</summary>
    private void ParkPlayer(BlockPos at)
    {
        _player.PlaceAt(Cells.Corner(at) + new Vector3(-10, 6, 10));
        _player.Look(-45, -20);
    }

    /// <summary>Puts the player on a spot, standing (not flying), and lets them settle.</summary>
    private async Task StandPlayer(Vector3 feet)
    {
        _player.PlaceAt(feet + Vector3.Up * 0.05f);
        await StopFlying();
        await PhysicsFrames(10);
    }

    private async Task StopFlying()
    {
        if (_player.Flying)
        {
            Key(Godot.Key.F, true);
            Key(Godot.Key.F, false);
        }
        await PhysicsFrames(1);
    }

    /// <summary>Stands the player 3 m south of <paramref name="target"/> on the floor and walks them north into it for a while.</summary>
    private async Task WalkInto(BlockPos floor, Vector3 target, double seconds)
    {
        var top = Cells.Corner(floor).Y + Cells.Size;
        await StandPlayer(new Vector3(target.X, top, target.Z + 3));
        _player.Look(0, 0);
        Key(Godot.Key.W, true);
        await Seconds(seconds);
        Key(Godot.Key.W, false);
        await Seconds(0.5);
    }

    private static void Key(Godot.Key key, bool down) => Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = down });

    private async Task Seconds(double seconds) => await ToSignal(GetTree().CreateTimer(seconds, processAlways: true, processInPhysics: true), SceneTreeTimer.SignalName.Timeout);

    private async Task PhysicsFrames(int frames)
    {
        for (var i = 0; i < frames; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
    }

    /// <summary>A pass with a note of what was measured (printed under it).</summary>
    private static string? Note(string text)
    {
        GD.Print($"  {text}");
        return null;
    }
}
