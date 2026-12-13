using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

/// <summary>Free-fly camera for inspecting and editing levels, plus reversed-Z-safe ray picking.</summary>
public sealed class EditorCamera
{
    public const float EyeHeight = 1.75f;
    private const float BaseSpeed = 18f;
    private const float FastMultiplier = 3.5f;
    private const float MouseSensitivity = 0.0024f;
    private const float MaxPitch = 1.52f;

    public Vector3 Position { get; set; }
    public float Yaw { get; set; } = MathHelper.DegreesToRadians(-90f);
    public float Pitch { get; set; }

    public Vector3 Front
    {
        get
        {
            var (sinY, cosY) = MathF.SinCos(Yaw);
            var (sinP, cosP) = MathF.SinCos(Pitch);
            return Vector3.Normalize(new Vector3(cosY * cosP, sinP, sinY * cosP));
        }
    }

    public Vector3 Right => Vector3.Normalize(Vector3.Cross(Front, Vector3.UnitY));
    public Vector3 Up => Vector3.Normalize(Vector3.Cross(Right, Front));

    public void JumpToSpawn(LevelSpawn spawn, World world)
    {
        var groundY = world.HeightAt(spawn.Position.X, spawn.Position.Y);
        Position = new Vector3(spawn.Position.X, groundY + EyeHeight, spawn.Position.Y);
        Yaw = MathHelper.DegreesToRadians(spawn.Yaw);
        Pitch = Math.Clamp(MathHelper.DegreesToRadians(spawn.Pitch), -MaxPitch, MaxPitch);
    }

    public void Look(Vector2 delta)
    {
        Yaw += delta.X * MouseSensitivity;
        Pitch = Math.Clamp(Pitch - delta.Y * MouseSensitivity, -MaxPitch, MaxPitch);
    }

    public void Update(KeyboardInput keys, float dt)
    {
        var forward = Front;
        var right = Right;
        var move = Vector3.Zero;

        if (keys.IsKeyDown(Keys.W)) move += forward;
        if (keys.IsKeyDown(Keys.S)) move -= forward;
        if (keys.IsKeyDown(Keys.D)) move += right;
        if (keys.IsKeyDown(Keys.A)) move -= right;
        if (keys.IsKeyDown(Keys.E)) move += Vector3.UnitY;
        if (keys.IsKeyDown(Keys.Q)) move -= Vector3.UnitY;

        if (move.LengthSquared <= 1e-6f) return;
        move.Normalize();
        var speed = BaseSpeed * (keys.IsKeyDown(Keys.LeftShift) || keys.IsKeyDown(Keys.RightShift) ? FastMultiplier : 1f);
        Position += move * (speed * dt);
    }

    public void ApplyTo(PerspectiveCamera camera)
    {
        camera.Position = Position;
        camera.Front = Front;
        camera.Up = Vector3.UnitY;
        camera.UpdateMatrix();
    }

    /// <summary>Builds a world-space pick ray from client-pixel coordinates directly from camera basis vectors.</summary>
    public (Vector3 Origin, Vector3 Direction) BuildPickRay(Vector2 pointerClientPx, Vector2i clientSize, PerspectiveCamera camera)
    {
        var w = MathF.Max(1f, clientSize.X);
        var h = MathF.Max(1f, clientSize.Y);
        var ndcX = (pointerClientPx.X / w) * 2f - 1f;
        var ndcY = 1f - (pointerClientPx.Y / h) * 2f;
        var aspect = w / h;
        var tanHalfFov = MathF.Tan(camera.FieldOfViewY * 0.5f);

        var dir = Vector3.Normalize(
            Front
            + Right * (ndcX * aspect * tanHalfFov)
            + Up * (ndcY * tanHalfFov));
        return (Position, dir);
    }

    /// <summary>Raymarches against <see cref="World.EvalHeight" /> with binary refinement to find the terrain hit.</summary>
    public static bool RayMarchTerrain(World world, Vector3 origin, Vector3 direction, float maxDistance, out Vector3 hitPoint)
    {
        hitPoint = default;
        var t = 1.0f;
        var prevT = 0f;
        if (origin.Y <= world.EvalHeight(origin.X, origin.Z))
            return false;

        while (t < maxDistance)
        {
            var p = origin + direction * t;
            var h = world.EvalHeight(p.X, p.Z);
            var diff = p.Y - h;
            if (diff <= 0f)
            {
                // Binary refine between prevT and t.
                var lo = prevT;
                var hi = t;
                for (var iter = 0; iter < 12; iter++)
                {
                    var mid = (lo + hi) * 0.5f;
                    var mp = origin + direction * mid;
                    if (mp.Y - world.EvalHeight(mp.X, mp.Z) > 0f) lo = mid;
                    else hi = mid;
                }
                var finalT = (lo + hi) * 0.5f;
                var fp = origin + direction * finalT;
                if (world.IsOutsideVoid(fp.X, fp.Z))
                    return false;
                hitPoint = new Vector3(fp.X, world.EvalHeight(fp.X, fp.Z), fp.Z);
                return true;
            }

            prevT = t;
            var step = Math.Clamp(MathF.Max(diff * 0.45f, t * 0.015f), 0.35f, 8f);
            t += step;
        }

        return false;
    }
}
