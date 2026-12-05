using Automs.Game.Audio;
using Godot;

namespace Automs.Game.Player;

/// <summary>
/// How a player looks to others: one box for the body and a cube head with two eye slits.
/// Like Minecraft, the head follows the view directly while the body follows the head only
/// once it turns past a limit, and turns toward the walking direction while moving. Sneaking
/// leans the body forward and lowers the head.
/// </summary>
public partial class PlayerAvatar : Node3D
{
    private const float BodyWidth = 0.6f;
    private const float BodyHeight = 1.3f;
    private const float BodyDepth = 0.3f;
    private const float HeadSize = 0.5f;
    private const float MaxHeadTurn = 50f * Mathf.Pi / 180f;
    private const float BodyTurnRate = 8f;
    private const float FollowRate = 15f;

    /// <summary>How long the model takes to settle after the feet hop up or down a step, in seconds (as the view does).</summary>
    private const float StepSmoothTime = 0.09f;

    /// <summary>A height change bigger than this is a teleport, not a step: the model jumps straight there.</summary>
    private const float SnapHeight = 2f;

    /// <summary>The farthest the model may trail its feet up or down, in metres.</summary>
    private const float MaxLag = 0.8f;
    private const float SneakLean = 0.45f;   // radians the body leans forward
    private const float SneakDrop = 0.12f;   // meters the whole model sinks

    private readonly string _displayName;
    private readonly Color _color;

    private Node3D _body = null!;
    private Node3D _head = null!;
    private Label3D _label = null!;

    private Vector3 _targetPosition;
    private float _targetYaw;
    private float _targetPitch;
    private float _headYaw;
    private float _headPitch;
    private float _bodyYaw;
    private bool _hasState;
    private bool _smooth = true;
    private bool _sneaking;
    private float _crouch; // 0 standing … 1 sneaking, eased
    private float _verticalSpeed; // of the eased height

    public PlayerAvatar(string displayName, Color color)
    {
        _displayName = displayName;
        _color = color;
    }

    public PlayerAvatar() : this("", Colors.White) { }

    /// <summary>Plays this player's footsteps, if set.</summary>
    public Footsteps? Footsteps { get; set; }

    /// <summary>Hide the name tag (for your own avatar in third person).</summary>
    public bool ShowName { get; set; } = true;

    /// <summary>A stable, distinct color for a player ID.</summary>
    public static Color ColorFor(long id)
    {
        var hue = (float)((id * 0.61803398875) % 1.0);
        return Color.FromHsv(hue, 0.55f, 0.85f);
    }

