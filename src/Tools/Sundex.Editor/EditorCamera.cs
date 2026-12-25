using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

/// <summary>A saved camera view: where it is, where it looks, and whether it looks straight down.</summary>
public readonly record struct CameraBookmark(Vector3 Position, float Yaw, float Pitch, bool TopDown);

/// <summary>
///     Free-fly camera for inspecting and editing levels, with orbit, pan, a top-down overview and bookmarks, plus
///     reversed-Z-safe ray picking.
/// </summary>
public sealed class EditorCamera
{
    public const float EyeHeight = 1.75f;
    private const float DefaultSpeed = 18f;
    private const float FastMultiplier = 3.5f;
    private const float MouseSensitivity = 0.0024f;
    private const float MaxPitch = 1.52f;
    private const float UsualTopDown = 220f;
    private const float LowestTopDown = 5f;

    // W, S, D, A, E, Q: forward, back, right, left, up, down.
    private static readonly Keys[] MoveKeys = [Keys.W, Keys.S, Keys.D, Keys.A, Keys.E, Keys.Q];

    private CameraBookmark _beforeTopDown;
    private float _topDownGround;

    // One bit per MoveKeys entry: held since it went down with Ctrl, so it moves nothing.
    private int _chorded;

    public Vector3 Position { get; set; }
    public float Yaw { get; set; } = MathHelper.DegreesToRadians(-90f);
    public float Pitch { get; set; }

    /// <summary>Fly speed in metres per second, before Shift.</summary>
    public float Speed { get; private set; } = DefaultSpeed;

    /// <summary>Whether the camera looks straight down, flying level over the ground.</summary>
    public bool TopDown { get; private set; }

    public CameraBookmark?[] Bookmarks { get; } = new CameraBookmark?[9];

    public Vector3 Front
    {
        get
        {
            if (TopDown) return -Vector3.UnitY;
            var (sinY, cosY) = MathF.SinCos(Yaw);
            var (sinP, cosP) = MathF.SinCos(Pitch);
            return Vector3.Normalize(new Vector3(cosY * cosP, sinP, sinY * cosP));
        }
    }

    // Level, towards the yaw: forward on the ground, and the top of the screen when looking down.
    private Vector3 Heading
    {
        get
        {
            var (sinY, cosY) = MathF.SinCos(Yaw);
            return new Vector3(cosY, 0f, sinY);
        }
    }

    public Vector3 Up => TopDown ? Heading : Vector3.Normalize(Vector3.Cross(Right, Front));
    public Vector3 Right => Vector3.Normalize(Vector3.Cross(TopDown ? Heading : Front, Vector3.UnitY));

    public void JumpToSpawn(LevelSpawn spawn, World world)
    {
        TopDown = false;
        var groundY = world.HeightAt(spawn.Position.X, spawn.Position.Y);
        Position = new Vector3(spawn.Position.X, groundY + EyeHeight, spawn.Position.Y);
        Yaw = MathHelper.DegreesToRadians(spawn.Yaw);
        Pitch = Math.Clamp(MathHelper.DegreesToRadians(spawn.Pitch), -MaxPitch, MaxPitch);
    }

    public void Look(Vector2 delta)
    {
        Yaw += delta.X * MouseSensitivity;
        if (!TopDown) Pitch = Math.Clamp(Pitch - delta.Y * MouseSensitivity, -MaxPitch, MaxPitch);
    }

    /// <summary>Turns around <paramref name="pivot" /> by a pointer movement, keeping the distance to it.</summary>
    public void Orbit(Vector2 delta, Vector3 pivot)
    {
        if (TopDown) LeaveTopDown();
        var distance = MathF.Max(0.5f, (pivot - Position).Length);
        Look(delta);
        Position = pivot - Front * distance;
    }

    /// <summary>Slides the view sideways and up by a pointer movement, <paramref name="worldPerPixel" /> metres a pixel.</summary>
    public void Pan(Vector2 delta, float worldPerPixel) =>
        Position += (-Right * delta.X + Up * delta.Y) * worldPerPixel;

    /// <summary>How far over the ground the camera was in the top-down view when it was last raised or lowered.</summary>
    public float TopDownHeight => Position.Y - _topDownGround;

