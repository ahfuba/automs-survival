using Automs.Core.Content;
using Godot;

namespace Automs.Game.Audio;

/// <summary>
/// Plays a player's footsteps from how their feet move: a step every stride while on the ground,
/// sounding like whatever is underfoot, and a heavier one on landing from a fall. Works the same
/// for the local player and for other players' avatars, so steps need nothing sent over the network.
/// </summary>
public sealed class Footsteps
{
    private const float StrideLength = 1.7f;     // meters walked per step sound
    private const float LandingSpeed = 5f;       // falling faster than this (m/s) thumps on landing
    private const float StepVolumeDb = -8f;
    private const float SneakVolumeDb = -18f;

    private readonly Func<Vector3, BlockSound?> _underfoot;
    private Vector3? _last;
    private float _walked = StrideLength / 2; // the first step comes half a stride after starting
    private float _fallSpeed;

    /// <param name="underfoot">The sound of the block under the feet, or null when nothing is.</param>
    public Footsteps(Func<Vector3, BlockSound?> underfoot) => _underfoot = underfoot;

    public void Update(Node parent, Vector3 feet, float delta, bool sneaking)
    {
        if (delta <= 0)
            return;
        var last = _last ?? feet;
        _last = feet;
        var move = feet - last;
        if (move.Length() > 3f) // teleported
            return;

        var verticalSpeed = move.Y / delta;
        var ground = _underfoot(feet);
        if (ground is not { } sound || verticalSpeed > 3f || verticalSpeed < -8f)
        {
            _fallSpeed = Mathf.Max(_fallSpeed, -verticalSpeed);
            return;
        }

        var volume = sneaking ? SneakVolumeDb : StepVolumeDb;
        if (_fallSpeed > LandingSpeed)
        {
            Play(parent, feet, sound, volume + Mathf.Min(6f, (_fallSpeed - LandingSpeed) * 0.8f));
            _walked = 0;
        }
        _fallSpeed = 0;

        _walked += new Vector2(move.X, move.Z).Length();
        if (_walked < StrideLength)
            return;
        _walked = 0;
        Play(parent, feet, sound, volume);
    }

    /// <summary>One footstep on a material. Leaves layer a rustle over a soft step.</summary>
    public static void Play(Node parent, Vector3 at, BlockSound sound, float volumeDb)
    {
        void Layer(Sounds.Sound s, float db = 0f, float low = 0.9f, float high = 1.1f) =>
            Sounds.PlayAt(parent, at, s, low, high, volumeDb + db);
        switch (sound)
        {
            case BlockSound.Grass:
                Layer(Sounds.Steps.Grass, 0f, 0.95f, 1.15f);
                break;
            case BlockSound.Leaves:
                Layer(Sounds.Steps.Cloth);
                Layer(Sounds.LeavesRustle, -4f);
                break;
            case BlockSound.Dirt: Layer(Sounds.Steps.Dirt); break;
            case BlockSound.Sand: Layer(Sounds.Steps.Sand); break;
            case BlockSound.Stone: Layer(Sounds.Steps.Stone); break;
            case BlockSound.Wood: Layer(Sounds.Steps.Wood); break;
            default: Layer(Sounds.Steps.Generic); break;
        }
    }
}
