using Godot;

namespace Automs.Game.Audio;

/// <summary>The game's sounds and a helper to play one at a point in the world.</summary>
public static class Sounds
{
    /// <summary>A sound file plus where its audible part starts (some files open with silence).</summary>
    public sealed record Sound(string Path, float Start = 0f, float VolumeDb = 0f)
    {
        private AudioStream? _stream;
        private bool _loaded;

        public AudioStream? Stream
        {
            get
            {
                if (_loaded)
                    return _stream;
                _loaded = true;
                _stream = Load(Path);
                return _stream;
            }
        }
    }

    public static readonly Sound ItemPickup = new("res://assets/sounds/item_pickup.mp3", Start: 0.15f, VolumeDb: -4f);

    /// <summary>Plays a sound at a world position with a random pitch in [<paramref name="minPitch"/>, <paramref name="maxPitch"/>].</summary>
    public static void PlayAt(Node parent, Vector3 position, Sound sound, float minPitch = 1f, float maxPitch = 1f)
    {
        if (sound.Stream is not { } stream || !parent.IsInsideTree())
            return;
        var player = new AudioStreamPlayer3D
        {
            Stream = stream,
            VolumeDb = sound.VolumeDb,
            PitchScale = minPitch + Random.Shared.NextSingle() * (maxPitch - minPitch),
            UnitSize = 4f,
            MaxDistance = 24f,
            TopLevel = true,
        };
        parent.AddChild(player);
        player.GlobalPosition = position;
        player.Finished += player.QueueFree;
        player.Play(sound.Start);
    }

    /// <summary>
    /// Loads through Godot's importer when the file has been imported, else straight from the
    /// MP3 bytes (so a new sound works before the editor has seen it).
    /// </summary>
    private static AudioStream? Load(string path)
    {
        if (ResourceLoader.Exists(path))
            return GD.Load<AudioStream>(path);
        var bytes = Godot.FileAccess.GetFileAsBytes(path);
        if (bytes.Length == 0)
        {
            GD.PushWarning($"Sound {path} is missing.");
            return null;
        }
        return new AudioStreamMP3 { Data = bytes };
    }
}
