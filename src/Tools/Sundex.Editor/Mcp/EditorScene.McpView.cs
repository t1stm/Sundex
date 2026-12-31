using System.ComponentModel;
using System.Diagnostics;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Editor.Mcp;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Image = SixLabors.ImageSharp.Image;

namespace Sundex.Editor;

public sealed partial class EditorScene
{
    // The second view takes GPU memory, so it goes when nobody takes pictures. Making it again stops the window for seconds.
    private const float ShotViewIdleSeconds = 600f;
    private const float FarJump = 60f; // metres that the ground around the camera has to load again for

    private sealed record Shot(PerspectiveCamera Camera, ShadingView Mode, bool IsMap, Action<DebugDraw3D>? Lines, bool IsPng,
        TaskCompletionSource<(byte[] Bytes, bool Settled)> Done, AgentCall? For, float Exposure = 0f);

    private readonly Queue<Shot> _shots = new();
    private LevelView? _shotView;
    private GPUTexture? _shotTarget;
    private DebugDraw3D? _shotLines;
    private Vector3? _lastShotAt;
    private int _shotFrames, _shotCalmFrames;
    private long _shotStarted;
    private bool _shotIsFar;
    private float _sinceShot;

    // One frame of the picture for each frame of the user's, so the editor goes on while it's taken.
    private void UpdateShots(float dt)
    {
        if (_shots.Count == 0)
        {
            _sinceShot += dt;
            if (_shotView is null || _sinceShot < ShotViewIdleSeconds) return;
            _shotView.Dispose();
            _shotTarget?.Dispose();
            (_shotView, _shotTarget, _shotLines, _lastShotAt) = (null, null, null, null);
            return;
        }

        Frame.Wake?.Invoke();
        _sinceShot = 0f;
        var shot = _shots.Peek();
        try
        {
            var size = shot.Camera.Viewport;
            if (_shotView is null)
            {
                _shotView = new LevelView(Runtime.Device, Runtime.AssetProvider.ShaderPool, _runtime, _renderer);
                _shotLines = new DebugDraw3D();
                _shotView.CustomGeometry.Add(_shotLines);
            }
            if (_shotTarget is null || _shotTarget.Width != size.X || _shotTarget.Height != size.Y)
            {
                _shotTarget?.Dispose();
                _shotTarget = new GPUTexture
                {
                    Width = size.X,
                    Height = size.Y,
                    Format = Runtime.Device.Capabilities.WindowFormat,
                    Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                    MipLevels = 1,
                    MipmapMode = MipmapMode.Disabled
                };
            }
            if (_shotFrames == 0)
            {
                _shotStarted = Stopwatch.GetTimestamp();
                _shotIsFar = _lastShotAt is not { } last || (last - shot.Camera.Position).Length > FarJump;
                _lastShotAt = shot.Camera.Position;
                _shotView.ResetHistory();
            }

            _shotLines!.Clear();
            shot.Lines?.Invoke(_shotLines);
            var commands = Runtime.Device.BeginFrame();
            var done = false;
            try
            {
                _shotView.Render(commands, shot.Camera, _shotTarget, 1f / 60f, renderer => Tune(renderer, shot), shot.Exposure);
                _shotFrames++;
                _shotCalmFrames = Streaming.Pending == 0 && _shotView.Renderer.IsRtSettled ? _shotCalmFrames + 1 : 0;
                var seconds = Stopwatch.GetElapsedTime(_shotStarted).TotalSeconds;
                var isCalm = _shotCalmFrames >= 12 && _shotFrames >= (_shotIsFar ? 150 : 90) && seconds > (_shotIsFar ? 1.2 : 0.4);
                if (isCalm || seconds > 20.0)
                {
                    done = true;
                    var pixels = new byte[size.X * size.Y * 4];
                    Runtime.Device.ReadPixels(new Box2i(0, 0, size.X, size.Y), pixels);
                    _ = Task.Run(() =>
                    {
                        using var image = Image.LoadPixelData<Rgba32>(pixels, size.X, size.Y);
                        using var file = new MemoryStream();
                        if (shot.IsPng) image.SaveAsPng(file);
                        else image.SaveAsJpeg(file, new JpegEncoder { Quality = 88 });
                        var bytes = file.ToArray();
                        shot.Done.TrySetResult((bytes, isCalm));
                        if (shot.For is { } call) KeepAgentPicture(call, bytes, shot.IsPng ? ".png" : ".jpg");
                    }).ContinueWith(t => shot.Done.TrySetException(t.Exception!.GetBaseException()), TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            finally
            {
                Runtime.Device.EndFrame();
            }
            if (done) NextShot();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Couldn't take a screenshot");
            shot.Done.TrySetException(new InvalidOperationException($"Couldn't take the screenshot: {ex.Message}"));
            NextShot();
        }

        void NextShot()
        {
            _shots.Dequeue();
            _shotFrames = _shotCalmFrames = 0;
        }

        static void Tune(ReferenceRenderer3D renderer, Shot shot)
        {
            renderer.Upscaler = Upscaler.Off;
            renderer.RenderScale = 1f;
            // The picture is taken after a second or two, when a slow adaptation would still be on its way.
            renderer.AdaptationSpeed = new Vector2(20f);
            renderer.Samples = Math.Max(4, renderer.Samples);
            renderer.ShadingView = shot.Mode;
            // Eyes that are used to the light already.
            renderer.AdaptationSpeed = new Vector2(1000f);
            if (!shot.IsMap) return;
            renderer.Atmosphere.HazeDensity = 0f;
            renderer.Atmosphere.ValleyHaze = Vector4.Zero;
        }
    }

    internal sealed partial class McpTools
    {
        private const float EyeHeight = 1.7f;

        [McpServerTool(ReadOnly = true), Description("Takes a picture of the level from anywhere, with a camera of its own. Give 'position' and 'target' (or yaw and pitch), or only 'entityId' to look at one thing. [x, z] positions stand at eye height on the ground, [x, z] targets are 1 m above it.")]
        public async Task<CallToolResult> screenshot(
            [Description("[x, y, z], or [x, z] for a person standing there")] float[]? position = null,
            [Description("[x, y, z] or [x, z] to look at")] float[]? target = null,
            [Description("Degrees, when there's no target: -90 looks to -Z (north), 0 to +X (east), 90 to +Z, 180 to -X")] float yaw = -90f,
            [Description("Degrees, when there's no target: negative looks down")] float pitch = 0f,
            [Description("An object, light, spline or other entity to look at. With no position the camera picks one by its size.")] string? entityId = null,
            [Description("Vertical field of view in degrees. 60 is natural, 35 is a tele lens, 80 wide.")] float fov = 60f,
            int width = 1280, int height = 720,
            [Description("Lit, or to check surfaces: Albedo, Normals, Roughness")] ShadingView mode = ShadingView.Lit,
            [Description("PNG instead of JPEG")] bool png = false,
            [Description("Stops brighter (or darker, below 0) than the eye would see it, -8 to 8. 2 to 4 shows dark rooms.")] float exposure = 0f,
            CancellationToken cancelled = default)
        {
            var what = await scene.OnMainThread(() =>
            {
                Vector3? lookAt = target is null ? null : target.Length == 2 ? OverGround(target[0], target[1], 1f) : ToVector3(target, "target");
                Vector3? from = position is null ? null : position.Length == 2 ? OverGround(position[0], position[1], EyeHeight) : ToVector3(position, "position");
                if (entityId is not null)
                {
                    var (center, radius) = Around(entityId);
                    lookAt ??= center;
                    if (from is null)
                    {
                        var distance = MathF.Max(1.5f, radius * 1.15f / MathF.Sin(MathHelper.DegreesToRadians(Math.Clamp(fov, 5f, 120f)) * 0.5f));
                        var eye = center + Vector3.Normalize(new Vector3(0.75f, 0.45f, 1f)) * distance;
                        from = eye with { Y = MathF.Max(eye.Y, GroundAt(eye.X, eye.Z) + 0.5f) };
                    }
                }
                if (from is not { } at) throw new ArgumentException("Give a 'position' or an 'entityId'.");
                var ground = GroundAt(at.X, at.Z);
                var camera = new PerspectiveCamera(at, SizeOf(width, height), MathHelper.DegreesToRadians(Math.Clamp(fov, 5f, 120f)), 0.05f);
                if (lookAt is { } there && (there - at).LengthSquared > 1e-6f) camera.LookAt(there);
                else
                {
                    var (y, p) = (MathHelper.DegreesToRadians(yaw), MathHelper.DegreesToRadians(Math.Clamp(pitch, -89f, 89f)));
                    camera.LookAt(at + new Vector3(MathF.Cos(p) * MathF.Cos(y), MathF.Sin(p), MathF.Cos(p) * MathF.Sin(y)));
                }
                if (MathF.Abs(camera.Front.Y) > 0.999f)
                {
                    camera.Up = -Vector3.UnitZ;
                    camera.UpdateMatrix();
                }
                var note = $"Camera at [{at.X:0.#}, {at.Y:0.#}, {at.Z:0.#}], {at.Y - ground:0.#} m above the ground." + (at.Y < ground ? " It's under the ground!" : "");
                return (Shot: Queue(camera, mode, false, null, png, Math.Clamp(exposure, -8f, 8f)), Note: note);
            });
            return await Taken(what.Shot, what.Note, png, cancelled);
        }

        [McpServerTool(ReadOnly = true), Description("A map-like picture straight down on an area, north (-Z) up, with a grid of metres over it. The way to check layouts.")]
        public async Task<CallToolResult> top_view(
            [Description("[x, z] of the middle")] float[] center,
            [Description("Metres from one side of the picture to the other")] float size = 256f,
            [Description("Metres between grid lines, 0 for none. The lines of x = 0 and z = 0 are blue and red.")] float grid = 32f,
            int pixels = 1024, ShadingView mode = ShadingView.Lit, CancellationToken cancelled = default)
        {
            var what = await scene.OnMainThread(() =>
            {
                var at = ToVector2(center, "center");
                size = Math.Clamp(size, 4f, 4000f);
                // From far up through a narrow lens, so that buildings hardly lean.
                const float narrow = 0.45f;
                var ground = GroundAt(at.X, at.Y);
                var up = size * 0.5f / MathF.Tan(narrow * 0.5f);
                var camera = new PerspectiveCamera(new Vector3(at.X, ground + up, at.Y), SizeOf(pixels, pixels), narrow, 0.5f) { Front = -Vector3.UnitY, Up = -Vector3.UnitZ };
                camera.UpdateMatrix();
                var min = at - new Vector2(size * 0.5f);
                var note = $"x from {min.X:0.#} (left) to {min.X + size:0.#} (right), z from {min.Y:0.#} (top) to {min.Y + size:0.#} (bottom) at the height of the middle, {size / Math.Clamp(pixels, 64, 2048):0.###} m a pixel."
                           + (grid > 0f ? $" Grid lines at multiples of {grid:0.#} m." : "");
                return (Shot: Queue(camera, mode, true, grid > 0f ? lines => Grid(lines, min, ground, size, grid) : null, false), Note: note);
            });
            return await Taken(what.Shot, what.Note, false, cancelled);
        }

        [McpServerTool(ReadOnly = true), Description("What lies between one place and another: the first ground or object that a ray hits on the way, where, and how far. For sight lines, and for heights of roofs and floors: aim straight down.")]
        public Task<string> raycast(float[] from, float[] to, [Description("Go on past 'to', which then only gives the direction")] bool beyond = false) => Do(() =>
        {
            var (origin, end) = (ToVector3(from, "from"), ToVector3(to, "to"));
            if (origin == end) throw new ArgumentException("'from' and 'to' are the same place.");
            var direction = Vector3.Normalize(end - origin);
            var reach = beyond ? float.PositiveInfinity : (end - origin).Length;
            var hitsObject = scene._picker.Pick(scene._runtime, origin, direction, null, out var hit) && hit.Distance <= reach;
            var hitsGround = EditorCamera.RayMarchTerrain(scene._runtime.World, origin, direction, out var ground);
            var distance = (ground - origin).Length;
            hitsGround &= distance <= reach;
            if (hitsObject && (!hitsGround || hit.Distance < distance))
                return new { hits = "object", id = (Guid?)hit.Id, name = scene._runtime.FindObject(hit.Id)?.Data.Name, point = (float[])[hit.Point.X, hit.Point.Y, hit.Point.Z], hit.Distance };
            return hitsGround
                ? new { hits = "ground", id = (Guid?)null, name = (string?)null, point = (float[])[ground.X, ground.Y, ground.Z], Distance = distance }
                : (object)new { hits = "nothing" };
        });

        // ---- Shared ----

        private static void Grid(DebugDraw3D lines, Vector2 min, float height, float size, float step)
        {
            step = MathF.Max(step, size / 64f);
            for (var x = MathF.Ceiling(min.X / step) * step; x <= min.X + size; x += step) Line(new Vector2(x, min.Y), new Vector2(x, min.Y + size), MathF.Abs(x) < 0.01f ? new Vector4(0.2f, 0.45f, 1f, 1f) : new Vector4(1f, 1f, 1f, 0.35f));
            for (var z = MathF.Ceiling(min.Y / step) * step; z <= min.Y + size; z += step) Line(new Vector2(min.X, z), new Vector2(min.X + size, z), MathF.Abs(z) < 0.01f ? new Vector4(1f, 0.25f, 0.2f, 1f) : new Vector4(1f, 1f, 1f, 0.35f));

            void Line(Vector2 a, Vector2 b, Vector4 color) =>
                lines.Line(new Vector3(a.X, height, a.Y), new Vector3(b.X, height, b.Y), color, DebugDepth.OnTop, 1.5f);
        }

        private static Vector2i SizeOf(int width, int height) => new(Math.Clamp(width, 64, 2048) & ~1, Math.Clamp(height, 64, 2048) & ~1);

        private Vector3 OverGround(float x, float z, float above)
        {
            var ground = GroundAt(x, z);
            if (scene._runtime.World.TryGetWaterHeight(x, z, out var water)) ground = MathF.Max(ground, water);
            return new Vector3(x, ground + above, z);
        }

        private Task<(byte[] Bytes, bool Settled)> Queue(PerspectiveCamera camera, ShadingView mode, bool isMap, Action<DebugDraw3D>? lines, bool png, float exposure = 0f)
        {
            if (scene._shots.Count >= 32) throw new InvalidOperationException("Too many screenshots are waiting. Try again in a while.");
            var done = new TaskCompletionSource<(byte[] Bytes, bool Settled)>(TaskCreationOptions.RunContinuationsAsynchronously);
            scene._shots.Enqueue(new Shot(camera, mode, isMap, lines, png, done, scene._acting, exposure));
            if (scene._acting is { } call) call.Places = [new AgentPlace(PlaceShape.Camera, camera.Position, camera.Position) { Camera = camera, Mode = mode }];
            return done.Task;
        }

        private static async Task<CallToolResult> Taken(Task<(byte[] Bytes, bool Settled)> shot, string note, bool png, CancellationToken cancelled)
        {
            var (bytes, settled) = await shot.WaitAsync(cancelled);
            if (!settled) note += " The ground or the vegetation was still loading: take it again to see all of it.";
            return new CallToolResult { Content = [ImageContentBlock.FromBytes(bytes, png ? "image/png" : "image/jpeg"), new TextContentBlock { Text = note }] };
        }

        private (Vector3 Center, float Radius) Around(string id)
        {
            if (Level.PrefabInstances.Find(p => p.Id.ToString() == id) is { } instance)
                return Combined(MembersOf(instance.Id).Select(m => SphereOf(m.Item)));
            var item = Find(id).Item;
            if (item is LevelObject { Mesh.Length: 0 } group && Descendants([group.Id]) is { Count: > 0 } children) return Combined(children.Select(SphereOf));
            return SphereOf(item);

            static (Vector3, float) Combined(IEnumerable<(Vector3 Center, float Radius)> all)
            {
                var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
                foreach (var (center, radius) in all)
                    (min, max) = (Vector3.ComponentMin(min, center - new Vector3(radius)), Vector3.ComponentMax(max, center + new Vector3(radius)));
                return ((min + max) * 0.5f, (max - min).Length * 0.5f / MathF.Sqrt(3f));
            }
        }

        private (Vector3 Center, float Radius) SphereOf(object item)
        {
            switch (item)
            {
                case LevelObject obj when scene._runtime.FindObject(obj.Id) is { Asset: { } asset } live:
                    var middle = Vector3.TransformPosition((asset.BoundsMin + asset.BoundsMax) * 0.5f, live.WorldMatrix);
                    var scale = MathF.Max(MathF.Abs(obj.Scale.X), MathF.Max(MathF.Abs(obj.Scale.Y), MathF.Abs(obj.Scale.Z)));
                    return (middle, MathF.Max(0.1f, (asset.BoundsMax - asset.BoundsMin).Length * 0.5f * scale));
                case LevelObject obj when LevelGrownTree.TryRead(obj, out var tree):
                    return (tree.Position + new Vector3(0f, tree.Height * 0.5f, 0f), tree.Height * 0.55f);
                case LevelSpline { Points.Count: > 0 } spline:
                    var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
                    foreach (var point in spline.Points) (min, max) = (Vector3.ComponentMin(min, point.Position), Vector3.ComponentMax(max, point.Position));
                    return ((min + max) * 0.5f, MathF.Max(5f, (max - min).Length * 0.5f));
                case LevelWaterBody water:
                    return (new Vector3(water.Center.X, water.Elevation, water.Center.Y), MathF.Max(5f, water.HalfExtents.Length));
                default:
                    return PlaceOf(item) is { } place ? (place.Position, 3f) : throw new ArgumentException("It has no place to look at.");
            }
        }
    }
}
