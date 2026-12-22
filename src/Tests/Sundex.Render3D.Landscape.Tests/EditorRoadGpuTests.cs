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
public sealed class EditorRoadGpuTests
{
    /// <summary>
    ///     Paving a spline grades the ground for it in the same undo step, a click places a pothole, and both the player and
    ///     loose objects feel it.
    /// </summary>
    [Fact]
    public void PavedRoads_AreAuthoredWithPotholes_ThatWalkingAndSimulatingFeel()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        var dir = Directory.CreateTempSubdirectory("sundex-road-editor-").FullName;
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
            void Set(string name, object value) => typeof(EditorScene).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(editor, value);

            void Press(Keys key) => editor.KeyDown(new KeyboardKeyEventArgs(key, 0, 0, false));

            Frames(2);
            var glb = Path.Combine(dir, "box.glb");
            TestModels.WriteBoxGlb(glb);
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(glb, Path.Combine(dir, LevelFile.AssetsDirName)));
            var level = new Level { Generator = LevelGenerator.Flat };
            level.Splines.Add(new LevelSpline
            {
                Name = "Street", Points = [new LevelSplinePoint(new Vector3(-20f, 5f, 0f)), new LevelSplinePoint(new Vector3(20f, 5f, 0f))]
            });
            level.Objects.Add(new LevelObject
            {
                Name = "crate", Mesh = mesh, Position = new Vector3(4f, 6f, 1.5f), Scale = new Vector3(0.3f), Static = false, Collider = ColliderMode.Convex
            });
            LevelFile.Save(level, dir);
            editor.SwitchLevel(LevelFile.Load(dir));
            Frames(2);
            var state = Private<EditorState>("_state");
            var undo = Private<UndoStack>("_undo");
            var world = editor.LevelRuntime.World;
            var active = editor.LevelRuntime.Level;
            state.OnSelectSpline!(active.Splines[0].Id);
            state.RightTab.Value = "spline";
            Frames(2);

            state.OnPaveSpline!("street");
            Frames(3);
            Assert.NotNull(active.Splines[0].Stamp);
            Assert.Equal(5.03f, world.HeightAt(4f, 3.499f), 0.02f);
            Assert.Equal(5.19f, world.HeightAt(4f, 5f), 0.02f);
            var paved = active.Splines[0];
            undo.EndGesture();
            state.OnEditRoad!(r => r with { Stretches = [new RoadStretch(2f, 8f, 0f, null)] });
            Frames(3);
            Assert.Null(active.Splines[0].Road!.Stretches[0].RightSidewalk); // showing it in the inspector changed nothing
            undo.Undo();
            Assert.Equal(paved.Road, active.Splines[0].Road);
            undo.Undo();
            Assert.Null(active.Splines[0].Road);
            Assert.Null(active.Splines[0].Stamp);
            undo.Redo();
            undo.EndGesture();
            Frames(2);

            // Right of the road is towards +Z.
            state.OnPlaceRoadDetail!(RoadDetailKind.Pothole);
            Set("_cursorHit", new Vector3(4f, 5.05f, 1.5f));
            Set("_hasCursorHit", true);
            Assert.True((bool)typeof(EditorScene).GetMethod("HandleRoadPress", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(editor, [])!);
            state.OnEditRoadDetail!(d => d with { Size = 0.8f, Depth = 0.15f });
            Frames(3);
            var hole = Assert.Single(active.Splines[0].Road!.Details);
            Assert.Equal((24f, 1.5f), (MathF.Round(hole.Along, 1), MathF.Round(hole.Side, 1)));
            Assert.Equal(hole, state.SelectedRoadDetail.Peek);
            var whole = world.HeightAt(4f, -1.5f);
            Assert.Equal(whole - 0.15f, world.HeightAt(4f, 1.5f), 0.005f);

            Press(Keys.P);
            Frames(180);
            var crate = editor.LevelRuntime.Objects[0].WorldMatrix;
            Assert.True(MathF.Abs(crate.M42 - (whole - 0.15f)) < 0.03f, $"The crate lies at {crate}, not on the hole's floor at {whole - 0.15f}.");
            Press(Keys.P);

            // Away from the crate, which falls when the player walks too.
            state.OnEditRoadDetail!(d => d with { Along = 14f });
            Assert.Equal(whole - 0.15f, Stand(-6f, 1.5f), 0.05f);
            Assert.Equal(whole, Stand(-6f, -1.5f), 0.03f);

            // Gone with the pothole, as the collision follows every edit.
            state.OnDeleteRoadDetail!();
            Assert.Equal(whole, Stand(-6f, 1.5f), 0.03f);

            state.OnEditRoad!(r => r with { Wear = 1f });
            state.OnScatterRoadWear!();
            var scattered = active.Splines[0].Road!.Details;
            Assert.True(scattered.Count > 5);
            state.OnScatterRoadWear!();
            Assert.Equal(scattered, active.Splines[0].Road!.Details);

            float Stand(float x, float z)
            {
                Private<EditorCamera>("_editorCamera").Position = new Vector3(x, 8f, z);
                Press(Keys.Tab);
                Frames(60);
                var feet = Private<WalkPreview>("_walk").Feet.Y;
                Press(Keys.Tab);
                Frames(2);
                return feet;
            }
        }
        finally
        {
            editor.Shutdown();
            Directory.Delete(dir, true);
        }
    }
}
