namespace Automs.Game.Player;

/// <summary>Easing shared by the view and the avatars.</summary>
public static class Smoothing
{
    /// <summary>
    /// Moves <paramref name="current"/> toward <paramref name="target"/> like a critically damped
    /// spring that settles in about <paramref name="smoothTime"/> seconds. Its speed never jumps,
    /// so a run of small hops (the feet climbing steps) comes out as one steady glide.
    /// </summary>
    public static float Damp(float current, float target, ref float speed, float smoothTime, float dt)
    {
        var omega = 2f / smoothTime;
        var x = omega * dt;
        var decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        var change = current - target;
        var temp = (speed + omega * change) * dt;
        speed = (speed - omega * temp) * decay;
        return target + (change + temp) * decay;
    }
}
