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
using Sundex.Editor.Terrain;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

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

            // Lanes, a junction and a split, each undone in one step.
            undo.EndGesture();
            level = new Level { Generator = LevelGenerator.Flat };
            RoadLane[] two = RoadLanes.Even(2), four = RoadLanes.Even(4);
            level.Splines.Add(Street("Main", new Vector3(-90f, 5f, 0f), new Vector3(0f, 5f, 0f), new Vector3(90f, 5f, 0f)));
            level.Splines.Add(Street("Side", new Vector3(-40f, 5f, 0f), new Vector3(-40f, 5f, 80f)));
            LevelFile.Save(level, dir);
            editor.SwitchLevel(LevelFile.Load(dir));
            Frames(2);
            active = editor.LevelRuntime.Level;
            world = editor.LevelRuntime.World;
            var main = active.Splines[0].Id;
            foreach (var spline in active.Splines.ToArray())
            {
                state.OnSelectSpline!(spline.Id);
                state.OnPaveSpline!("country");
                undo.EndGesture();
            }
            state.OnSelectSpline!(main);
            Frames(3);
            Assert.Equal(two.Select(l => l.Direction), state.Lanes.Peek.Select(l => l.Direction));

            LookAt(-40f, 0f);
            state.EditsJunctions.Value = true;
            ClickAt(-40f, 0f);
            Frames(2);
            Assert.True(state.HasJunction.Peek);
            Assert.Equal(3, state.JunctionArms.Peek.Count);
            state.OnEditJunction!(j => j with { Control = JunctionControl.Signals });
            var west = state.JunctionArms.Peek.Single(a => a.Direction == "W");
            Assert.Equal(RoadTurns.Through | RoadTurns.Right, west.There);
            state.OnToggleTurn!(west.Index, RoadTurns.Right);
            Frames(2);
            Assert.Equal(RoadTurns.Through, state.JunctionArms.Peek.Single(a => a.Direction == "W").Allowed);
            state.OnToggleCrosswalk!(west.Index);
            Assert.Equal(RoadDetailKind.Crosswalk, Assert.Single(active.FindSpline(main)!.Road!.Details).Kind);
            Assert.True(state.JunctionArms.Peek.Single(a => a.Direction == "W").HasCrosswalk);
            undo.Undo();
            Assert.Empty(active.FindSpline(main)!.Road!.Details);
            undo.Undo();
            Assert.Empty(Assert.Single(active.Junctions).Bans);
            undo.Redo();

            // Drag from the lane that comes from the west to the one that leaves south again.
            var junction = Private<RoadJunction>("_junction");
            var into = junction.Arms[west.Index].In[0];
            var south = junction.Arms.Single(a => a.SplineId != main).Out[0];
            Cursor(EndOf(into.Ref, true).Mark);
            Call("HandleJunctionPress");
            Assert.Equal("Lane 1 of Main", state.LaneEndName.Peek);
            Cursor(EndOf(south.Ref, false).Mark);
            Call("ReleaseLane");
            Frames(2);
            Assert.Contains(Assert.Single(active.Junctions).Routes, r => r.From == into.Ref && r.To.Contains(south.Ref));
            Assert.Contains(state.LaneLinks.Peek, l => l.Name == "Lane 1 of Side");
            Assert.True(state.HasLaneEnd.Peek && state.LaneEndIsChosen.Peek);
            state.OnCloseLane!();
            Frames(2);
            Assert.Empty(state.LaneLinks.Peek);
            Press(Keys.Delete);
            Frames(20);
            Assert.False(state.LaneEndIsChosen.Peek);
            Assert.NotEmpty(state.LaneLinks.Peek);
            undo.Undo();
            undo.Undo();
            Press(Keys.Escape);
            Assert.False(state.HasLaneEnd.Peek);
            Assert.True(state.HasJunction.Peek);
            Press(Keys.Escape);
            Assert.False(state.HasJunction.Peek);

            // A lane to the left of it takes the way along, and the junction stays the one that was chosen for.
            state.EditsJunctions.Value = false;
            state.SelectedLane.Value = 0;
            state.OnAddLane!();
            Assert.Equal((1, 3), (state.SelectedLane.Peek, active.FindSpline(main)!.Road!.Lanes.Count));
            Assert.Equal(9.75f, active.FindSpline(main)!.Width, 0.01f);
            Assert.Equal(into.Ref.Lane + 1, active.Junctions[0].Routes[0].From.Lane);
            for (var width = 3.3f; width < 5f; width += 0.1f) state.OnEditLane!(l => l with { Width = width });
            undo.EndGesture();
            undo.Undo();
            Assert.Equal(2, active.FindSpline(main)!.Road!.Lanes.Count);
            Assert.Equal(into.Ref, active.Junctions[0].Routes[0].From);

            ClickAt(-60f, 2f);
            Assert.Equal(1, state.SelectedLane.Peek);
            Set("_selectedSplinePoint", 1);
            state.OnSplitRoad!();
            Frames(2);
            Assert.Equal(3, active.Splines.Count);
            state.OnLaneLayoutMenu!(this); // not an element: nothing opens
            var second = active.Splines.Single(s => s.Name == "Main" && s.Id != main);
            Assert.Equal(second.Id, state.Lanes.Peek.Count == 2 ? Private<Guid?>("_activeSplineId") : null);
            Assert.NotNull(second.Stamp);
            Assert.Equal(world.HeightAt(-10f, 1f), world.HeightAt(10f, 1f), 0.01f);
            typeof(EditorScene).GetMethod("EditLanes", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(editor, [(Func<RoadLane[], RoadLane[]>)(_ => four), null, null]);
            Frames(3);
            Assert.Equal((2, 4), (active.FindSpline(main)!.Road!.Lanes.Count, active.FindSpline(second.Id)!.Road!.Lanes.Count));
            undo.Undo();
            undo.Undo();
            Assert.Equal(2, active.Splines.Count);
            Frames(1);
            Assert.Equal(180f, world.Roads.Roads.Single(r => r.Spline.Id == main).Path.Length, 0.5f);

            // A motorway in two pieces, and a ramp drawn onto its right lane.
            undo.EndGesture();
            level = new Level { Generator = LevelGenerator.Flat };
            foreach (var (name, from, to) in ((string, float, float)[])[("Motorway", -90f, 0f), ("Motorway", 0f, 90f)])
                level.Splines.Add(Street(name, new Vector3(from, 5f, 0f), new Vector3(to, 5f, 0f)) with
                {
                    Width = 6.5f, BlendWidth = 4f, Road = RoadProfile.Country with { Lanes = RoadLanes.Even(2, oneWay: true) }
                });
            level.Splines.Add(Street("Ramp", new Vector3(80f, 5f, 40f), new Vector3(40f, 5f, 12f)) with
            {
                Width = 3.25f, BlendWidth = 4f, Road = RoadProfile.Country with { Lanes = RoadLanes.Even(1, oneWay: true) }
            });
            LevelFile.Save(level, dir);
            editor.SwitchLevel(LevelFile.Load(dir));
            Frames(2);
            active = editor.LevelRuntime.Level;
            var (motorway, ramp) = (active.Splines[1].Id, active.Splines[2].Id);
            state.OnSelectSpline!(ramp);
            Set("_selectedSplinePoint", 1);
            ClickAt(10f, 1.2f);
            Frames(2);
            Assert.Equal(new LanePlace(motorway, 1), active.FindSpline(ramp)!.Road!.FinishOn);
            Assert.Equal((3, 1, 2), (active.FindSpline(ramp)!.Points.Count, state.EndLane.Peek, state.EndRoadLanes.Peek.Count));
            Assert.Equal(1.625f, active.FindSpline(ramp)!.Points[2].Position.Z, 0.02f);
            undo.EndGesture();
            state.OnTakeLane!(0);
            Assert.Equal((0, -1.625f), (state.EndLane.Peek, MathF.Round(active.FindSpline(ramp)!.Points[2].Position.Z, 3)));
            state.OnTakeLane!(null);
            Assert.Equal((-1, 2), (state.EndLane.Peek, state.EndRoadLanes.Peek.Count));
            state.OnTakeLane!(1);
            undo.EndGesture();

            // Both pieces get one, and the ramp doesn't.
            state.OnSelectSpline!(motorway);
            state.OnToggleEmergencyLanes!();
            Frames(2);
            foreach (var piece in active.Splines.Take(2))
                Assert.Equal((RoadLaneKind.Emergency, 1.25f, 9f), (piece.Road!.Lanes[^1].Kind, piece.Road.Offset, piece.Width));
            Assert.Null(active.FindSpline(ramp)!.Road!.Lanes.Cast<RoadLane?>().FirstOrDefault(l => l!.Value.Kind == RoadLaneKind.Emergency));
            undo.Undo();
            Assert.All(active.Splines.Take(2), p => Assert.Equal((2, 0f), (p.Road!.Lanes.Count, p.Road.Offset)));
            undo.Redo();
            state.OnToggleEmergencyLanes!();
            Assert.All(active.Splines.Take(2), p => Assert.Equal((2, 0f, 6.5f), (p.Road!.Lanes.Count, p.Road.Offset, p.Width)));
            Assert.Equal(new LanePlace(motorway, 1), active.FindSpline(ramp)!.Road!.FinishOn);

            // A motorway of three lanes that goes on with two, and an exit that nothing leads to yet.
            undo.EndGesture();
            level = new Level { Generator = LevelGenerator.Flat };
            foreach (var (name, lanes, from, to) in ((string, int, Vector3, Vector3)[])
                     [("Struma", 3, new(-150f, 5f, 0f), new(0f, 5f, 0f)), ("Struma", 2, new(0f, 5f, -1.625f), new(150f, 5f, -1.625f)), ("Exit 12", 2, new(50f, 5f, 14f), new(150f, 5f, 55f))])
                level.Splines.Add(Street(name, from, to) with
                {
                    Width = 3.25f * lanes, BlendWidth = 4f, Road = RoadProfile.Country with { Lanes = RoadLanes.Even(lanes, oneWay: true) }
                });
            foreach (var spline in level.Splines.ToArray()) SplineLayers.Change(level, spline, spline, SplineStampPlace.Top, []);
            LevelFile.Save(level, dir);
            editor.SwitchLevel(LevelFile.Load(dir));
            Frames(2);
            active = editor.LevelRuntime.Level;
            var (struma, exit) = (active.Splines[0].Id, active.Splines[2].Id);
            state.EditsJunctions.Value = true;
            LookAt(20f, 5f);
            var third = new LaneRef(struma, 2, true);
            Click(EndOf(third, true).Mark);
            Assert.Equal("Lane 3 of Struma", state.LaneEndName.Peek);
            Cursor(EndOf(new LaneRef(exit, 0, true), false).Mark);
            Call("HoverLanes");
            Assert.Matches(@"^Click to build \d+ m of road to Lane 1 of Exit 12$", Private<string>("_laneHint"));
            Click(EndOf(new LaneRef(exit, 0, true), false).Mark);
            Assert.Equal(4, active.Splines.Count);
            var connector = active.Splines[3];
            Assert.Equal((new LanePlace(struma, 2), new LanePlace(exit, 0), 1), (connector.Road!.StartOn, connector.Road.FinishOn, connector.Road.Lanes.Count));
            Assert.NotNull(connector.Stamp);
            Assert.True(EndOf(third, true).IsLed);
            Assert.Contains("Lane 1 of Exit 12", state.LaneLinks.Peek.Select(l => l.Name));
            // The exit's other lane is only reached by changing over.
            Press(Keys.Escape);
            Click(EndOf(new LaneRef(exit, 1, true), false).Mark);
            Assert.Equal("Reached from the lane beside it. Click one of the pink places to lead another lane here.", state.LaneEndHint.Peek);
            undo.Undo();
            Frames(20);
            Assert.Equal(3, active.Splines.Count);
            Assert.Empty(active.Junctions);
            Assert.False(EndOf(new LaneRef(exit, 0, true), false).IsLed);
            undo.Redo();
            Frames(20);
            Assert.Equal(4, active.Splines.Count);
            Assert.True(EndOf(new LaneRef(exit, 0, true), false).IsLed);
            Press(Keys.Escape);

            // A click on what it leads to takes the road away again.
            Click(EndOf(third, true).Mark);
            Click(EndOf(new LaneRef(exit, 0, true), false).Mark);
            Assert.Equal(3, active.Splines.Count);
            Assert.DoesNotContain(state.LaneLinks.Peek, l => l.Name.EndsWith("Exit 12"));
            // One along the way takes a lane as well.
            Click(new Vector2(110f, 38.6f));
            Assert.Equal(exit, active.Splines[3].Road!.FinishOn!.Value.Road);
            Assert.Contains(state.LaneLinks.Peek, l => l.Name.EndsWith("Exit 12"));
            Press(Keys.Escape);

            // Two ends of a highway and two of a village road around an empty place. A lane led across it makes a junction of all.
            undo.EndGesture();
            level = new Level { Generator = LevelGenerator.Flat };
            foreach (var (name, lanes, from, to) in ((string, int, Vector3, Vector3)[])
                     [("South", 4, new(0f, 5f, 150f), new(0f, 5f, 22f)), ("North", 4, new(0f, 5f, -20f), new(0f, 5f, -150f)), ("West", 2, new(-90f, 5f, 20f), new(-20f, 5f, 4f)), ("East", 2, new(90f, 5f, -20f), new(18f, 5f, -4f))])
                level.Splines.Add(Street(name, from, to) with { Width = 3.25f * lanes, BlendWidth = 4f, Road = RoadProfile.Country with { Lanes = RoadLanes.Even(lanes) } });
            foreach (var spline in level.Splines.ToArray()) SplineLayers.Change(level, spline, spline, SplineStampPlace.Top, []);
            LevelFile.Save(level, dir);
            editor.SwitchLevel(LevelFile.Load(dir));
            Frames(2);
            active = editor.LevelRuntime.Level;
            var (southern, western) = (active.Splines[0].Id, active.Splines[2].Id);
            LookAt(0f, 0f);
            Click(EndOf(new LaneRef(southern, 2, true), true).Mark);
            var toTheLeft = new LaneRef(western, 0, false);
            Cursor(EndOf(toTheLeft, false).Mark);
            Call("HoverLanes");
            Assert.Equal("Click to make a junction of 4 roads", Private<string>("_laneHint"));
            Click(EndOf(toTheLeft, false).Mark);
            Assert.Equal(4, active.Splines.Count);
            Assert.Contains("Lane 1 of West", state.LaneLinks.Peek.Select(l => l.Name));
            undo.Undo();
            Frames(20);
            Assert.All(active.Splines, s => Assert.Equal(2, s.Points.Count));

            // So does a click between them, which also selects it. Its arms stay in place in the inspector.
            Press(Keys.Escape);
            Press(Keys.Escape);
            Click(new Vector2(0f, 0f));
            Assert.True(state.HasJunction.Peek);
            Assert.Equal(["N", "E", "S", "W"], state.JunctionArms.Peek.Select(a => a.Direction));
            state.OnEditJunction!(j => j with { Control = JunctionControl.Signals });
            foreach (var row in (ReadOnlySpan<int>)[0, 2]) state.OnToggleTurnLane!(state.JunctionArms.Peek[row].Index, RoadTurns.Left);
            Assert.Equal(["N", "E", "S", "W"], state.JunctionArms.Peek.Select(a => a.Direction));
            Assert.Equal([RoadTurns.Left, RoadTurns.None, RoadTurns.Left, RoadTurns.None], state.JunctionArms.Peek.Select(a => a.TurnLanes));
            Assert.Equal(JunctionControl.Signals, state.Junction.Peek.Control);
            Assert.Equal([5, 5, 2, 2, 4, 4], active.Splines.OrderBy(s => s.Name is "West" or "East" ? 1 : s.Road!.Lanes.Count == 5 ? 0 : 2).Select(s => s.Road!.Lanes.Count));
            state.OnToggleTurnLane!(state.JunctionArms.Peek[0].Index, RoadTurns.Left);
            Assert.Equal(RoadTurns.None, state.JunctionArms.Peek[0].TurnLanes);
            for (var i = 0; i < 4; i++) undo.Undo();
            Frames(20);
            Assert.Equal(4, active.Splines.Count);
            Assert.Equal(JunctionControl.Auto, state.Junction.Peek.Control);

            // A road drawn across another one: that one is cut there, and what was chosen stays.
            undo.EndGesture();
            level = new Level { Generator = LevelGenerator.Flat };
            level.Splines.Add(Street("Highway", new(0f, 5f, 150f), new(0f, 5f, -150f)) with { Width = 13f, BlendWidth = 4f, Road = RoadProfile.Country with { Lanes = RoadLanes.Even(4) } });
            level.Splines.Add(Street("Village", new(-90f, 5f, 0f), new(90f, 5f, 0f)) with { Width = 6.5f, BlendWidth = 4f, Road = RoadProfile.Country with { Lanes = RoadLanes.Even(2) } });
            foreach (var spline in level.Splines.ToArray()) SplineLayers.Change(level, spline, spline, SplineStampPlace.Top, []);
            LevelFile.Save(level, dir);
            editor.SwitchLevel(LevelFile.Load(dir));
            Frames(2);
            active = editor.LevelRuntime.Level;
            LookAt(0f, 0f);
            Click(new Vector2(0f, 0f));
            state.OnEditJunction!(j => j with { Control = JunctionControl.Signals });
            state.OnToggleTurn!(state.JunctionArms.Peek[2].Index, RoadTurns.Right);
            state.OnToggleTurn!(state.JunctionArms.Peek[0].Index, RoadTurns.Right);
            foreach (var row in (ReadOnlySpan<int>)[0, 2]) state.OnToggleTurnLane!(state.JunctionArms.Peek[row].Index, RoadTurns.Left);
            Assert.Equal(5, active.Splines.Count);
            Assert.Equal(JunctionControl.Signals, state.Junction.Peek.Control);
            Assert.All(new[] { 0, 2 }, row => Assert.Equal((RoadTurns.Left | RoadTurns.Through, RoadTurns.Left), (state.JunctionArms.Peek[row].Allowed, state.JunctionArms.Peek[row].TurnLanes)));
            Press(Keys.Escape);
            state.EditsJunctions.Value = false;

            LaneEnd EndOf(LaneRef lane, bool leadsIn)
            {
                // Those away from the cursor are found in the background.
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    Call("FindNearJunctions", true);
                    return Private<List<LaneEnd>>("_laneEnds").Exists(e => e.Port.Ref == lane && e.LeadsIn == leadsIn);
                }, 5000), $"{lane} has no end");
                var picked = Private<LaneEnd?>("_laneEnd")?.Mark ?? new Vector2(20f, 5f);
                return Private<List<LaneEnd>>("_laneEnds").Where(e => e.Port.Ref == lane && e.LeadsIn == leadsIn).MinBy(e => (e.Mark - picked).Length);
            }

            void Click(Vector2 at)
            {
                Cursor(at);
                Call("HandleJunctionPress");
                Call("ReleaseLane");
                Frames(1);
            }

            void LookAt(float x, float z)
            {
                var camera = Private<EditorCamera>("_editorCamera");
                (camera.Position, camera.Yaw, camera.Pitch) = (new Vector3(x, 60f, z + 45f), MathHelper.DegreesToRadians(-90f), MathHelper.DegreesToRadians(-50f));
                Frames(2);
            }

            static LevelSpline Street(string name, params Vector3[] points) =>
                new() { Name = name, Points = Array.ConvertAll(points, p => new LevelSplinePoint(p)) };

            void Call(string name, params object[] args) => typeof(EditorScene).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(editor, args);

            void Cursor(Vector2 at)
            {
                Set("_cursorHit", new Vector3(at.X, 5.1f, at.Y));
                Set("_hasCursorHit", true);
            }

            void ClickAt(float x, float z)
            {
                Cursor(new Vector2(x, z));
                Call("HandleSplinePress", new Vector3(x, 500f, z), -Vector3.UnitX, false);
            }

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
