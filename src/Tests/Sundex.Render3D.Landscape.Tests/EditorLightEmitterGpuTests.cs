using System.Reflection;
using System.Text.Json;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;
using Sundex.Components;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Editor.Terrain;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class EditorLightEmitterGpuTests
{
    /// <summary>
    ///     A light emitter added to an object goes into its prefab, is placed and simulated with it, and one added to a
    ///     placed instance reaches the other instances when it's applied, and leaves them when that's undone.
    /// </summary>
    [Fact]
    public void LightEmitter_GoesIntoPrefabs_AndFollowsItsObject()
    {
        using var editor = new EditorFixture();
        var (state, live) = (editor.State, editor.Live);
        var crate = live.Objects[0];
        var unlit = live.Scene.Lights.Count;

        editor.Select(crate.Id);
        editor.Call("AddLightEmitter");
        editor.Frames(2);
        var emitter = live.Objects[1];
        Assert.Equal(crate.Id, emitter.Data.ParentId);
        Assert.Equal("sundex.light_emitter", Assert.Single(emitter.Data.Components).Type);
        Assert.Equal(6f + crate.Asset!.BoundsMax.Y, emitter.Data.Position.Y, 1e-3f);
        Assert.Equal(unlit + 1, live.Scene.Lights.Count);
        Assert.True(Assert.Single(state.OutlinerRows.Peek, r => r.Id == emitter.Id).IsLight);

        // One more while the light is selected goes beside it, not under it.
        editor.Call("AddLightEmitter");
        Assert.Equal(crate.Id, live.Objects[2].Data.ParentId);
        state.OnUndo!();
        Assert.Equal(2, live.Objects.Count);

        // The prefab has both, and lands with the crate at the cursor.
        editor.Select(crate.Id);
        editor.Call("CreatePrefabFromSelection", "Lit crate", editor.Call("TransformSet"), new List<LevelLight>(), new List<LevelVolume>());
        var path = state.ActivePlacePrefab.Peek;
        Assert.Equal(2, live.LoadPrefab(path).Objects.Count);
        editor.Call("PlacePrefabAt", path, new Vector3(20f, 3f, -8f));
        editor.Frames(2);
        Assert.Equal(4, live.Objects.Count);
        var placed = live.Objects[2];
        var placedLight = live.Objects[3];
        var offset = emitter.Data.Position - crate.Data.Position;
        Assert.Equal(new Vector3(20f, 3f, -8f), placed.Data.Position);
        Assert.Equal(placed.Id, placedLight.Data.ParentId);
        Assert.True((placedLight.Data.Position - placed.Data.Position - offset).Length < 1e-3f);
        Assert.Equal(unlit + 2, live.Scene.Lights.Count);
        Assert.Equal(placed.Id, Assert.Single(state.OutlinerRows.Peek, r => r.Selected).Id);

        // The lights fall with their crates.
        editor.Call("Simulate", true);
        editor.Frames(180);
        foreach (var (body, light) in new[] { (crate, emitter), (placed, placedLight) })
        {
            Assert.True(body.WorldMatrix.M42 < 1f, $"The crate didn't fall: {body.Data.Position} is at {body.WorldMatrix.Row3.Xyz}, simulating {state.Simulating.Peek}.");
            var expected = Vector3.TransformPosition(offset, body.WorldMatrix);
            Assert.True((light.WorldMatrix.Row3.Xyz - expected).Length < 1e-2f);
        }
        editor.Call("Simulate", false);
        editor.Frames(2);

        // A second light on the placed crate, after moving it as a whole, reaches the first one.
        var moved = new Vector3(5f, 0f, 2f);
        foreach (var member in new[] { placed, placedLight })
        {
            live.UpdateObject(member.Data with { Position = member.Data.Position + moved });
            live.LoadPrefab(path).RecordObjectOverride(live.Level.PrefabInstances[1], member.Data);
        }
        editor.Select(placed.Id);
        editor.Call("AddLightEmitter");
        editor.Select(placed.Id);
        state.OnApplyPrefabOverrides!();
        editor.Frames(2);
        Assert.Equal(6, live.Objects.Count);
        Assert.Equal(unlit + 4, live.Scene.Lights.Count);
        Assert.True((live.FindObject(placed.Id)!.Data.Position - new Vector3(25f, 3f, -6f)).Length < 1e-3f);
        Assert.True((live.FindObject(crate.Id)!.Data.Position - new Vector3(0f, 6f, -8f)).Length < 1e-3f);
        Assert.Equal(2, live.Level.Objects.Count(o => o.ParentId == crate.Id));
        Assert.Equal(2, live.Level.Objects.Count(o => o.ParentId == placed.Id));

        state.OnUndo!();
        editor.Frames(2);
        Assert.Equal(5, live.Objects.Count);
        Assert.Single(live.Level.Objects, o => o.ParentId == crate.Id);
        Assert.Equal(2, live.LoadPrefab(path).Objects.Count);
        state.OnRedo!();
        Assert.Equal(6, live.Objects.Count);
        Assert.Equal(3, live.LoadPrefab(path).Objects.Count);

        // Ungrouping is for groups: it leaves a light alone.
        editor.Select(emitter.Id);
        state.OnUngroup!();
        Assert.NotNull(live.FindObject(emitter.Id));
    }

    [Fact]
    public void LightEmitters_AreLit_InTheLevelTheEditorStartsOn()
    {
        using var editor = new EditorFixture(openOnLevel: true);
        Assert.Equal(1, editor.Live.Scene.Lights.Count);
    }

    /// <summary>
    ///     A prefab with a light, scattered along a spline by the panel's button, stands at the panel's offset, follows
    ///     the spline and the ground under it, and goes with it. Each step undoes and redoes whole.
    /// </summary>
    [Fact]
    public void Prefabs_ScatteredAlongASpline_FollowIt()
    {
        using var editor = new EditorFixture();
        var (state, live) = (editor.State, editor.Live);
        var level = live.Level;
        var crate = live.Objects[0];
        editor.Select(crate.Id);
        editor.Call("AddLightEmitter");
        editor.Select(crate.Id);
        editor.Call("CreatePrefabFromSelection", "Lamp", editor.Call("TransformSet"), new List<LevelLight>(), new List<LevelVolume>());
        editor.Frames(2);
        var unlit = live.Scene.Lights.Count;

        state.OnNewSpline!();
        void Reshape(params Vector3[] points)
        {
            var before = level.Splines[0];
            editor.Call("CommitSplineEdit", before, before with { Points = [.. points.Select(p => new LevelSplinePoint(p))] }, null);
        }
        Reshape(new Vector3(0f, 0f, 10f), new Vector3(40f, 0f, 10f));
        state.ActiveSplineScatterSpacing.Value = 10.0;
        state.ActiveSplineScatterOffsetX.Value = 3.0;
        state.ActiveSplineScatterOffsetY.Value = 0.25;
        state.ActiveSplineScatterOffsetZ.Value = 1.0;
        state.OnSplinePropertiesChanged!();
        state.OnScatterSpline!();
        editor.Frames(2);

        // Looking along +X, right is +Z. The level's own crate keeps its place.
        List<LevelPrefabInstance> Row() => level.PrefabInstances.FindAll(p => p.SplineLink is not null);
        LevelObject Crate(LevelPrefabInstance lamp) => level.Objects.Find(o => o.PrefabInstanceId == lamp.Id && o.Mesh.Length > 0)!;
        Assert.Equal(5, Row().Count);
        Assert.Equal(new Vector3(0f, 6f, -8f), crate.Data.Position);
        for (var i = 0; i < 5; i++)
            Assert.True((Crate(Row()[i]).Position - new Vector3(i * 10f + 1f, 0.25f, 13f)).Length < 1e-2f, $"{Crate(Row()[i]).Position}");
        Assert.Equal(unlit + 5, live.Scene.Lights.Count);
        Assert.Equal(12, level.Objects.Count);

        state.OnUndo!();
        Assert.Empty(Row());
        Assert.Equal(2, level.Objects.Count);
        state.OnRedo!();
        Assert.Equal(5, Row().Count);
        Assert.Equal(12, level.Objects.Count);

        // Shorter and somewhere else, then undone.
        var order = level.Objects.ConvertAll(o => o.Id);
        Reshape(new Vector3(0f, 0f, 30f), new Vector3(20f, 0f, 30f));
        Assert.Equal(3, Row().Count);
        Assert.Equal(33f, Crate(Row()[0]).Position.Z, 1e-2f);
        state.OnUndo!();
        Assert.Equal(5, Row().Count);
        Assert.Equal(order, level.Objects.ConvertAll(o => o.Id));
        Assert.Equal(13f, Crate(Row()[4]).Position.Z, 1e-2f);

        // Stamped onto raised ground, the lamps stand on it.
        Reshape(new Vector3(0f, 4f, 10f), new Vector3(40f, 4f, 10f));
        state.ActiveSplineWidth.Value = 12.0;
        state.OnSplinePropertiesChanged!();
        state.OnStampSpline!();
        editor.Frames(2);
        Assert.All(Row().Skip(1).SkipLast(1), lamp => Assert.Equal(4.25f, Crate(lamp).Position.Y, 0.05f));

        // Sculpting the road up at its first point lifts the lamps dab by dab, in one step with the sculpting.
        var brush = (TerrainBrush)editor.Field("_brush");
        var originals = (Dictionary<Guid, LevelSpline>)editor.Field("_sculptSplineOriginals");
        var lampId = Row()[0].Id;
        LevelObject First() => Crate(level.FindPrefabInstance(lampId)!);
        var low = First().Position.Y;
        var at = new Vector2(0f, 10f);
        brush.BeginStroke("Sculpt", low);
        for (var dab = 0; dab < 5; dab++)
        {
            var touched = SplineLayers.SculptUnderStamps(brush, live.World, level, at - new Vector2(10f), at + new Vector2(10f),
                () => brush.ApplySculpt(live.World, level, at, 10f, 4f, SculptMode.Raise, 0.2f, new BrushOptions()), originals);
            brush.FlushFrame(level);
            editor.Call("SyncSculptedSplinesLive", touched);
        }
        editor.Call("CommitBrushStroke");
        Assert.True(First().Position.Y > low + 0.5f, $"The lamp rose from {low} to {First().Position.Y}.");
        Assert.Equal(live.World.HeightAt(First().Position.X, First().Position.Z) + 0.25f, First().Position.Y, 1e-2f);
        state.OnUndo!();
        Assert.Equal(low, First().Position.Y, 1e-3f);

        // A duplicate is a lamp of its own that stays put.
        editor.Select(Crate(Row()[1]).Id);
        Assert.Contains("follows", state.SelectedPrefabInfo.Peek);
        editor.Call("DuplicateSelection");
        var copy = live.FindObject(state.OutlinerRows.Peek.Single(r => r.Selected).Id)!;
        Assert.Equal(5, Row().Count);
        Assert.DoesNotContain(Row(), p => p.Id == copy.Data.PrefabInstanceId);
        Assert.NotNull(level.FindPrefabInstance(copy.Data.PrefabInstanceId!.Value));
        var place = copy.Data.Position;
        Reshape(new Vector3(0f, 4f, 50f), new Vector3(40f, 4f, 50f));
        Assert.Equal(place, live.FindObject(copy.Id)!.Data.Position);

        // Deleting the spline takes its lamps, and undoing brings both back.
        var count = level.Objects.Count;
        state.OnDeleteSpline!();
        Assert.Empty(Row());
        Assert.Equal(count - 10, level.Objects.Count);
        state.OnUndo!();
        Assert.Equal(5, Row().Count);
        Assert.Equal(count, level.Objects.Count);
        editor.Frames(2);
    }

    /// <summary>The editor in a hidden window, on a flat level with one crate that can fall.</summary>
    private sealed class EditorFixture : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("sundex-emitter-").FullName;
        private readonly NativeWindow _window;
        private readonly IGraphicsDevice _device;
        private readonly GameRuntime _runtime;
        private readonly EditorScene _editor;

        /// <param name="openOnLevel">Starts the editor on the level, with its crate lit, instead of switching to it.</param>
        public EditorFixture(bool openOnLevel = false)
        {
            Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(1080, 720), StartVisible = false };
            backend.ConfigureWindow(settings);
            _window = new NativeWindow(settings);
            _device = backend.CreateDevice(_window, logger);
            _runtime = new GameRuntime(logger,
                [typeof(EditorScene).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
                _device, new EditorCpuPerfReproTests.OffscreenHost(_window));
            _runtime.Initialize();
            var glb = Path.Combine(_dir, "box.glb");
            TestModels.WriteBoxGlb(glb);
            var mesh = Path.GetRelativePath(_dir, SceneCooker.CookModel(glb, Path.Combine(_dir, LevelFile.AssetsDirName)));
            var level = new Level { Generator = LevelGenerator.Flat };
            level.Objects.Add(new LevelObject
            {
                Name = "crate", Mesh = mesh, Position = new Vector3(0f, 6f, -8f), Static = false, Collider = ColliderMode.Convex,
                Components = openOnLevel ? [new LevelComponentData("sundex.light_emitter", JsonSerializer.SerializeToElement(new { radius = 9 }))] : []
            });
            LevelFile.Save(level, _dir);
            _editor = new EditorScene(_runtime, openOnLevel ? _dir : null);
            _runtime.SceneManager.LoadScene("editor", _ => _editor);
            _runtime.SceneManager.TransitionTo("editor");
            Frames(2);
            if (openOnLevel) return;
            _editor.SwitchLevel(LevelFile.Load(_dir));
            Frames(2);
        }

        public EditorState State => (EditorState)Field("_state");

        public LevelRuntime Live => _editor.LevelRuntime;

        public object Field(string name) =>
            typeof(EditorScene).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_editor)!;

        public void Frames(int count)
        {
            for (var i = 0; i < count; i++)
            {
                _runtime.Update(1.0 / 60.0, default, default);
                if (i == count - 1) _runtime.Render(1.0 / 60.0);
            }
        }

        public object? Call(string name, params object?[] arguments) =>
            typeof(EditorScene).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_editor, arguments);

        public void Select(Guid id) => Call("SetSelection", new[] { id }, true);

        public void Dispose()
        {
            _editor.Shutdown();
            _runtime.Dispose();
            _device.Dispose();
            _window.Dispose();
            Directory.Delete(_dir, true);
        }
    }
}
