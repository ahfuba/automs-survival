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

    /// <summary>A dull thump: a punch landing, a falling body hitting something.</summary>
    public static readonly Sound HitLow = new("res://assets/sounds/hit_low.wav");
    /// <summary>Leaves being pushed through or torn.</summary>
    public static readonly Sound LeavesRustle = new("res://assets/sounds/leaves_rustle.wav");

    /// <summary>Footsteps, by what is underfoot.</summary>
    public static class Steps
    {
        public static readonly Sound Generic = new("res://assets/sounds/steps/generic.wav");
        public static readonly Sound Dirt = new("res://assets/sounds/steps/dirt.wav");
        /// <summary>The dirt step without its low thump, mixed with a rustle.</summary>
        public static readonly Sound Grass = new("res://assets/sounds/steps/grass.wav", VolumeDb: -4f);
        public static readonly Sound Stone = new("res://assets/sounds/steps/stone.wav", VolumeDb: -2f);
        public static readonly Sound Wood = new("res://assets/sounds/steps/wood.wav");
        public static readonly Sound Sand = new("res://assets/sounds/steps/sand.wav");
        public static readonly Sound Cloth = new("res://assets/sounds/steps/cloth.wav", VolumeDb: -3f);
    }

    /// <summary>Water sounds, for when there is water.</summary>
    public static class Water
    {
        public static readonly Sound Splash = new("res://assets/sounds/water/splash.ogg");
        public static readonly Sound Plop = new("res://assets/sounds/water/plop.wav");
        /// <summary>Standing water lapping.</summary>
        public static readonly Sound Still = new("res://assets/sounds/water/still.wav");
        /// <summary>Water flowing.</summary>
        public static readonly Sound Flow = new("res://assets/sounds/water/flow.wav");
        /// <summary>Something heavy falling in; pick one at random.</summary>
        public static readonly Sound[] RockSplashes = Enumerable.Range(1, 5)
            .Select(i => new Sound($"res://assets/sounds/water/rock_splash_{i}.wav")).ToArray();
    }

    /// <summary>False on a dedicated server, which has no one to hear anything.</summary>
    public static bool Audible { get; } = DisplayServer.GetName() != "headless";

    /// <summary>Plays a sound at a world position with a random pitch in [<paramref name="minPitch"/>, <paramref name="maxPitch"/>].</summary>
    public static void PlayAt(Node parent, Vector3 position, Sound sound, float minPitch = 1f, float maxPitch = 1f, float volumeDb = 0f)
    {
        if (!Audible || !parent.IsInsideTree() || sound.Stream is not { } stream)
            return;
        var player = new AudioStreamPlayer3D
        {
            Stream = stream,
            VolumeDb = sound.VolumeDb + volumeDb,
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
    /// file (so a new sound works before the editor has seen it).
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
        return System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wav" => AudioStreamWav.LoadFromBuffer(bytes),
            ".ogg" => AudioStreamOggVorbis.LoadFromBuffer(bytes),
            _ => new AudioStreamMP3 { Data = bytes },
        };
    }
}
