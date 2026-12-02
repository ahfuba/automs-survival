using Automs.Core.World;
using Automs.Game.Debug;
using Godot;

namespace Automs.Game;

/// <summary>
/// Boot scene for Phase 0: sets up a placeholder sandbox (sky, light, ground, reference
/// pillars), a fly camera and the debug overlay. Replaced by the real world in Phase 1.
/// </summary>
public partial class Main : Node3D
{
    public WorldTopology Topology { get; } = new(new WorldSettings());

    public override void _Ready()
    {
        AddChild(CreateEnvironment());
        AddChild(new DirectionalLight3D
        {
            Name = "Sun",
            RotationDegrees = new Vector3(-50, -30, 0),
            ShadowEnabled = true,
        });

        AddChild(CreateGround());
        AddReferencePillars();

        var camera = new FreeCamera { Name = "FreeCamera", Position = new Vector3(0, 3, 8) };
        AddChild(camera);

        AddChild(new DebugOverlay(Topology, camera) { Name = "DebugOverlay" });
    }

    private static WorldEnvironment CreateEnvironment()
    {
        var sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() };
        var environment = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = sky,
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            TonemapMode = Godot.Environment.ToneMapper.Filmic,
            FogEnabled = true,
            FogDensity = 0.002f,
        };
        return new WorldEnvironment { Name = "Environment", Environment = environment };
    }

    private static MeshInstance3D CreateGround() => new()
    {
        Name = "Ground",
        Mesh = new PlaneMesh { Size = new Vector2(512, 512) },
        MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.36f, 0.52f, 0.28f) },
    };

    /// <summary>A grid of 1 m pillars, one per chunk corner, to judge scale and motion.</summary>
    private void AddReferencePillars()
    {
        var mesh = new BoxMesh { Size = Vector3.One };
        var material = new StandardMaterial3D { AlbedoColor = new Color(0.55f, 0.55f, 0.58f) };
        var chunk = Topology.Settings.ChunkSize;

        for (var x = -4; x <= 4; x++)
        for (var z = -4; z <= 4; z++)
        {
            var height = 1 + (Mathf.Abs(x) + Mathf.Abs(z)) % 3;
            for (var y = 0; y < height; y++)
            {
                AddChild(new MeshInstance3D
                {
                    Mesh = mesh,
                    MaterialOverride = material,
                    Position = new Vector3(x * chunk + 0.5f, y + 0.5f, z * chunk + 0.5f),
                });
            }
        }
    }
}
