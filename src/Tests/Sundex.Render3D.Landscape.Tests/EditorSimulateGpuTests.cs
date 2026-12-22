using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;
using Sundex.Components;
using Sundex.Components.Panels;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class EditorSimulateGpuTests
{
    /// <summary>
    ///     The Simulate button lets objects fall with the camera free, walking in between leaves them where they are,
    ///     and stopping or switching level puts them back. The level itself never changes.
    /// </summary>
    [Fact]
    public void Simulate_MovesObjects_WithTheCameraFree_AndPutsThemBack()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        var dir = Directory.CreateTempSubdirectory("sundex-simulate-").FullName;
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(1080, 720), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        var host = new EditorCpuPerfReproTests.OffscreenHost(window);
        using var runtime = new GameRuntime(logger,
            [typeof(EditorScene).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
            device, host);
        runtime.Initialize();
        var editor = new EditorScene(runtime);
        runtime.SceneManager.LoadScene("editor", _ => editor);
        runtime.SceneManager.TransitionTo("editor");
        try
        {
            void Frames(int count, PointerInput pointer = default)
            {
                for (var i = 0; i < count; i++)
                {
                    runtime.Update(1.0 / 60.0, pointer, default);
                    if (i == count - 1) runtime.Render(1.0 / 60.0);
                }
            }

            T Private<T>(string name) => (T)(typeof(EditorScene).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(editor)!);
            bool HasGizmo() => (bool)typeof(EditorScene).GetProperty("GizmoVisible", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(editor)!;

            void Press(Keys key) => editor.KeyDown(new KeyboardKeyEventArgs(key, 0, 0, false));

            Frames(2);
            var glb = Path.Combine(dir, "box.glb");
            TestModels.WriteBoxGlb(glb);
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(glb, Path.Combine(dir, LevelFile.AssetsDirName)));
            var level = new Level { Generator = LevelGenerator.Flat };
            level.Objects.Add(new LevelObject
            {
                Name = "crate", Mesh = mesh, Position = new Vector3(0f, 6f, -8f), Static = false, Collider = ColliderMode.Convex
            });
            LevelFile.Save(level, dir);
            editor.SwitchLevel(LevelFile.Load(dir));
            Frames(2);

            var state = Private<EditorState>("_state");
            var camera = Private<EditorCamera>("_editorCamera");
            var crate = editor.LevelRuntime.Objects[0];
            var placed = crate.WorldMatrix;
            state.OnOutlinerClick!(crate.Id);
            Frames(60);
            Assert.Equal(placed, crate.WorldMatrix);
            Assert.True(HasGizmo());

            // The button itself, with the pointer.
            var button = EditorLayoutTests.Find(Private<Panel>("_overlay"), "simulate")!;
            var at = new Vector2(button.Computed.AbsoluteX + button.Computed.Width / 2f, button.Computed.AbsoluteY + button.Computed.Height / 2f);
            var left = PointerInput.Bit(MouseButton.Left);
            Frames(1, new PointerInput(at, default, default, 0, 0));
            Frames(1, new PointerInput(at, default, default, left, 0));
            Frames(1, new PointerInput(at, default, default, 0, left));
            Assert.True(state.Simulating.Peek, "The button didn't start it.");
            Assert.False(state.Walking.Peek);
            Assert.False(host.CursorCaptured);

            var eye = camera.Position;
            Frames(180);
            Assert.Equal(0f, crate.WorldMatrix.M42, 0.05f);
            Assert.Equal(6f, crate.Data.Position.Y);
            Assert.Equal(eye, camera.Position);
            Assert.False(HasGizmo());

            Press(Keys.Tab);
            Frames(10);
            Assert.True(state.Walking.Peek);

            var lights = editor.LevelRuntime.Scene.Lights;
            Assert.Equal(0, lights.Count);
            Press(Keys.F);
            Frames(2);
            Assert.Equal(1, lights.Count);
            Assert.InRange((lights.Bounds[0].Xyz - Private<PerspectiveCamera>("_camera").Position).Length, 0.1f, 0.5f);
            Press(Keys.F);
            Assert.Equal(0, lights.Count);
            Press(Keys.F);
            Press(Keys.Tab);
            Assert.Equal(0, lights.Count);
            Frames(10);
            Assert.True(state.Simulating.Peek);
            Assert.Equal(0f, crate.WorldMatrix.M42, 0.05f);

            Press(Keys.P);
            Frames(60);
            Assert.False(state.Simulating.Peek);
            Assert.Equal(placed, crate.WorldMatrix);
            Assert.True(HasGizmo());

            Press(Keys.P);
            Frames(5);
            Assert.True(state.Simulating.Peek);
            editor.SwitchLevel(LevelFile.Load(dir));
            Frames(60);
            Assert.False(state.Simulating.Peek);
            Assert.Equal(6f, editor.LevelRuntime.Objects[0].WorldMatrix.M42);
        }
        finally
        {
            editor.Shutdown();
            Directory.Delete(dir, true);
        }
    }
}