    /// <summary>Scales fly speed by 1.25 a scroll notch, or in the top-down view raises and lowers the camera over the ground.</summary>
    public void Scroll(float notches, World world)
    {
        if (TopDown)
        {
            _topDownGround = world.HeightAt(Position.X, Position.Z);
            Position = Position with { Y = _topDownGround + MathF.Max(LowestTopDown, TopDownHeight * MathF.Pow(0.85f, notches)) };
        }
        else
            Speed = Math.Clamp(Speed * MathF.Pow(1.25f, notches), 1f, 500f);
    }

    /// <summary>Whether a key that flies the camera is held.</summary>
    public static bool IsMoveKeyDown(KeyboardInput keys)
    {
        foreach (var key in MoveKeys)
            if (keys.IsKeyDown(key)) return true;
        return false;
    }

    public void Update(KeyboardInput keys, float dt)
    {
        var forward = TopDown ? Heading : Front;
        var right = Right;
        var move = Vector3.Zero;
        var ctrl = keys.IsKeyDown(Keys.LeftControl) || keys.IsKeyDown(Keys.RightControl);

        for (var i = 0; i < MoveKeys.Length; i++)
        {
            var bit = 1 << i;
            if (!keys.IsKeyDown(MoveKeys[i]))
            {
                _chorded &= ~bit;
                continue;
            }
            // A key that goes down with Ctrl (Ctrl+S, Ctrl+D) is the shortcut's until it comes back up, even if
            // Ctrl is let go first.
            if (ctrl) _chorded |= bit;
            if ((_chorded & bit) != 0) continue;
            move += i switch
            {
                0 => forward,
                1 => -forward,
                2 => right,
                3 => -right,
                4 => Vector3.UnitY,
                _ => -Vector3.UnitY
            };
        }

        if (move.LengthSquared <= 1e-6f) return;
        move.Normalize();
        var speed = Speed * (keys.IsKeyDown(Keys.LeftShift) || keys.IsKeyDown(Keys.RightShift) ? FastMultiplier : 1f);
        // Looking down, the view covers more ground the higher it is.
        if (TopDown) speed *= MathF.Max(1f, TopDownHeight / 60f);
        Position += move * (speed * dt);
    }

    /// <summary>Looks straight down from above, or back at the view from before.</summary>
    public void ToggleTopDown(World world)
    {
        if (TopDown)
        {
            LeaveTopDown();
            return;
        }
        _beforeTopDown = Bookmark();
        TopDown = true;
        var ground = world.HeightAt(Position.X, Position.Z);
        Position = Position with { Y = MathF.Max(Position.Y, ground + UsualTopDown) };
        _topDownGround = ground;
    }

    /// <summary>Moves back so a sphere at <paramref name="center" /> of <paramref name="radius" /> fills the view.</summary>
    public void Frame(Vector3 center, float radius, float fieldOfViewY)
    {
        var distance = MathF.Max(1f, radius) / MathF.Sin(fieldOfViewY * 0.5f) * 1.1f;
        Position = center - Front * distance;
    }

    public CameraBookmark Bookmark() => new(Position, Yaw, Pitch, TopDown);

    public void Restore(CameraBookmark bookmark)
    {
        Position = bookmark.Position;
        Yaw = bookmark.Yaw;
        Pitch = bookmark.Pitch;
        TopDown = bookmark.TopDown;
    }

    public void ApplyTo(PerspectiveCamera camera)
    {
        camera.Position = Position;
        camera.Front = Front;
        camera.Up = TopDown ? Heading : Vector3.UnitY;
        camera.UpdateMatrix();
    }

    /// <summary>
    ///     Runs <paramref name="renderAndCapture"/> using either the current camera view or a temporary pose framed at
    ///     <paramref name="spawn"/>, restoring both this editor camera and <paramref name="camera"/> immediately afterward.
    /// </summary>
    public void WithExportPreviewCamera(bool fromSpawn, LevelSpawn spawn, World world, PerspectiveCamera camera,
        Action renderAndCapture)
    {
        if (!fromSpawn)
        {
            renderAndCapture();
            return;
        }

        var savedBookmark = Bookmark();
        var savedPos = camera.Position;
        var savedFront = camera.Front;
        var savedUp = camera.Up;
        try
        {
            JumpToSpawn(spawn, world);
            ApplyTo(camera);
            renderAndCapture();
        }
        finally
        {
            Restore(savedBookmark);
            camera.Position = savedPos;
            camera.Front = savedFront;
            camera.Up = savedUp;
            camera.UpdateMatrix();
        }
    }

