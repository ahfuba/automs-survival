using Automs.Game.World;
using Godot;

namespace Automs.Game.Net;

/// <summary>
/// The physgun, a creative tool: hold the left button on a block body or a dropped item to pick
/// it up and carry it at a distance (the wheel pulls it in or pushes it out, E and the mouse
/// turn it); let go and it flies on with the speed it had; the right button freezes it in the
/// air; R unfreezes what you aim at. The server picks what is aimed at and steers it every
/// tick; everyone sees a beam to it.
/// </summary>
public partial class NetSession
{
    /// <summary>How far a physgun reaches (metres).</summary>
    public const float PhysgunRange = 120f;

    /// <summary>The nearest a carried thing comes (metres from the eye).</summary>
    public const float PhysgunNearest = 1.5f;

    /// <summary>What a physgun holds: nothing, a block body, or a dropped item.</summary>
    public enum CarryKind { None, Body, Item }

    /// <summary>
    /// A beam as every machine draws it: from a player to a point on what they carry, given in
    /// that thing's own cell frame (a body) or as its centre (an item).
    /// </summary>
    public readonly record struct Beam(CarryKind Kind, int Id, Vector3 Point, float Distance);

    /// <summary>The beams to draw (client side, and the host's own view).</summary>
    public IReadOnlyDictionary<long, Beam> Beams => _beams;
    private readonly Dictionary<long, Beam> _beams = [];

    /// <summary>What the local player carries, if anything (as the server last said).</summary>
    public Beam? LocalBeam => _beams.TryGetValue(LocalId, out var beam) ? beam : null;

    /// <summary>Where a carried thing's beam ends now, on this machine; null if it isn't here.</summary>
    public Vector3? BeamEnd(Beam beam) => beam.Kind switch
    {
        CarryKind.Body => Bodies.CellsFrameOf(beam.Id) is { } frame ? frame * beam.Point : null,
        CarryKind.Item => Items.PositionOf(beam.Id),
        _ => null,
    };

    /// <summary>Where another player's physgun is, as drawn here (their avatar's hand); null if not shown.</summary>
    public Vector3? HandOf(long id) =>
        _avatars.TryGetValue(id, out var avatar) && IsInstanceValid(avatar) ? avatar.GlobalTransform * new Vector3(0.3f, 1.3f, -0.3f) : null;

    /// <summary>Server: what each player carries, and how.</summary>
    private readonly Dictionary<long, Carry> _carries = [];

    private sealed class Carry(CarryKind kind, int id)
    {
        public CarryKind Kind { get; } = kind;
        public int Id { get; } = id;

        /// <summary>The point held, in the body's own (rigid) frame.</summary>
        public Vector3 Point { get; set; }

        /// <summary>How the body is turned relative to where the player faces (yaw only).</summary>
        public Basis Turn { get; set; } = Basis.Identity;

        public float Distance { get; set; }
        public Vector3 Eye { get; set; }
        public Vector3 Aim { get; set; } = Vector3.Forward;
    }

    // ── Asking (the local player) ────────────────────────────────────────────

