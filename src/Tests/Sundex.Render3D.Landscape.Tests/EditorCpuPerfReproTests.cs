using System.Diagnostics;
using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Common.Input;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Components;
using Sundex.Editor;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Scenes.Arguments;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class EditorCpuPerfReproTests(ITestOutputHelper output)
{
    /// <summary>Without one, GLFW fails inside a native callback and takes the whole test host down.</summary>
    internal static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    internal sealed class OffscreenHost(NativeWindow window) : IGameHost
    {
        public Vector2i ClientSize => window.ClientSize;
        public Vector2i FramebufferSize => window.FramebufferSize;
        public VSyncMode VSync { get; set; } = VSyncMode.Off;
        public bool IsCursorInWindow => true;
        public bool CursorCaptured { get; set; }
        public string ClipboardString { get; set; } = "";
        public WindowState WindowState { get; set; } = WindowState.Normal;
        public string Title { get; set; } = "";
        public MouseCursor Cursor { get; set; } = MouseCursor.Default;
        public void Close() { }
    }

    [Fact]
    public void ProfileEditorFrameBreakdown()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var nws = new NativeWindowSettings
        {
            ClientSize = new Vector2i(1920, 1080),
            Title = "EditorPerfRepro",
            StartVisible = false
        };
        backend.ConfigureWindow(nws);
        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, logger);
        var host = new OffscreenHost(window);
        using var runtime = new GameRuntime(
            logger,
            [typeof(EditorScene).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
            device,
            host);
        runtime.Initialize();

        var editor = new EditorScene(runtime);
        runtime.SceneManager.LoadScene("editor", _ => editor);
        runtime.SceneManager.TransitionTo("editor");
        runtime.Update(0.016, default, default);

        var spawn = editor.ActiveLevel.Spawn.Position;
        output.WriteLine($"SpawnPosition = {spawn}, Target screenshot cursor = (-1070.4, 865.8), RtGi = {editor.Renderer.RtGiQuality}");

        // Access private _state and _editorCamera via reflection just for repro setup
        var stateField = typeof(EditorScene).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var state = (EditorState)stateField.GetValue(editor)!;
        var camField = typeof(EditorScene).GetField("_editorCamera", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var editorCam = (EditorCamera)camField.GetValue(editor)!;

        // Place camera looking at (-1070.4, 11.0, 865.8) from nearby elevated position, and test Sculpt tool + GPU timings overlay
        state.Tool.Value = EditorTool.Sculpt;
        state.ShowGpuTimings.Value = true;

        var targetXZ = new Vector2(-1070.4f, 865.8f);
        var targetH = editor.ActiveWorld.HeightAt(targetXZ.X, targetXZ.Y);
        output.WriteLine($"Height at (-1070.4, 865.8) = {targetH:F2}");

        var pointerCenter = new PointerInput(new Vector2(960f, 540f), Vector2.Zero, Vector2.Zero, 0, 0, 0);

        // Warmup 15 frames
        editorCam.Position = new Vector3(targetXZ.X, targetH + 8f, targetXZ.Y + 12f);
        editorCam.Pitch = MathHelper.DegreesToRadians(-22f);
        editorCam.Yaw = MathHelper.DegreesToRadians(-90f);
        for (var i = 0; i < 15; i++)
        {
            runtime.Update(0.016, pointerCenter, default);
            runtime.Render(0.016);
        }

        // Sweep 8 directions around targetXZ
        for (var dirIdx = 0; dirIdx < 8; dirIdx++)
        {
            var yawDeg = dirIdx * 45f;
            editorCam.Yaw = MathHelper.DegreesToRadians(yawDeg);
            editorCam.Pitch = MathHelper.DegreesToRadians(-18f);

            // Settle 3 frames
            for (var i = 0; i < 3; i++)
            {
                runtime.Update(0.016, pointerCenter, default);
                runtime.Render(0.016);
            }

            double sumMouse = 0, sumUpdate = 0, sumBegin = 0, sumOffscreen = 0, sumUiRender = 0, sumEnd = 0, sumTotal = 0;
            double sumGrassCpu = 0;
            const int N = 10;
            for (var f = 0; f < N; f++)
            {
                var tFrame = Stopwatch.GetTimestamp();

                var t0 = Stopwatch.GetTimestamp();
                editor.Mouse(pointerCenter, default);
                var t1 = Stopwatch.GetTimestamp();
                editor.Update(new UpdateArguments { Delta = 0.016 });
                var t2 = Stopwatch.GetTimestamp();
                var cmd = device.BeginFrame();
                var t3 = Stopwatch.GetTimestamp();
                editor.RenderOffscreen(new RenderArguments { Commands = cmd, Delta = 0.016 });
                var t4 = Stopwatch.GetTimestamp();
                cmd.BeginPass(new PassDescription(null, Vector4.Zero));
                editor.Render(new RenderArguments { Commands = cmd, Delta = 0.016 });
                cmd.EndPass();
                var t5 = Stopwatch.GetTimestamp();
                device.EndFrame();
                var t6 = Stopwatch.GetTimestamp();

                sumMouse += Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
                sumUpdate += Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
                sumBegin += Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds;
                sumOffscreen += Stopwatch.GetElapsedTime(t3, t4).TotalMilliseconds;
                sumUiRender += Stopwatch.GetElapsedTime(t4, t5).TotalMilliseconds;
                sumEnd += Stopwatch.GetElapsedTime(t5, t6).TotalMilliseconds;
                sumTotal += Stopwatch.GetElapsedTime(tFrame, t6).TotalMilliseconds;
                sumGrassCpu += editor.ActiveWorld.GpuGrass?.LastCpuPrepareMs ?? 0;
            }

            output.WriteLine(
                $"Yaw={yawDeg,3:F0}° | Total={sumTotal / N,6:F2}ms | Mouse={sumMouse / N,5:F2} | Upd={sumUpdate / N,5:F2} | Begin={sumBegin / N,5:F2} | Offscr={sumOffscreen / N,5:F2} (Grass={sumGrassCpu / N,4:F2}) | UI={sumUiRender / N,5:F2} | End={sumEnd / N,5:F2} | GPU={device.LastFrameGpuMs,5:F2}ms");
        }

        // Also test with ShowGpuTimings = false
        state.ShowGpuTimings.Value = false;
        for (var i = 0; i < 3; i++)
        {
            runtime.Update(0.016, pointerCenter, default);
            runtime.Render(0.016);
        }
        {
            double sumMouse = 0, sumUpdate = 0, sumBegin = 0, sumOffscreen = 0, sumUiRender = 0, sumEnd = 0, sumTotal = 0;
            const int N = 10;
            for (var f = 0; f < N; f++)
            {
                var tFrame = Stopwatch.GetTimestamp();
                var t0 = Stopwatch.GetTimestamp();
                editor.Mouse(pointerCenter, default);
                var t1 = Stopwatch.GetTimestamp();
                editor.Update(new UpdateArguments { Delta = 0.016 });
                var t2 = Stopwatch.GetTimestamp();
                var cmd = device.BeginFrame();
                var t3 = Stopwatch.GetTimestamp();
                editor.RenderOffscreen(new RenderArguments { Commands = cmd, Delta = 0.016 });
                var t4 = Stopwatch.GetTimestamp();
                cmd.BeginPass(new PassDescription(null, Vector4.Zero));
                editor.Render(new RenderArguments { Commands = cmd, Delta = 0.016 });
                cmd.EndPass();
                var t5 = Stopwatch.GetTimestamp();
                device.EndFrame();
                var t6 = Stopwatch.GetTimestamp();

                sumMouse += Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
                sumUpdate += Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
                sumBegin += Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds;
                sumOffscreen += Stopwatch.GetElapsedTime(t3, t4).TotalMilliseconds;
                sumUiRender += Stopwatch.GetElapsedTime(t4, t5).TotalMilliseconds;
                sumEnd += Stopwatch.GetElapsedTime(t5, t6).TotalMilliseconds;
                sumTotal += Stopwatch.GetElapsedTime(tFrame, t6).TotalMilliseconds;
            }
            output.WriteLine(
                $"NoProf | Total={sumTotal / N,6:F2}ms | Mouse={sumMouse / N,5:F2} | Upd={sumUpdate / N,5:F2} | Begin={sumBegin / N,5:F2} | Offscr={sumOffscreen / N,5:F2} | UI={sumUiRender / N,5:F2} | End={sumEnd / N,5:F2} | GPU={device.LastFrameGpuMs,5:F2}ms");
        }

        editor.Shutdown();
    }
}
