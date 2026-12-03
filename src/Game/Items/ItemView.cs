using Godot;

namespace Automs.Game.Items;

/// <summary>
/// How a client draws an item the server simulates: it glides toward the latest pose received.
/// Also used everywhere for the short flight into a player when an item is picked up.
/// </summary>
public partial class ItemView : Node3D
{
    private const double FlightTime = 0.15;

    private Vector3 _targetPosition;
    private Quaternion _targetRotation = Quaternion.Identity;
    private Func<Vector3?>? _flyTo;
    private Vector3 _flyFrom;
    private double _flight;

    public Node3D? Model { get; set; }
    public double Age { get; set; }

    public void SetPose(Vector3 position, Quaternion rotation, bool snap = false)
    {
        _targetPosition = position;
        _targetRotation = rotation.Normalized();
        if (!snap)
            return;
        Position = position;
        Quaternion = _targetRotation;
    }

    /// <summary>Flies into a moving point (a player's middle), shrinking, then disappears.</summary>
    public void FlyTo(Func<Vector3?> target)
    {
        _flyTo = target;
        _flyFrom = Position;
        _flight = 0;
    }

    public override void _Process(double delta)
    {
        Age += delta;
        if (_flyTo is not null)
        {
            _flight += delta / FlightTime;
            var target = _flyTo() ?? _flyFrom;
            var t = (float)Math.Min(1, _flight);
            Position = _flyFrom.Lerp(target, t * t);
            Scale = Vector3.One * (1 - 0.6f * t);
            if (_flight >= 1)
                QueueFree();
            return;
        }
        var k = 1 - Mathf.Exp(-18f * (float)delta);
        Position = Position.Lerp(_targetPosition, k);
        Quaternion = Quaternion.Slerp(_targetRotation, k);
    }
}
