using Automs.Game.Net;
using Godot;

namespace Automs.Game.Player;

/// <summary>
/// Draws physgun beams: a glowing ribbon from each carrying player's gun to the point they hold.
/// Your own bends from where you aim to where the thing is, the way it lags behind.
/// </summary>
public partial class PhysgunBeams : MeshInstance3D
{
    private readonly NetSession _net;
    private readonly PlayerController _player;
    private readonly ImmediateMesh _mesh = new();

    private const int Segments = 24;
    private const float Width = 0.035f;

    public PhysgunBeams(NetSession net, PlayerController player)
    {
        _net = net;
        _player = player;
    }

    public PhysgunBeams() : this(null!, null!) { }

    public override void _Ready()
    {
        Mesh = _mesh;
        CastShadow = ShadowCastingSetting.Off;
        MaterialOverride = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.35f, 0.85f, 1f),
            VertexColorUseAsAlbedo = true,
            DisableFog = true,
        };
        TopLevel = true;
        GlobalTransform = Transform3D.Identity;
        ExtraCullMargin = 16384;
    }

    public override void _Process(double delta)
    {
        _mesh.ClearSurfaces();
        if (_net.Beams.Count == 0)
            return;
        var camera = GetViewport().GetCamera3D();
        if (camera is null)
            return;
        var eye = camera.GlobalPosition;
        var begun = false;
        foreach (var (id, beam) in _net.Beams)
        {
            if (_net.BeamEnd(beam) is not { } end)
                continue;
            Vector3 start, bend;
            if (id == _net.LocalId)
            {
                var view = _player.Camera.GlobalTransform;
                start = view * new Vector3(0.22f, -0.2f, -0.45f);
                // Toward where you aim first, then over to where it actually is.
                bend = view.Origin + -view.Basis.Z * (view.Origin.DistanceTo(end) * 0.6f);
            }
            else if (_net.HandOf(id) is { } hand)
            {
                start = hand;
                bend = (hand + end) / 2;
            }
            else
                continue;
            if (!begun)
            {
                _mesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
                begun = true;
            }
            Ribbon(start, bend, end, eye);
        }
        if (begun)
            _mesh.SurfaceEnd();
    }

    /// <summary>A ribbon along a quadratic curve, turned to face the eye, thinning toward its far end.</summary>
    private void Ribbon(Vector3 a, Vector3 b, Vector3 c, Vector3 eye)
    {
        Vector3 At(float t) => a * (1 - t) * (1 - t) + b * 2 * t * (1 - t) + c * t * t;
        var previous = At(0);
        var previousSide = Vector3.Zero;
        for (var i = 1; i <= Segments; i++)
        {
            var t = (float)i / Segments;
            var point = At(t);
            var along = point - previous;
            var side = along.Cross(eye - point).Normalized() * Width * (1.2f - 0.5f * t) * Math.Max(1, eye.DistanceTo(point) * 0.05f);
            if (i == 1)
                previousSide = side;
            var glow = new Color(1, 1, 1, 0.55f + 0.45f * Mathf.Sin(t * 40 - Time.GetTicksMsec() * 0.02f));
            _mesh.SurfaceSetColor(glow);
            _mesh.SurfaceAddVertex(previous - previousSide);
            _mesh.SurfaceAddVertex(previous + previousSide);
            _mesh.SurfaceAddVertex(point + side);
            _mesh.SurfaceAddVertex(previous - previousSide);
            _mesh.SurfaceAddVertex(point + side);
            _mesh.SurfaceAddVertex(point - side);
            previous = point;
            previousSide = side;
        }
    }
}
