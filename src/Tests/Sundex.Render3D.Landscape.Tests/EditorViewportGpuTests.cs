using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Editor.Gizmos;
using Sundex.Reactive;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class EditorViewportGpuTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    [Fact]
    public void GizmoSelectionAndBounds_DrawOverTheFrame_AndDebugViewsRender_SyncValidationClean()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        var level = new Level
        {
            Name = "Overlay",
            Generator = LevelGenerator.Flat,
            Bounds = new LevelBounds(new Vector2i(-1, -1), new Vector2i(1, 1))
        };
        WithRuntime(level, (runtime, renderer, camera, render) =>
        {
            var debug = new DebugDraw3D();
            runtime.Scene.CustomGeometry.Add(debug);
            var ground = runtime.World.HeightAt(0f, 0f);
            var origin = new Vector3(0f, ground + 1f, 0f);
            camera.Position = origin + new Vector3(0f, 4f, 9f);
            camera.LookAt(origin);

            var front = Vector3.Normalize(camera.Front);
            var right = Vector3.Normalize(Vector3.Cross(front, camera.Up));
            var view = new GizmoView(camera.Position, front, right, Vector3.Cross(right, front), camera.FieldOfViewY, Height);
            var gizmo = new TransformGizmo { Origin = origin, Mode = GizmoMode.Translate };
            gizmo.Draw(debug, view);
            debug.WireBox(Matrix4.CreateTranslation(origin), new Vector3(-1f), new Vector3(1f), new Vector4(1f, 0.85f, 0.25f, 1f));
            var min = level.Bounds!.Value.MinWorld;
            var max = level.Bounds.Value.MaxWorld;
            debug.Polyline([new Vector3(min.X, ground, min.Y), new Vector3(max.X, ground, min.Y), new Vector3(max.X, ground, max.Y),
                new Vector3(min.X, ground, max.Y)], new Vector4(1f, 0.6f, 0.2f, 1f), closed: true);
            Assert.True(debug.DrawsOverlay);

            var lit = render(8);
            Save(lit, "overlay-lit.png");
            // The X arrow is red over everything, halfway along it on screen.
            var tip = EditorCamera.Project(origin + Vector3.UnitX * gizmo.Size(view) * 0.6f, new Vector2i(Width, Height), camera)!.Value;
            Assert.True(Near(lit, tip, p => p.R > 200 && p.G < 120 && p.B < 120), $"No red arrow pixel near {tip}.");
            var yTip = EditorCamera.Project(origin + Vector3.UnitY * gizmo.Size(view) * 0.6f, new Vector2i(Width, Height), camera)!.Value;
            Assert.True(Near(lit, yTip, p => p.G > 180 && p.R < 160 && p.B < 140), $"No green arrow pixel near {yTip}.");

            // Each shading view renders and differs from the lit frame; the gizmo stays on top of them.
            foreach (var shading in new[] { ShadingView.Albedo, ShadingView.Normals, ShadingView.Roughness, ShadingView.ShadowCascades })
            {
                renderer.ShadingView = shading;
                var frame = render(3);
                Save(frame, $"overlay-{shading}.png");
                Assert.True(Difference(lit, frame) > 4.0, $"{shading} looks like the lit frame.");
                Assert.True(Near(frame, tip, p => p.R > 200 && p.G < 120 && p.B < 120), $"The gizmo is missing over {shading}.");
            }
            renderer.ShadingView = ShadingView.Lit;

            // Cleared, the overlay pass is skipped, and the frame draws as before.
            debug.Clear();
            Assert.False(debug.DrawsOverlay);
            var bare = render(3);
            Assert.False(Near(bare, tip, p => p.R > 200 && p.G < 120 && p.B < 120 && p.R - p.G > 120), "The gizmo outlived Clear.");
        });
    }

    [Fact]
    public void MultiSelectRotate_UndoRedo_AndHiding_KeepTheSceneInStep()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        var root = Path.Combine(Path.GetTempPath(), "sundex-editor-gizmo-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "Level");
            var source = Path.Combine(root, "src", "prop.glb");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            TestModels.WriteMinimalGlb(source);
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(source, Path.Combine(dir, LevelFile.AssetsDirName))).Replace('\\', '/');
            var group = new LevelObject { Name = "Group", Position = new Vector3(0f, 1f, -8f) };
            var level = new Level { Name = "Gizmo", Generator = LevelGenerator.Flat };
            level.Objects.Add(group);
            for (var i = 0; i < 3; i++)
                level.Objects.Add(new LevelObject { Name = $"Prop {i}", Mesh = mesh, ParentId = group.Id, Position = new Vector3(i * 2f - 2f, 1f, -8f) });
            LevelFile.Save(level, dir);
            var loaded = LevelFile.Load(dir);
            Assert.Equal("", loaded.Objects[0].Mesh);

            WithRuntime(loaded, (runtime, _, _, render) =>
            {
                Assert.Null(runtime.Objects[0].Asset);
                Assert.Null(runtime.Objects[0].LoadError);
                Assert.Equal(3, runtime.Scene.OpaqueScene.InstanceCount);
                var undo = new UndoStack();
                var start = runtime.Level.Objects.ToList();
                var pivot = start[0].Position;
                var turn = GizmoDelta.Identity with { Rotation = TransformMath.AxisAngle(Vector3.UnitY, MathHelper.PiOver2), AngleDegrees = 90f };
                var changes = new List<ObjectChange>();
                foreach (var before in start)
                {
                    var after = SelectionTransform.Apply(before, GizmoMode.Rotate, turn, pivot, Matrix3.Identity);
                    runtime.UpdateObject(after);
                    changes.Add(new ObjectChange(before.Id, before, after, runtime.IndexOf(before.Id)));
                }
                undo.Push(new ObjectsEditCommand(runtime, "Rotate", changes));
                AssertInStep(runtime);
                Assert.Equal(new Vector3(0f, 1f, -6f), Round(runtime.Level.Objects[1].Position));
                render(2);

                undo.Undo();
                Assert.Equal(start, runtime.Level.Objects);
                AssertInStep(runtime);
                undo.Redo();
                Assert.Equal(90f, runtime.Level.Objects[2].Rotation.Y, 3);
                AssertInStep(runtime);

                var hidden = runtime.Level.Objects[2].Id;
                runtime.SetHidden(hidden, true);
                Assert.Equal(2, runtime.Scene.OpaqueScene.InstanceCount);
                runtime.UpdateObject(runtime.FindObject(hidden)!.Data with { Position = new Vector3(5f, 1f, 5f) });
                Assert.Equal(2, runtime.Scene.OpaqueScene.InstanceCount);
                render(1);
                runtime.SetHidden(hidden, false);
                Assert.Equal(3, runtime.Scene.OpaqueScene.InstanceCount);
                AssertInStep(runtime);
                render(2);
            });
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // Every drawn object's instances hold its transform.
    private static void AssertInStep(LevelRuntime runtime)
    {
        Assert.Equal(runtime.Level.Objects.Select(o => o.Id), runtime.Objects.Select(o => o.Id));
        var transforms = runtime.Scene.OpaqueScene.Transforms;
        foreach (var live in runtime.Objects)
        {
            Assert.Equal(live.Data.BuildWorldMatrix(), live.WorldMatrix);
            foreach (var (_, instance) in live.Handles) Assert.Equal(live.WorldMatrix, transforms[instance]);
        }
    }

    private static Vector3 Round(Vector3 v) => new(MathF.Round(v.X, 3), MathF.Round(v.Y, 3), MathF.Round(v.Z, 3));

    private static bool Near(Rgba32[] pixels, Vector2 at, Func<Rgba32, bool> match, int radius = 3)
    {
        for (var y = (int)at.Y - radius; y <= (int)at.Y + radius; y++)
        for (var x = (int)at.X - radius; x <= (int)at.X + radius; x++)
            if (x is >= 0 and < Width && y is >= 0 and < Height && match(pixels[y * Width + x]))
                return true;
        return false;
    }

    // Mean absolute difference per channel, 0..255.
    private static double Difference(Rgba32[] a, Rgba32[] b)
    {
        double sum = 0;
        for (var i = 0; i < a.Length; i++)
            sum += Math.Abs(a[i].R - b[i].R) + Math.Abs(a[i].G - b[i].G) + Math.Abs(a[i].B - b[i].B);
        return sum / (a.Length * 3.0);
    }

    private void Save(Rgba32[] pixels, string name)
    {
        if (Environment.GetEnvironmentVariable("SUNDEX_EDITOR_CAPTURE_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        using var image = Image.LoadPixelData<Rgba32>(pixels, Width, Height);
        image.SaveAsPng(Path.Combine(dir, name));
        output.WriteLine($"Saved {Path.Combine(dir, name)}");
    }

    // Renders with sync validation on into the swapchain; the callback renders n frames and reads the last back.
    private void WithRuntime(Level level, Action<LevelRuntime, ReferenceRenderer3D, PerspectiveCamera, Func<int, Rgba32[]>> body)
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        var previous = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        var sink = new CaptureSink();
        try
        {
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(Width, Height), Title = "EditorViewportTest", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly]);
            using var renderer = LandscapeRenderer.Create(device);
            renderer.Logger = logger;
            using var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level);
            runtime.DayNight.DayLengthMinutes = 0f;
            var camera = new PerspectiveCamera(new Vector3(4f, 3f, 0f), new Vector2i(Width, Height)) { Front = new Vector3(0f, -0.2f, -1f) };
            camera.UpdateMatrix();
            var bytes = new byte[Width * Height * 4];

            body(runtime, renderer, camera, frames =>
            {
                for (var f = 0; f < frames; f++)
                {
                    runtime.PrepareFrame(camera.Position);
                    var cmd = device.BeginFrame();
                    renderer.RenderFrame(cmd, runtime.Scene, camera, Width, Height, 0.016f);
                    if (f == frames - 1) device.ReadPixels(new Box2i(0, 0, Width, Height), bytes);
                    device.EndFrame();
                }
                var pixels = new Rgba32[Width * Height];
                for (var i = 0; i < pixels.Length; i++)
                    pixels[i] = new Rgba32(bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]);
                return pixels;
            });
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previous;
        }

        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning
                        || e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)
                        || e.RenderMessage().Contains("Validation Warning", StringComparison.OrdinalIgnoreCase))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected warnings or Vulkan validation errors:\n" + string.Join('\n', problems));
    }
}
