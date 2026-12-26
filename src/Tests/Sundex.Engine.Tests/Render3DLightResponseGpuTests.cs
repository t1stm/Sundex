using System.Globalization;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DLightResponseGpuTests(ITestOutputHelper output)
{
    private const int Size = 256;

    // What is left of a light that went out counts as gone below this part of the step, or below this many of 255 levels.
    private const double GonePart = 0.1, GoneLevels = 1.5;

    // How much a pixel may stray from its mean while nothing changes, in levels.
    private const double Flicker = 0.4;

    private static readonly Vector3 Ahead = -Vector3.UnitZ;

    /// <summary>
    ///     A closed room with a dim lamp and a flashlight, which shines at the far wall, so that the ceiling and the side
    ///     wall get its light only by bounces.
    /// </summary>
    private sealed class Room : IDisposable
    {
        private readonly NativeWindow _window;
        private readonly Logger _logger = new LoggerConfiguration().CreateLogger();
        private readonly GpuScene _opaque = new(8);
        private readonly LightTable _lights = new() { SunIntensity = 0f, AmbientIntensity = 0f };
        private readonly float _exposure;
        private readonly int _panel;
        private readonly List<Vector2i> _spots = [];
        private readonly byte[] _pixels = new byte[Size * Size * 4];

        public IGraphicsDevice Device { get; }
        public ReferenceRenderer3D Renderer { get; }
        public Scene3DData Scene { get; }
        public PerspectiveCamera Camera { get; }

        public Room(float exposure, RtGiQuality quality, float length = 12f)
        {
            Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                              !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
                "No display server available for Vulkan GPU test.");
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            Assert.SkipUnless(backend.Probe(out var reason), reason ?? "Vulkan device unavailable.");
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "LightResponseTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            _window = new NativeWindow(settings);
            Device = backend.CreateDevice(_window, _logger);
            Renderer = new ReferenceRenderer3D(Device)
            {
                Samples = 4, AutoExposure = false, Exposure = exposure, BloomIntensity = 0f, RtGiQuality = quality
            };
            Assert.SkipUnless(Renderer.SupportsRayTracing, "The device has no ray queries.");
            Renderer.Atmosphere.Enabled = false;
            _exposure = exposure;

            var pool = new MeshPool();
            var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
            var materials = new MaterialTable();
            var white = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            void Place(Vector3 size, Vector3 center)
            {
                var transform = Matrix4.CreateScale(size) * Matrix4.CreateTranslation(center);
                _opaque.AddInstance(in transform, in box, white);
            }
            // The far wall is 6 m ahead of the middle, whatever the length.
            var middle = length / 2 - 6f;
            Place(new Vector3(8.6f, 0.3f, length + 0.6f), new Vector3(0f, -0.15f, middle));
            Place(new Vector3(8.6f, 0.3f, length + 0.6f), new Vector3(0f, 4.15f, middle));
            foreach (var side in (ReadOnlySpan<float>)[-1f, 1f])
            {
                Place(new Vector3(0.3f, 4f, length), new Vector3(side * 4.15f, 2f, middle));
                Place(new Vector3(8f, 4f, 0.3f), new Vector3(0f, 2f, middle + side * (length / 2 + 0.15f)));
            }
            var glowing = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), EmissiveAndRoughness = new Vector4(new Vector3(6f / exposure), 1f)
            });
            var hidden = PanelTransform(false);
            _panel = _opaque.AddInstance(in hidden, in box, glowing);
            Scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = _opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = _lights, Textures = []
            };
            Camera = new PerspectiveCamera(new Vector3(0f, 1.7f, 4f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(75f), NearPlane = 0.1f
            };
            LookAhead();

            // Where the ceiling and the left wall are seen, out of the flashlight's reach.
            for (var z = -4f; z <= 0f; z += 1f)
            {
                foreach (var point in (ReadOnlySpan<Vector3>)[new(-2.5f, 4f, z), new(0f, 4f, z), new(-4f, 1f, z), new(-4f, 2.5f, z)])
                {
                    var clip = new Vector4(point, 1f) * Camera.GetVPMatrix();
                    _spots.Add(new Vector2i((int)((clip.X / clip.W * 0.5f + 0.5f) * Size), (int)((0.5f - clip.Y / clip.W * 0.5f) * Size)));
                }
            }
            Assert.All(_spots, spot => Assert.True(spot.X is > 4 and < Size - 4 && spot.Y is > 4 and < Size - 4, $"{spot} is off screen."));
        }

        public void LookAhead() => Camera.LookAt(new Vector3(-2f, 2.4f, -6f));

        /// <summary>A glowing panel behind the camera, which isn't a lamp.</summary>
        public void ShowPanel(bool shown)
        {
            var transform = PanelTransform(shown);
            _opaque.UpdateTransform(_panel, in transform);
            _lights.NoteChange(new Vector3(0f, 2f, 5.8f), 12f);
        }

        private static Matrix4 PanelTransform(bool shown) =>
            Matrix4.CreateScale(4f, 2f, 0.1f) * Matrix4.CreateTranslation(0f, shown ? 2f : -50f, 5.8f);

        public void SetLights(Vector3? aim)
        {
            _lights.Clear();
            _lights.AddPointLight(new Vector3(0f, 2f, -2f), 20f, Vector3.One, 4f / _exposure);
            if (aim is { } direction) _lights.AddSpotLight(new Vector3(0.2f, 1.5f, 4f), direction, 40f, Vector3.One, 9000f / _exposure, 7f, 24f);
        }

        /// <summary>Draws a frame. Returns the green of the 5x5 pixels at every spot.</summary>
        public double[] Render(float dt)
        {
            Draw(dt, read: true);
            var values = new double[_spots.Count * 25];
            var i = 0;
            foreach (var spot in _spots)
            for (var dy = -2; dy <= 2; dy++)
            for (var dx = -2; dx <= 2; dx++)
                values[i++] = _pixels[((spot.Y + dy) * Size + spot.X + dx) * 4 + 1];
            return values;
        }

        /// <summary>Lets the light settle for 10 s, which is what the cache takes to pass it on over all bounces.</summary>
        public void Wait()
        {
            for (var f = 0; f < 150; f++) Draw(1f / 15f, read: false);
        }

        private void Draw(float dt, bool read)
        {
            var commands = Device.BeginFrame();
            Renderer.RenderFrame(commands, Scene, Camera, Size, Size, dt);
            if (read) Device.ReadPixels(new Box2i(0, 0, Size, Size), _pixels);
            Device.EndFrame();
        }

        /// <summary>
        ///     The picture once the light has settled from scratch: how much a pixel strays from its mean over some frames,
        ///     for the pixels on average, and the mean.
        /// </summary>
        public (double Deviation, double Mean) Settle(Vector3? aim, float dt)
        {
            SetLights(aim);
            Render(dt); // or what changed since would come after the reset
            Renderer.ResetTemporalHistory();
            Renderer.RtCache?.RequestClear();
            Wait();
            for (var f = 0; f < 160; f++) Draw(dt, read: false);
            const int count = 32;
            var all = Enumerable.Range(0, count).Select(_ => Render(dt)).ToArray();
            double deviation = 0, sum = 0;
            for (var i = 0; i < all[0].Length; i++)
            {
                var mean = all.Average(values => values[i]);
                deviation += Math.Sqrt(all.Average(values => (values[i] - mean) * (values[i] - mean)));
                sum += mean;
            }
            return (deviation / all[0].Length, sum / all[0].Length);
        }

        public void Dispose()
        {
            Scene.Dispose();
            Renderer.Dispose();
            Device.Dispose();
            _window.Dispose();
            _logger.Dispose();
        }
    }

    /// <summary>
    ///     Once the flashlight goes out, its bounced light has to go with it, however long a frame takes, and the picture
    ///     must not flicker while nothing changes.
    /// </summary>
    /// <param name="exposure">1 is a day's and 64 a night's, in which the denoiser keeps light for longer.</param>
    [Theory]
    [InlineData(64f, RtGiQuality.FinalGatherHalfRes)]
    [InlineData(1f, RtGiQuality.FinalGatherFullRes)]
    [InlineData(1f, RtGiQuality.PathTraced)]
    public void BouncedFlashlight_LeavesNoTrail(float exposure, RtGiQuality quality)
    {
        using var room = new Room(exposure, quality);
        var problems = new List<string>();
        foreach (var rate in (ReadOnlySpan<int>)[60, 30, 15])
        {
            var dt = 1f / rate;
            var on = room.Settle(Ahead, dt);
            var trail = new List<double>();
            room.SetLights(null);
            for (var t = 0f; t < 1.2f; t += dt) trail.Add(room.Render(dt).Average());
            var off = room.Settle(null, dt);

            var step = on.Mean - off.Mean;
            // Frame n of the trail is on screen n * dt after the light went out.
            var goneAfter = (trail.FindLastIndex(value => Math.Abs(value - off.Mean) > Math.Max(step * GonePart, GoneLevels)) + 1) * 1000.0 / rate;
            var left = string.Join(", ", new[] { 50, 100, 150, 300 }.Select(ms => Part(trail[(int)(ms * rate / 1000.0 + 0.01)], off.Mean, step) + $" at {ms} ms"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{rate} FPS: lit {on.Mean:F1} ±{on.Deviation:F3}, dark {off.Mean:F1} ±{off.Deviation:F3}, gone after {goneAfter:F0} ms, left {left}"));
            if (step < 20) problems.Add($"{rate} FPS: the flashlight's bounced light can't be seen.");
            if (goneAfter > 150) problems.Add($"{rate} FPS: the light is gone after {goneAfter:F0} ms.");
            if (Math.Max(on.Deviation, off.Deviation) > Flicker) problems.Add($"{rate} FPS: the picture flickers.");
        }
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    /// <summary>One ray that the pixels share has to light the room like the rays that each pixel traces for itself.</summary>
    [Theory]
    [InlineData(64f, RtGiQuality.FinalGatherHalfRes)]
    [InlineData(1f, RtGiQuality.FinalGatherFullRes)]
    public void SharedRays_LightTheRoomLikeMoreRays(float exposure, RtGiQuality quality)
    {
        const float dt = 1f / 60f;
        using var room = new Room(exposure, quality);
        var problems = new List<string>();
        room.Renderer.RtGatherMode = RtGatherMode.Rays4;
        var own = room.Settle(Ahead, dt);
        room.Renderer.RtGatherMode = RtGatherMode.Rays2;
        var two = room.Settle(Ahead, dt);
        room.Renderer.RtGatherMode = RtGatherMode.Reuse;
        var shared = room.Settle(Ahead, dt);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"up to 4 rays {own.Mean:F1} ±{own.Deviation:F3}, up to 2 {two.Mean:F1} ±{two.Deviation:F3}, shared {shared.Mean:F1} ±{shared.Deviation:F3}"));
        if (Math.Abs(shared.Mean / own.Mean - 1.0) > 0.08) problems.Add("Shared rays change the brightness.");
        if (Math.Max(two.Deviation, shared.Deviation) > Flicker) problems.Add("The picture flickers.");
        room.SetLights(null);
        CheckTrail(room, "shared", 60, shared.Mean, null, Trail(room, 60), problems);
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    /// <summary>A glowing object goes out, which is no lamp.</summary>
    [Theory]
    [InlineData(60)]
    [InlineData(30)]
    [InlineData(15)]
    public void GlowThatWentOut_LeavesNoTrail(int rate)
    {
        using var room = new Room(64f, RtGiQuality.FinalGatherHalfRes);
        var problems = new List<string>();
        room.ShowPanel(true);
        var on = room.Settle(null, 1f / rate);
        room.ShowPanel(false);
        CheckTrail(room, "glow", rate, on.Mean, null, Trail(room, rate), problems);
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    /// <summary>
    ///     The flashlight turns away in 0.4 s, up to behind the camera. After that the picture has to be what it is there
    ///     from scratch. By day the brightness wanders from frame to frame by up to half of what the limit allows, so this looks
    ///     at the average of some turns.
    /// </summary>
    [Theory]
    [InlineData(64f, RtGiQuality.FinalGatherHalfRes)]
    [InlineData(1f, RtGiQuality.FinalGatherFullRes)]
    [InlineData(1f, RtGiQuality.PathTraced)]
    public void TurnedFlashlight_LeavesNoTrail(float exposure, RtGiQuality quality)
    {
        const int count = 5;
        const float seconds = 0.4f, angle = 2.6f;
        using var room = new Room(exposure, quality);
        var problems = new List<string>();
        foreach (var rate in (ReadOnlySpan<int>)[60, 15])
        {
            var on = room.Settle(Ahead, 1f / rate);
            var turns = new List<double>[count];
            for (var i = 0; i < count; i++)
            {
                room.SetLights(Ahead);
                if (i > 0) room.Wait();
                for (var t = 1f / rate; t < seconds; t += 1f / rate)
                {
                    room.SetLights(Turned(t / seconds * angle));
                    room.Render(1f / rate);
                }
                room.SetLights(Turned(angle));
                turns[i] = Trail(room, rate);
            }
            var trail = turns[0].Select((_, f) => turns.Average(turn => turn[f])).ToList();
            CheckTrail(room, "turned", rate, on.Mean, Turned(angle), trail, problems);
        }
        Assert.True(problems.Count == 0, string.Join('\n', problems));

        static Vector3 Turned(float radians) => new(MathF.Sin(radians), 0f, -MathF.Cos(radians));
    }

    // How bright the frames after a change are.
    private static List<double> Trail(Room room, int rate)
    {
        var dt = 1f / rate;
        var trail = new List<double>();
        for (var t = 0f; t < 1.2f; t += dt) trail.Add(room.Render(dt).Average());
        return trail;
    }

    // Compares the frames after the light changed with the same light from scratch.
    private void CheckTrail(Room room, string name, int rate, double before, Vector3? aim, List<double> trail, List<string> problems)
    {
        var after = room.Settle(aim, 1f / rate);
        var step = before - after.Mean;
        var goneAfter = (trail.FindLastIndex(value => Math.Abs(value - after.Mean) > Math.Max(step * GonePart, GoneLevels)) + 1) * 1000.0 / rate;
        output.WriteLine($"{name}, {rate} FPS: {before:F1} to {after.Mean:F1}, gone after {goneAfter:F0} ms, left " +
                         string.Join(' ', trail.Take(rate / 3).Select(value => Part(value, after.Mean, step))));
        if (step < 20) problems.Add($"{rate} FPS: the change can't be seen.");
        if (goneAfter > 150) problems.Add($"{rate} FPS: the light is gone after {goneAfter:F0} ms.");
    }

    /// <summary>The flashlight goes out while the camera looks away from what it lit, down a long hall.</summary>
    [Fact]
    public void LightThatWentOutOffScreen_IsNotRemembered()
    {
        const float dt = 1f / 60f;
        using var room = new Room(64f, RtGiQuality.FinalGatherHalfRes, length: 90f);
        var on = room.Settle(Ahead, dt);
        room.Camera.LookAt(new Vector3(0f, 1.7f, 80f));
        for (var f = 0; f < 20; f++) room.Render(dt);
        room.SetLights(null);
        for (var f = 0; f < 90; f++) room.Render(dt);
        room.LookAhead();
        var trail = Enumerable.Range(0, 60).Select(_ => room.Render(dt).Average()).ToList();
        var off = room.Settle(null, dt);
        var step = on.Mean - off.Mean;
        output.WriteLine($"lit {on.Mean:F1}, dark {off.Mean:F1}, left " + string.Join(' ', trail.Take(20).Select(value => Part(value, off.Mean, step))));
        Assert.True(step >= 20, "The flashlight's bounced light can't be seen.");
        Assert.True(trail[9] - off.Mean <= Math.Max(step * GonePart, GoneLevels), "The light is still there after 150 ms.");
    }

    private static string Part(double value, double from, double step) =>
        ((value - from) / step * 100).ToString("F0", CultureInfo.InvariantCulture) + "%";
}
