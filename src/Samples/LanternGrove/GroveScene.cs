using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Engine;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using Sundex.Engine.Scenes;
using Sundex.Engine.Scenes.Arguments;
using Sundex.Render3D;

namespace LanternGrove;

/// <summary>A ring of standing stones lit by orbiting lanterns, drawn by the reference 3D renderer.</summary>
internal sealed class GroveScene(GameRuntime runtime) : Scene(runtime)
{
    private const float MoveSpeed = 6f;
    private const float LookSpeed = 0.004f;
    private const float KeyLookSpeed = 1.6f;

    private readonly ReferenceRenderer3D _renderer = new(runtime.Device);
    private readonly PerspectiveCamera _camera = new(new Vector3(0f, 3f, 30f), (1, 1));

    private Grove _grove = null!;
    private GPUTexture? _frame;
    private float _yaw = -MathHelper.PiOver2;
    private float _pitch = -0.06f;
    private float _time;
    private bool _paused;
    private double _fpsTime;
    private int _fpsFrames;

    public override void Initialize(InitArguments initArguments)
    {
        _grove = new Grove(Runtime.Device);
        _grove.Animate(_time);
        _renderer.Logger = Logger;

        var map = new InputActionMap()
            .AddVector2("Move",
                InputBinding.Composite2D(Keys.W, Keys.S, Keys.A, Keys.D),
                InputBinding.FromGamepadStick(rightStick: false))
            .AddVector2("Look",
                InputBinding.Composite2D(Keys.Up, Keys.Down, Keys.Left, Keys.Right),
                InputBinding.FromGamepadStick(rightStick: true))
            .AddDigital("Ascend",
                InputBinding.FromKey(Keys.E),
                InputBinding.FromKey(Keys.Space),
                InputBinding.FromGamepadButton(GamepadButton.RightBumper))
            .AddDigital("Descend",
                InputBinding.FromKey(Keys.Q),
                InputBinding.FromKey(Keys.C),
                InputBinding.FromGamepadButton(GamepadButton.LeftBumper))
            .AddDigital("Sprint",
                InputBinding.FromKey(Keys.LeftShift),
                InputBinding.FromGamepadButton(GamepadButton.LeftThumb))
            .AddDigital("Pause",
                InputBinding.FromKey(Keys.P),
                InputBinding.FromGamepadButton(GamepadButton.Start));
        Runtime.Input.PushContext("Gameplay", priority: 0, map);
    }

    public override void Update(UpdateArguments updateArgs)
    {
        var dt = (float)updateArgs.Delta;
        if (Runtime.Input.IsPressed("Pause")) _paused = !_paused;
        MoveCamera(dt);

        if (!_paused)
        {
            _time += dt;
            _grove.Animate(_time);
        }

        _fpsTime += updateArgs.Delta;
        _fpsFrames++;
        if (_fpsTime < 0.5) return;
        Runtime.Host.Title = $"Lantern Grove: {_fpsFrames / _fpsTime:F0} fps";
        _fpsTime = 0;
        _fpsFrames = 0;
    }

    public override void RenderOffscreen(RenderArguments renderArgs)
    {
        var size = Runtime.FramebufferSize;
        if (size.X <= 0 || size.Y <= 0) return;

        if (_frame is null || _frame.Width != size.X || _frame.Height != size.Y)
        {
            _frame?.Dispose();
            _frame = new GPUTexture
            {
                Width = size.X,
                Height = size.Y,
                Format = Runtime.Device.Capabilities.WindowFormat,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            _camera.Viewport = size;
            _camera.UpdateMatrix();
        }

        _renderer.RenderFrame(renderArgs.Commands, _grove.Data, _camera, size.X, size.Y, (float)renderArgs.Delta, _frame);
    }

    // The 3D frame fills the window; 2D drawing after the copy lands on top of it.
    public override void Render(RenderArguments renderArgs)
    {
        if (_frame is not null) renderArgs.Commands.CopyToTarget(_frame);
    }

    public override void Keyboard(KeyboardInput state) { }

    public override void Mouse(PointerInput mouseState, KeyboardInput keyboardState)
    {
        if (!mouseState.IsButtonDown(MouseButton.Left) && !mouseState.IsButtonDown(MouseButton.Right)) return;
        Look(mouseState.Delta.X * LookSpeed, -mouseState.Delta.Y * LookSpeed);
    }

    private void MoveCamera(float dt)
    {
        var look = Runtime.Input.GetVector2("Look");
        Look(look.X * KeyLookSpeed * dt, look.Y * KeyLookSpeed * dt);

        var forward = new Vector3(MathF.Cos(_yaw), 0f, MathF.Sin(_yaw));
        var right = Vector3.Cross(forward, Vector3.UnitY);
        var move2d = Runtime.Input.GetVector2("Move");
        var move = forward * move2d.Y + right * move2d.X;
        if (Runtime.Input.IsHeld("Ascend")) move += Vector3.UnitY;
        if (Runtime.Input.IsHeld("Descend")) move -= Vector3.UnitY;

        var position = _camera.Position;
        if (move != Vector3.Zero)
        {
            var speed = Runtime.Input.IsHeld("Sprint") ? MoveSpeed * 3f : MoveSpeed;
            var dir = move.LengthSquared > 1f ? Vector3.Normalize(move) : move;
            position += dir * speed * dt;
            position.Y = MathF.Max(position.Y, 0.3f);
        }

        _camera.Front = new Vector3(
            MathF.Cos(_pitch) * MathF.Cos(_yaw),
            MathF.Sin(_pitch),
            MathF.Cos(_pitch) * MathF.Sin(_yaw));
        _camera.Position = position;
    }

    private void Look(float yaw, float pitch)
    {
        _yaw += yaw;
        _pitch = Math.Clamp(_pitch + pitch, -1.5f, 1.5f);
    }

    public override void Shutdown()
    {
        _renderer.Dispose();
        _grove?.Dispose();
        _frame?.Dispose();
    }

    public override void Start() { }
    public override void TransitionedTo() { }
    public override void Resize(int width, int height) { }
    public override void FileDrop(string[] locations) { }
}
