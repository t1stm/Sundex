using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Physics;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

/// <summary>
///     Walks the camera through the level as a player would: a <see cref="KinematicCharacterController" /> on the
///     level's colliders, with Shift to run, Space to jump, Ctrl to crouch and F for a flashlight. It pushes objects
///     that move.
/// </summary>
public sealed class WalkPreview : IDisposable
{
    private const float WalkSpeed = 4.5f;
    private const float RunSpeed = 8.5f;
    private const float MouseSensitivity = 0.0024f;

    // Enough to get the heaviest moving object going.
    private const float PushForce = 2500f;

    private readonly LevelPhysics _physics;
    private readonly KinematicCharacterController _body;
    private readonly Vector3[] _focus = new Vector3[1];
    private Vector3 _flashlightAim;

    /// <summary>Starts with the feet at <paramref name="feet" />, looking along <paramref name="yaw" />.</summary>
    public WalkPreview(LevelPhysics physics, Vector3 feet, float yaw, float pitch)
    {
        _physics = physics;
        Yaw = yaw;
        Pitch = pitch;
        _focus[0] = feet;
        // Stream the ground in before the first step, so the feet don't fall through it.
        physics.Update(0f, _focus);
        _body = new KinematicCharacterController(physics.Physics, (Vector3d)feet)
        {
            PushForce = PushForce,
            WaterQuery = (x, z) =>
            {
                var w = physics.Landscape.World.QueryWater((float)x, (float)z);
                return (w.InWater, w.SurfaceY, w.FlowVelocity);
            }
        };
        _body.EnableSensorVisitor();
        _body.EnableBody();
        physics.Characters.Add(_body);
    }

    public void Dispose()
    {
        _physics.Characters.Remove(_body);
        _body.Dispose();
    }

    public float Yaw { get; private set; }
    public float Pitch { get; private set; }
    public Vector3 Feet => (Vector3)_body.Position;
    public Vector3 Velocity => _body.Velocity;
    public bool Grounded => _body.Grounded;
    public bool IsWading => _body.IsWading;
    public bool IsSwimming => _body.IsSwimming;
    public float WaterDepth => _body.WaterDepth;
    public bool Sprinting { get; private set; }
    public float LandingSpeed => _body.LandingSpeed;

    /// <summary>The walking speed, without what a moving object under it or a shove adds.</summary>
    public float Speed => (_body.Velocity - _body.GroundVelocity - _body.ShoveVelocity).Xz.Length;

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
        Sprinting = run;

        var swimVert = 0f;
        if (_body.IsSwimming)
        {
            _body.SetCrouch(false);
            if (keys.IsKeyDown(Keys.Space)) swimVert += 1f;
            if (keys.IsKeyDown(Keys.LeftControl)) swimVert -= 1f;
        }
        else
        {
            _body.SetCrouch(keys.IsKeyDown(Keys.LeftControl));
            if (keys.IsKeyDown(Keys.Space)) _body.Jump();
        }
        _focus[0] = Feet;
        _physics.Update(dt, _focus);
        // The hand follows the eyes a little late.
        _flashlightAim = Vector3.Lerp(_flashlightAim, Front, 1f - MathF.Exp(-16f * dt));
        _body.Move(move * (run ? RunSpeed : WalkSpeed), dt, swimVert);

        // Emit interactive wakes when wading or swimming through water.
        if ((_body.IsWading || _body.IsSwimming) && _physics.Landscape.World.WindField is { } wind)
        {
            var speed = _body.Velocity.Length;
            if (speed > 0.15f)
            {
                wind.ClearInteractors();
                wind.AddInteractor(Feet + Vector3.UnitY * 0.4f, 0.75f, _body.Velocity, 1.2f);
            }
        }
    }

    public bool FlashlightOn { get; private set; }

    public void ToggleFlashlight()
    {
        FlashlightOn = !FlashlightOn;
        _flashlightAim = Front;
    }

    /// <summary>
    ///     Adds the flashlight, when it's on. It's held to the right of the eyes and below them, so the shadows it casts
    ///     show, and points at what the eyes look at some way ahead.
    /// </summary>
    public void AddFlashlight(LightTable lights)
    {
        if (!FlashlightOn) return;
        var hand = Eyes + new Vector3(-MathF.Sin(Yaw), 0f, MathF.Cos(Yaw)) * 0.22f - Vector3.UnitY * 0.2f;
        lights.AddSpotLight(hand, Eyes + _flashlightAim * 10f - hand, radius: 40f, new Vector3(1f, 0.93f, 0.82f),
            intensityCandela: 6000f, innerConeDegrees: 7f, outerConeDegrees: 24f);
    }

    public Vector3 Front
    {
        get
        {
            var (sinY, cosY) = MathF.SinCos(Yaw);
            var (sinP, cosP) = MathF.SinCos(Pitch);
            return new Vector3(cosY * cosP, sinP, sinY * cosP);
        }
    }

    public void ApplyTo(PerspectiveCamera camera)
    {
        camera.Position = Eyes;
        camera.Front = Front;
        camera.Up = Vector3.UnitY;
        camera.UpdateMatrix();
    }
}
