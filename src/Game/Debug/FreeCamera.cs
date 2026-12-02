using Godot;

namespace Automs.Game.Debug;

/// <summary>
/// Developer fly camera. Hold right mouse to look; WASD to move; Space/Ctrl for up/down;
/// Shift to go fast; mouse wheel changes speed. Fixed keys for now; rebindable input comes later.
/// </summary>
public partial class FreeCamera : Camera3D
{
    private const float LookSensitivity = 0.0025f;

    private float _speed = 10f;
    private float _yaw;
    private float _pitch;

    public float Speed => _speed;

    public override void _Ready()
    {
        Far = 4000f;
        _yaw = Rotation.Y;
        _pitch = Rotation.X;
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Right } button:
                Input.MouseMode = button.Pressed ? Input.MouseModeEnum.Captured : Input.MouseModeEnum.Visible;
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.WheelUp, Pressed: true }:
                _speed = Mathf.Min(_speed * 1.25f, 500f);
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.WheelDown, Pressed: true }:
                _speed = Mathf.Max(_speed / 1.25f, 1f);
                break;
            case InputEventMouseMotion motion when Input.MouseMode == Input.MouseModeEnum.Captured:
                _yaw -= motion.Relative.X * LookSensitivity;
                _pitch = Mathf.Clamp(_pitch - motion.Relative.Y * LookSensitivity, -1.55f, 1.55f);
                Rotation = new Vector3(_pitch, _yaw, 0);
                break;
        }
    }

    public override void _Process(double delta)
    {
        var input = Vector3.Zero;
        if (Input.IsKeyPressed(Key.W)) input.Z -= 1;
        if (Input.IsKeyPressed(Key.S)) input.Z += 1;
        if (Input.IsKeyPressed(Key.A)) input.X -= 1;
        if (Input.IsKeyPressed(Key.D)) input.X += 1;
        if (Input.IsKeyPressed(Key.Space)) input.Y += 1;
        if (Input.IsKeyPressed(Key.Ctrl)) input.Y -= 1;
        if (input == Vector3.Zero)
            return;

        var flat = Basis.FromEuler(new Vector3(0, _yaw, 0));
        var direction = (flat * new Vector3(input.X, 0, input.Z)) + new Vector3(0, input.Y, 0);
        var speed = Input.IsKeyPressed(Key.Shift) ? _speed * 4f : _speed;
        Position += direction.Normalized() * speed * (float)delta;
    }
}
