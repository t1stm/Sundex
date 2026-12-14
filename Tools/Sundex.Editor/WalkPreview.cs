using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

/// <summary>
///     Walks the camera through the level as a player would: a <see cref="KinematicCharacterController" /> on the
///     level's colliders, with Shift to run, Space to jump and Ctrl to crouch.
/// </summary>
public sealed class WalkPreview : IDisposable
{
    private const float WalkSpeed = 4.5f;
    private const float RunSpeed = 8.5f;
    private const float MouseSensitivity = 0.0024f;

    private readonly LevelPhysics _physics;
    private readonly KinematicCharacterController _body;
    private readonly Vector3[] _focus = new Vector3[1];

    /// <summary>Starts with the feet at <paramref name="feet" />, looking along <paramref name="yaw" />.</summary>
    public WalkPreview(LevelPhysics physics, Vector3 feet, float yaw, float pitch)
    {
        _physics = physics;
        Yaw = yaw;
        Pitch = pitch;
        _focus[0] = feet;
        // Stream the ground in before the first step, so the feet don't fall through it.
        physics.Update(0f, _focus);
        _body = new KinematicCharacterController(physics.Physics, (Vector3d)feet);
        _body.EnableSensorVisitor();
    }

    public void Dispose() => _body.Dispose();

    public float Yaw { get; private set; }
    public float Pitch { get; private set; }
    public Vector3 Feet => (Vector3)_body.Position;
    public bool Grounded => _body.Grounded;
    public float Speed => _body.Velocity.Xz.Length;

    /// <summary>Where the eyes are, lower while crouching.</summary>
    public Vector3 Eyes => Feet + Vector3.UnitY * (EditorCamera.EyeHeight - (_body.StandingHeight - _body.Height));

    public void Look(Vector2 delta)
    {
        Yaw += delta.X * MouseSensitivity;
        Pitch = Math.Clamp(Pitch - delta.Y * MouseSensitivity, -1.5f, 1.5f);
    }

    public void Update(KeyboardInput keys, float dt)
    {
        var (sin, cos) = MathF.SinCos(Yaw);
        var forward = new Vector3(cos, 0f, sin);
        var right = new Vector3(-sin, 0f, cos);
        var move = Vector3.Zero;
        if (keys.IsKeyDown(Keys.W)) move += forward;
        if (keys.IsKeyDown(Keys.S)) move -= forward;
        if (keys.IsKeyDown(Keys.D)) move += right;
        if (keys.IsKeyDown(Keys.A)) move -= right;
        if (move.LengthSquared > 1e-6f) move.Normalize();
        var run = keys.IsKeyDown(Keys.LeftShift) || keys.IsKeyDown(Keys.RightShift);

        _body.SetCrouch(keys.IsKeyDown(Keys.LeftControl));
        if (keys.IsKeyDown(Keys.Space)) _body.Jump();
        _focus[0] = Feet;
        _physics.Update(dt, _focus);
        _body.Move(move * (run ? RunSpeed : WalkSpeed), dt);
    }

    public void ApplyTo(PerspectiveCamera camera)
    {
        var (sinY, cosY) = MathF.SinCos(Yaw);
        var (sinP, cosP) = MathF.SinCos(Pitch);
        camera.Position = Eyes;
        camera.Front = new Vector3(cosY * cosP, sinP, sinY * cosP);
        camera.Up = Vector3.UnitY;
        camera.UpdateMatrix();
    }
}