    /// <summary>Picks up what is aimed at, if anything (the server decides).</summary>
    public void PhysgunGrab(Vector3 eye, Vector3 aim)
    {
        if (IsAuthority)
            HandleGrab(LocalId, eye, aim);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitGrab, eye, aim);
    }

    /// <summary>Where the carried thing should go now: along the aim at that distance, turned by <paramref name="turn"/> (radians: about up, about the view's right).</summary>
    public void PhysgunMove(Vector3 eye, Vector3 aim, float distance, Vector2 turn)
    {
        if (IsAuthority)
            HandleCarryMove(LocalId, eye, aim, distance, turn);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitCarryMove, eye, aim, distance, turn);
    }

    /// <summary>Lets go of what is carried; frozen in place, or flying on with its speed.</summary>
    public void PhysgunRelease(bool freeze)
    {
        if (IsAuthority)
            HandleRelease(LocalId, freeze);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitRelease, freeze);
    }

    /// <summary>Unfreezes the frozen thing aimed at, so it falls again.</summary>
    public void PhysgunUnfreeze(Vector3 eye, Vector3 aim)
    {
        if (IsAuthority)
            HandleUnfreeze(LocalId, eye, aim);
        else if (IsConnectedToServer)
            RpcId(1, MethodName.SubmitUnfreeze, eye, aim);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitGrab(Vector3 eye, Vector3 aim)
    {
        if (IsAuthority)
            HandleGrab(Multiplayer.GetRemoteSenderId(), eye, aim);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void SubmitCarryMove(Vector3 eye, Vector3 aim, float distance, Vector2 turn)
    {
        if (IsAuthority)
            HandleCarryMove(Multiplayer.GetRemoteSenderId(), eye, aim, distance, turn);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitRelease(bool freeze)
    {
        if (IsAuthority)
            HandleRelease(Multiplayer.GetRemoteSenderId(), freeze);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitUnfreeze(Vector3 eye, Vector3 aim)
    {
        if (IsAuthority)
            HandleUnfreeze(Multiplayer.GetRemoteSenderId(), eye, aim);
    }

    // ── Server ───────────────────────────────────────────────────────────────

    /// <summary>A player's eye and aim, if they may use a physgun from there (creative, eye near their head).</summary>
    private bool PhysgunAllowed(long id, ref Vector3 eye, ref Vector3 aim)
    {
        if (!_players.TryGetValue(id, out var player) || !player.Creative || aim.LengthSquared() < 1e-6f || !eye.IsFinite() || !aim.IsFinite())
            return false;
        aim = aim.Normalized();
        if (player.HasState && eye.DistanceTo(player.Feet + new Vector3(0, 1.5f, 0)) > 4f)
            eye = player.Feet + new Vector3(0, 1.5f, 0);
        return true;
    }

    /// <summary>What a ray from the eye meets first, within the physgun's reach: a body or an item (not behind the ground).</summary>
    private (CarryKind Kind, int Id, Vector3 Point, float Distance)? PhysgunTarget(Vector3 eye, Vector3 aim)
    {
        var to = eye + aim * PhysgunRange;
        var query = PhysicsRayQueryParameters3D.Create(eye, to, PhysicsLayers.Terrain | PhysicsLayers.Bodies);
        var hit = Bodies.GetWorld3D().DirectSpaceState.IntersectRay(query);
        var wall = PhysgunRange;
        (CarryKind, int, Vector3, float)? best = null;
        if (hit.Count > 0)
        {
            var point = hit["position"].AsVector3();
            wall = eye.DistanceTo(point);
            if (Bodies.BodyOf(hit["collider"].AsGodotObject()) is { } body)
                best = (CarryKind.Body, body, point, wall);
        }
        if (Items.Ray(eye, aim, wall) is { } item && Items.PositionOf(item.Id) is { } at)
            best = (CarryKind.Item, item.Id, at, item.Distance);
        return best;
    }

    private void HandleGrab(long id, Vector3 eye, Vector3 aim)
    {
        if (!PhysgunAllowed(id, ref eye, ref aim))
            return;
        Drop(id, freeze: false);
        if (PhysgunTarget(eye, aim) is not { } target || _carries.Values.Any(c => c.Kind == target.Kind && c.Id == target.Id))
            return;
        var carry = new Carry(target.Kind, target.Id) { Distance = Math.Max(target.Distance, PhysgunNearest), Eye = eye, Aim = aim };
        var cellsPoint = Vector3.Zero;
        if (target.Kind == CarryKind.Body)
        {
            if (!Bodies.SetGrabbed(target.Id, true) || Bodies.FrameOf(target.Id) is not { } frame || Bodies.CellsFrameOf(target.Id) is not { } cells)
                return;
            carry.Point = frame.AffineInverse() * target.Point;
            carry.Turn = (FacingOf(aim).Inverse() * frame.Basis).Orthonormalized();
            cellsPoint = cells.AffineInverse() * target.Point;
        }
        else if (!Items.SetGrabbed(target.Id, true))
            return;
        _carries[id] = carry;
        SendBeam(id, new Beam(carry.Kind, carry.Id, cellsPoint, carry.Distance));
    }

    private void HandleCarryMove(long id, Vector3 eye, Vector3 aim, float distance, Vector2 turn)
    {
        if (!_carries.TryGetValue(id, out var carry) || !PhysgunAllowed(id, ref eye, ref aim) || !float.IsFinite(distance) || !turn.IsFinite())
            return;
        carry.Eye = eye;
        carry.Aim = aim;
        carry.Distance = Math.Clamp(distance, PhysgunNearest, PhysgunRange);
        if (turn != Vector2.Zero)
        {
            var facing = FacingOf(aim);
            var world = facing * carry.Turn;
            world = new Basis(Vector3.Up, Math.Clamp(turn.X, -1f, 1f)) * new Basis(facing.X, Math.Clamp(turn.Y, -1f, 1f)) * world;
            carry.Turn = (facing.Inverse() * world).Orthonormalized();
        }
    }

    private void HandleRelease(long id, bool freeze) => Drop(id, freeze);

    private void HandleUnfreeze(long id, Vector3 eye, Vector3 aim)
    {
        if (!PhysgunAllowed(id, ref eye, ref aim) || PhysgunTarget(eye, aim) is not { } target)
            return;
        if (target.Kind == CarryKind.Body && Bodies.IsPinned(target.Id))
            Bodies.SetPinned(target.Id, false);
        else if (target.Kind == CarryKind.Item && Items.IsPinned(target.Id))
            Items.SetPinned(target.Id, false);
    }

    /// <summary>Server: lets go of what a player carries, if anything.</summary>
    private void Drop(long id, bool freeze)
    {
        if (!_carries.Remove(id, out var carry))
            return;
        if (carry.Kind == CarryKind.Body)
        {
            if (freeze)
                Bodies.SetPinned(carry.Id, true);
            else
                Bodies.SetGrabbed(carry.Id, false);
        }
        else if (freeze)
            Items.SetPinned(carry.Id, true);
        else
            Items.SetGrabbed(carry.Id, false);
        SendBeam(id, default);
    }

    /// <summary>Server, every tick: steers what each player carries; drops what's gone or no longer allowed.</summary>
    private void StepCarries()
    {
        if (_carries.Count == 0)
            return;
        foreach (var (id, carry) in _carries.ToList())
        {
            var gone = carry.Kind == CarryKind.Body ? Bodies.FrameOf(carry.Id) is null : Items.PositionOf(carry.Id) is null;
            if (gone || !_players.TryGetValue(id, out var player) || !player.Creative)
            {
                if (gone)
                {
                    _carries.Remove(id);
                    SendBeam(id, default);
                }
                else
                    Drop(id, freeze: false);
                continue;
            }
            var target = carry.Eye + carry.Aim * carry.Distance;
            if (carry.Kind == CarryKind.Body)
                Bodies.Steer(carry.Id, carry.Point, target, FacingOf(carry.Aim) * carry.Turn);
            else
                Items.Steer(carry.Id, target);
        }
    }

    /// <summary>The way someone looking along <paramref name="aim"/> faces, turned about up only.</summary>
    private static Basis FacingOf(Vector3 aim) => new(Vector3.Up, Mathf.Atan2(-aim.X, -aim.Z));

    private void SendBeam(long player, Beam beam)
    {
        if (Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.BeamChanged, player, (int)beam.Kind, beam.Id, beam.Point, beam.Distance);
        BeamChanged(player, (int)beam.Kind, beam.Id, beam.Point, beam.Distance);
    }

    /// <summary>Tells a joining player who carries what.</summary>
    private void SendBeamsTo(long peer)
    {
        foreach (var (id, beam) in _beams)
            RpcId(peer, MethodName.BeamChanged, id, (int)beam.Kind, beam.Id, beam.Point, beam.Distance);
    }

    // ── Clients ──────────────────────────────────────────────────────────────

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BeamChanged(long player, int kind, int id, Vector3 point, float distance)
    {
        if ((CarryKind)kind == CarryKind.None)
            _beams.Remove(player);
        else
            _beams[player] = new Beam((CarryKind)kind, id, point, distance);
    }
}