    /// <summary>Builds a world-space pick ray from client-pixel coordinates from the camera's basis.</summary>
    public static (Vector3 Origin, Vector3 Direction) BuildPickRay(Vector2 pointerClientPx, Vector2i clientSize,
        PerspectiveCamera camera)
    {
        var w = MathF.Max(1f, clientSize.X);
        var h = MathF.Max(1f, clientSize.Y);
        var ndcX = pointerClientPx.X / w * 2f - 1f;
        var ndcY = 1f - pointerClientPx.Y / h * 2f;
        var aspect = w / h;
        var tanHalfFov = MathF.Tan(camera.FieldOfViewY * 0.5f);
        var front = Vector3.Normalize(camera.Front);
        var right = Vector3.Normalize(Vector3.Cross(front, camera.Up));
        var up = Vector3.Cross(right, front);

        var dir = Vector3.Normalize(front + right * (ndcX * aspect * tanHalfFov) + up * (ndcY * tanHalfFov));
        return (camera.Position, dir);
    }

    /// <summary>Where <paramref name="world" /> lands on screen in client pixels, or null behind the camera.</summary>
    public static Vector2? Project(Vector3 world, Vector2i clientSize, PerspectiveCamera camera)
    {
        var front = Vector3.Normalize(camera.Front);
        var right = Vector3.Normalize(Vector3.Cross(front, camera.Up));
        var up = Vector3.Cross(right, front);
        var d = world - camera.Position;
        var depth = Vector3.Dot(d, front);
        if (depth <= 1e-3f) return null;
        var tanHalfFov = MathF.Tan(camera.FieldOfViewY * 0.5f);
        var aspect = MathF.Max(1f, clientSize.X) / MathF.Max(1f, clientSize.Y);
        var ndcX = Vector3.Dot(d, right) / (depth * tanHalfFov * aspect);
        var ndcY = Vector3.Dot(d, up) / (depth * tanHalfFov);
        return new Vector2((ndcX + 1f) * 0.5f * clientSize.X, (1f - ndcY) * 0.5f * clientSize.Y);
    }

    /// <summary>
    ///     Raymarches against <see cref="World.EvalHeight" /> with binary refinement to find the terrain hit. It reaches
    ///     further the higher up it starts, so that the ground below is always found.
    /// </summary>
    /// <param name="waits">Whether to work out ground that nothing has asked for yet. If not, only the hit itself is exact there.</param>
    public static bool RayMarchTerrain(World world, Vector3 origin, Vector3 direction, out Vector3 hitPoint, bool waits = true)
    {
        hitPoint = default;
        var t = 1.0f;
        var prevT = 0f;
        var above = origin.Y - (waits ? world.EvalHeight(origin.X, origin.Z) : world.HeightNow(origin.X, origin.Z, float.MinValue));
        if (above <= 0f)
            return false;
        var maxDistance = 600f + 2f * above;

        while (t < maxDistance)
        {
            var p = origin + direction * t;
            // Only a bridge that the ray comes down on, not one it passes under.
            var from = origin.Y + direction.Y * prevT;
            var h = SurfaceHeight(world, p.X, p.Z, from, waits);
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
                    if (mp.Y - SurfaceHeight(world, mp.X, mp.Z, from, waits) > 0f) lo = mid;
                    else hi = mid;
                }
                var finalT = (lo + hi) * 0.5f;
                var fp = origin + direction * finalT;
                if (world.IsOutsideVoid(fp.X, fp.Z))
                    return false;
                hitPoint = new Vector3(fp.X, SurfaceHeight(world, fp.X, fp.Z, from, waits: true), fp.Z);
                return true;
            }

            prevT = t;
            var step = MathF.Max(diff * 0.45f, Math.Clamp(t * 0.015f, 0.35f, 8f));
            t += step;
        }

        return false;
    }

    private void LeaveTopDown()
    {
        if (!TopDown) return;
        var at = Position;
        Restore(_beforeTopDown);
        // Come back down over where the overview had flown to.
        Position = new Vector3(at.X, _beforeTopDown.Position.Y, at.Z);
    }

    private static float SurfaceHeight(World world, float x, float z, float below, bool waits) =>
        waits ? world.Roads.Raise(x, z, world.EvalHeight(x, z), below) : world.HeightNow(x, z, below);
}