    public override void _Ready()
    {
        var bodyMaterial = new StandardMaterial3D { AlbedoColor = _color, Roughness = 1f };
        var headMaterial = new StandardMaterial3D { AlbedoColor = _color.Lightened(0.35f), Roughness = 1f };
        var eyeMaterial = new StandardMaterial3D { AlbedoColor = new Color(0.05f, 0.05f, 0.07f), Roughness = 1f };

        _body = new Node3D();
        _body.AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(BodyWidth, BodyHeight, BodyDepth) },
            MaterialOverride = bodyMaterial,
            Position = new Vector3(0, BodyHeight / 2, 0),
        });
        AddChild(_body);

        // The head pivots at the neck. Forward is −Z, as for the camera.
        _head = new Node3D { Position = new Vector3(0, BodyHeight, 0) };
        _head.AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(HeadSize, HeadSize, HeadSize) },
            MaterialOverride = headMaterial,
            Position = new Vector3(0, HeadSize / 2, 0),
        });
        var eyeMesh = new BoxMesh { Size = new Vector3(0.12f, 0.035f, 0.02f) };
        foreach (var side in new[] { -1f, 1f })
        {
            _head.AddChild(new MeshInstance3D
            {
                Mesh = eyeMesh,
                MaterialOverride = eyeMaterial,
                Position = new Vector3(side * 0.11f, HeadSize * 0.58f, -HeadSize / 2 - 0.005f),
            });
        }
        AddChild(_head);

        _label = new Label3D
        {
            Text = _displayName,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            Position = new Vector3(0, BodyHeight + HeadSize + 0.3f, 0),
            FontSize = 48,
            PixelSize = 0.005f,
            OutlineSize = 12,
            NoDepthTest = true,
            Visible = ShowName,
        };
        AddChild(_label);
    }

    /// <summary>Sets where the player is and where they look. Remote avatars move there smoothly.</summary>
    /// <param name="feet">Position of the feet.</param>
    /// <param name="yaw">View yaw in radians (0 = facing −Z).</param>
    /// <param name="pitch">View pitch in radians (positive = up).</param>
    /// <param name="sneaking">Whether the player is sneaking.</param>
    public void SetState(Vector3 feet, float yaw, float pitch, bool sneaking, bool smooth = true)
    {
        _smooth = smooth;
        _sneaking = sneaking;
        _targetPosition = feet;
        _targetYaw = yaw;
        _targetPitch = pitch;
        if (_hasState)
            return;
        _hasState = true;
        Position = feet;
        _headYaw = _bodyYaw = yaw;
        _headPitch = pitch;
    }

    public override void _Process(double delta)
    {
        if (!_hasState)
            return;
        var dt = (float)delta;
        var t = _smooth ? 1f - Mathf.Exp(-FollowRate * dt) : 1f;

        // Across the ground it follows the updates; up and down it glides, so walking up steps
        // doesn't make it bob a cell at a time.
        var previous = Position;
        // Never trails by more than a step or so (a long fall would otherwise leave it far behind).
        var y = Mathf.Abs(_targetPosition.Y - previous.Y) > SnapHeight
            ? _targetPosition.Y
            : Smoothing.Damp(previous.Y, _targetPosition.Y, ref _verticalSpeed, StepSmoothTime, dt);
        y = Mathf.Clamp(y, _targetPosition.Y - MaxLag, _targetPosition.Y + MaxLag);
        Position = new Vector3(Mathf.Lerp(previous.X, _targetPosition.X, t), y, Mathf.Lerp(previous.Z, _targetPosition.Z, t));
        _headYaw = Mathf.LerpAngle(_headYaw, _targetYaw, t);
        _headPitch = Mathf.Lerp(_headPitch, _targetPitch, t);

        // Walking turns the body toward the direction of travel; walking backwards keeps it facing forward.
        var velocity = (Position - previous) / Mathf.Max(dt, 1e-4f);
        if (new Vector2(velocity.X, velocity.Z).LengthSquared() > 0.25f)
        {
            var moveYaw = Mathf.Atan2(-velocity.X, -velocity.Z);
            if (Mathf.Abs(Mathf.AngleDifference(_headYaw, moveYaw)) > Mathf.Pi / 2)
                moveYaw += Mathf.Pi;
            var goal = _headYaw + Mathf.Clamp(Mathf.AngleDifference(_headYaw, moveYaw), -MaxHeadTurn, MaxHeadTurn);
            _bodyYaw = Mathf.LerpAngle(_bodyYaw, goal, 1f - Mathf.Exp(-BodyTurnRate * dt));
        }

        // Standing still, the body only moves when the head turns past the limit.
        var turn = Mathf.AngleDifference(_bodyYaw, _headYaw);
        if (Mathf.Abs(turn) > MaxHeadTurn)
            _bodyYaw = _headYaw - Mathf.Sign(turn) * MaxHeadTurn;

        Footsteps?.Update(this, GlobalPosition, dt, _sneaking);

        _crouch = Mathf.MoveToward(_crouch, _sneaking ? 1 : 0, dt * 8);
        var lean = _crouch * SneakLean;
        var drop = _crouch * SneakDrop;
        _body.Position = new Vector3(0, -drop, 0);
        _body.Rotation = new Vector3(-lean, _bodyYaw, 0);
        // The neck sits on top of the leaning body.
        var neck = new Vector3(0, BodyHeight * Mathf.Cos(lean) - drop, -BodyHeight * Mathf.Sin(lean));
        _head.Position = new Basis(Vector3.Up, _bodyYaw) * neck;
        _head.Rotation = new Vector3(Mathf.Clamp(_headPitch, -1.4f, 1.4f), _headYaw, 0);
        _label.Visible = ShowName;
    }
}
