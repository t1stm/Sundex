using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;
using Sundex.Components;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Editor.Graphs;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Scripting;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class EditorGraphMcpGpuTests(ITestOutputHelper output)
{
    [Fact]
    public void GraphMcpTools_EditAttachRunAndUndoAtomically()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        var dir = Directory.CreateTempSubdirectory("sundex-graph-mcp-").FullName;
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
        using var tools = new EditorScene.McpTools(editor);

        try
        {
            void Step(int frames = 1)
            {
                for (var i = 0; i < frames; i++) runtime.Update(1.0 / 60.0, default, default);
            }

            JsonElement Call(Func<Task<string>> action)
            {
                var task = action();
                for (var i = 0; i < 120 && !task.IsCompleted; i++) Step();
                Assert.True(task.IsCompleted, "MCP tool call timed out.");
                using var doc = JsonDocument.Parse(task.GetAwaiter().GetResult());
                return doc.RootElement.Clone();
            }

            Exception CallThrows(Func<Task<string>> action)
            {
                var task = action();
                for (var i = 0; i < 120 && !task.IsCompleted; i++) Step();
                Assert.True(task.IsCompleted, "MCP tool call timed out.");
                return Assert.ThrowsAny<Exception>(() => task.GetAwaiter().GetResult());
            }

            Step(2);
            var glb = Path.Combine(dir, "door.glb");
            TestModels.WriteBoxGlb(glb);
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(glb, Path.Combine(dir, LevelFile.AssetsDirName)));
            var level = new Level { Generator = LevelGenerator.Flat };
            var objId = Guid.NewGuid();
            level.Objects.Add(new LevelObject { Id = objId, Name = "gate", Mesh = mesh, Position = new Vector3(0f, 0f, -5f), Static = true });
            LevelFile.Save(level, dir);
            editor.SwitchLevel(LevelFile.Load(dir));
            Step(2);

            // list_node_types
            var allTypes = Call(() => tools.list_node_types());
            Assert.True(allTypes.TryGetProperty("Events", out _));
            var rotSearch = Call(() => tools.list_node_types("rotate"));
            Assert.Contains(rotSearch.EnumerateArray(), e => e.GetProperty("type").GetString() == "object/rotateTo");

            // list_graphs shows ready-made door and lantern.
            var listed = Call(() => tools.list_graphs());
            Assert.Empty(listed.GetProperty("graphs").EnumerateArray());
            Assert.Contains(listed.GetProperty("readyMade").EnumerateArray(), e => e.GetString() == "lantern");

            // Failed attach_graph on a ready-made graph must not leak the built-in graph into the level.
            var badVars = new Dictionary<string, JsonElement> { ["missing"] = JsonSerializer.SerializeToElement(1) };
            Assert.IsType<ArgumentException>(CallThrows(() => tools.attach_graph([objId], "lantern", badVars)));
            Assert.DoesNotContain("Graphs/lantern.snx.graph", editor.ActiveLevel.Graphs.Keys);

            // attach_graph for a ready-made graph + ONE undo takes back both attachment and graph file.
            var attLantern = Call(() => tools.attach_graph([objId], "lantern"));
            Assert.Contains("Graphs/lantern.snx.graph", editor.ActiveLevel.Graphs.Keys);
            Assert.Single(editor.ActiveLevel.Objects[0].Graphs);
            Call(() => tools.undo([attLantern.GetProperty("edit").GetInt32()]));
            Assert.DoesNotContain("Graphs/lantern.snx.graph", editor.ActiveLevel.Graphs.Keys);
            Assert.Empty(editor.ActiveLevel.Objects[0].Graphs);

            // write_graph + undo removes the graph in one step.
            var spinnerJson = """
                {
                  "description": "Rotates on E and logs.",
                  "variables": [{"name": "angle", "type": "Float", "value": 90, "exposed": true}],
                  "nodes": [
                    {"id": "use", "type": "event/onInteract", "flows": {"out": {"node": "rot", "socket": "in"}}},
                    {"id": "deg", "type": "variable/get", "config": {"variable": "angle"}},
                    {"id": "vec", "type": "math/makeVector3", "inputs": {"y": {"link": {"node": "deg", "socket": "value"}}}},
                    {"id": "rot", "type": "object/rotateTo", "config": {"space": "placed", "easing": "linear"},
                     "inputs": {"rotation": {"link": {"node": "vec", "socket": "value"}}, "seconds": {"value": 0.4}},
                     "flows": {"done": {"node": "say", "socket": "in"}}},
                    {"id": "say", "type": "debug/log", "inputs": {"text": {"value": "opened"}}}
                  ]
                }
                """;
            using var spinnerDoc = JsonDocument.Parse(spinnerJson);
            var wrote = Call(() => tools.write_graph("spinner", spinnerDoc.RootElement));
            Assert.Empty(wrote.GetProperty("problems").EnumerateArray());
            Assert.Contains("Graphs/spinner.snx.graph", editor.ActiveLevel.Graphs.Keys);
            Call(() => tools.undo([wrote.GetProperty("edit").GetInt32()]));
            Assert.DoesNotContain("Graphs/spinner.snx.graph", editor.ActiveLevel.Graphs.Keys);

            // Write again, read, validate, attach with variable override, and test run_graphs.
            Call(() => tools.write_graph("spinner", spinnerDoc.RootElement));
            var read = Call(() => tools.read_graph("spinner"));
            Assert.Equal("spinner", read.GetProperty("graph").GetProperty("name").GetString());
            var validated = Call(() => tools.validate_graphs("spinner"));
            Assert.Empty(validated.GetProperty("spinner").EnumerateArray());

            var overrides = new Dictionary<string, JsonElement> { ["angle"] = JsonSerializer.SerializeToElement(60) };
            Call(() => tools.attach_graph([objId], "spinner", overrides));

            var run = Call(() => tools.run_graphs(0.5f, [objId], [objId]));
            Assert.True(run.GetProperty("interacted").GetProperty(objId.ToString()).GetBoolean());
            Assert.Contains(run.GetProperty("logs").EnumerateArray(), l => l.GetProperty("text").GetString() == "opened");
            var watched = run.GetProperty("watched")[0];
            Assert.Equal(60f, watched.GetProperty("rotation")[1].GetSingle(), 1f);
            Assert.Equal(60f, watched.GetProperty("variables").GetProperty("spinner").GetProperty("angle").GetSingle(), 0.01f);
            // Everything is put back afterwards.
            Assert.Equal(Vector3.Zero, editor.ActiveLevel.Objects[0].Rotation);
            Assert.Equal(Pose.Of(editor.ActiveLevel.Objects[0]), editor.LevelRuntime.PoseOf(objId)!.Value);

            // run_graphs refuses while simulating.
            editor.KeyDown(new KeyboardKeyEventArgs(Keys.P, 0, 0, false));
            Step(2);
            Assert.IsType<InvalidOperationException>(CallThrows(() => tools.run_graphs(0.2f)));
            editor.KeyDown(new KeyboardKeyEventArgs(Keys.P, 0, 0, false));
            Step(2);

            // edit_graph variable rename + ONE undo reverts both graph variable and object override key.
            var renameEdit = Call(() => tools.edit_graph("spinner",
            [
                new Dictionary<string, JsonElement>
                {
                    ["op"] = JsonSerializer.SerializeToElement("variable"),
                    ["name"] = JsonSerializer.SerializeToElement("angle"),
                    ["rename"] = JsonSerializer.SerializeToElement("openDeg")
                }
            ]));
            Assert.Contains("openDeg", editor.ActiveLevel.Objects[0].Graphs[0].Variables.Keys);
            Call(() => tools.undo([renameEdit.GetProperty("edit").GetInt32()]));
            Assert.Contains("angle", editor.ActiveLevel.Objects[0].Graphs[0].Variables.Keys);
            Assert.DoesNotContain("openDeg", editor.ActiveLevel.Objects[0].Graphs[0].Variables.Keys);
            Assert.Contains(LevelGraphs.Read(editor.ActiveLevel, "Graphs/spinner.snx.graph")!.Variables, v => v.Name == "angle");

            // rename_graph, delete_graphs refusal, detach_graph, delete_graphs.
            var renamed = Call(() => tools.rename_graph("spinner", "gate-turn"));
            Assert.Equal("gate-turn", renamed.GetProperty("graph").GetString());
            Assert.Equal("Graphs/gate-turn.snx.graph", editor.ActiveLevel.Objects[0].Graphs[0].Graph);

            Assert.IsType<ArgumentException>(CallThrows(() => tools.delete_graphs(["gate-turn"])));
            var detached = Call(() => tools.detach_graph([objId], "gate-turn"));
            Assert.Equal(1, detached.GetProperty("objects").GetInt32());
            var deleted = Call(() => tools.delete_graphs(["gate-turn"]));
            Assert.Equal("gate-turn", deleted.GetProperty("deleted")[0].GetString());
            Assert.DoesNotContain("Graphs/gate-turn.snx.graph", editor.ActiveLevel.Graphs.Keys);
        }
        finally
        {
            editor.Shutdown();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void GraphCanvas_500Nodes_PansSmoothly()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(1280, 720), StartVisible = false };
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
            var state = (EditorState)typeof(EditorScene).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(editor)!;
            var nodes = new List<GraphNode>(500);
            for (var i = 0; i < 500; i++)
            {
                var col = i % 25;
                var row = i / 25;
                var id = $"n{i}";
                var type = (i % 4) switch
                {
                    0 => "event/onInteract",
                    1 => "flow/flipFlop",
                    2 => "object/rotateTo",
                    _ => "debug/log"
                };
                var flows = new Dictionary<string, GraphLink>();
                if (col < 24)
                {
                    var next = $"n{i + 1}";
                    if (type == "flow/flipFlop") flows["a"] = new GraphLink(next, "in");
                    else if (type == "object/rotateTo") flows["done"] = new GraphLink(next, "in");
                    else flows["out"] = new GraphLink(next, "in");
                }
                nodes.Add(new GraphNode { Id = id, Type = type, Flows = flows, Position = [col * 240f, row * 180f] });
            }
            // Warmup without graph open (first Update initializes the scene).
            for (var i = 0; i < 10; i++)
            {
                runtime.Update(1.0 / 60.0, default, default);
                runtime.Render(1.0 / 60.0);
            }
            var baseMs = Measure(30, _ => default);

            var graph = new ScriptGraph { Name = "big500", Description = "500-node benchmark", Nodes = nodes };
            const string path = "Graphs/big500.snx.graph";
            LevelGraphs.Write(editor.ActiveLevel, path, graph);

            // Open and maximize graph panel.
            var openSw = Stopwatch.StartNew();
            editor.OpenGraph(path);
            state.Graphs.Maximized.Value = true;
            for (var i = 0; i < 5; i++)
            {
                runtime.Update(1.0 / 60.0, default, default);
                runtime.Render(1.0 / 60.0);
            }
            openSw.Stop();

            var canvas = state.Graphs.Canvas!;
            Assert.NotNull(canvas);

            // Measure panning at zoom 1.0 (panning every frame).
            canvas.SetView(new Vector2(40f, 40f), 1f);
            var pan1Ms = Measure(60, frame =>
            {
                canvas.SetView(canvas.Pan + new Vector2(-12f, -4f), 1f);
                return default;
            });

            // Measure panning zoomed out (0.25, showing all 500 nodes at once).
            canvas.SetView(new Vector2(20f, 20f), 0.25f);
            var panAllMs = Measure(60, frame =>
            {
                canvas.SetView(canvas.Pan + new Vector2(-4f, -2f), 0.25f);
                return default;
            });

            // Measure dragging a node on the 500-node graph at 1.0x zoom (triggers Rebuild every frame).
            canvas.SetView(new Vector2(40f, 40f), 1f);
            runtime.Update(1.0 / 60.0, default, default);
            var firstNode = canvas.ToScreen(new Vector2(40f, 12f));
            var left = PointerInput.Bit(MouseButton.Left);
            runtime.Update(1.0 / 60.0, new PointerInput(firstNode, default, default, left, 0), default);
            runtime.Render(1.0 / 60.0);
            var dragMs = Measure(20, frame =>
            {
                var pos = firstNode + new Vector2(10f + frame * 3f, frame * 2f);
                return new PointerInput(pos, new Vector2(3f, 2f), default, left, left);
            });
            runtime.Update(1.0 / 60.0, new PointerInput(firstNode + new Vector2(80f, 40f), default, default, 0, left), default);

            output.WriteLine($"Baseline (no graph):      median={baseMs.Median:F2}ms (update={baseMs.UpdateMedian:F2}ms, render={baseMs.RenderMedian:F2}ms)");
            output.WriteLine($"Open 500 nodes (5 frames): {openSw.Elapsed.TotalMilliseconds:F1}ms");
            output.WriteLine($"Pan 500 @ 1.0x:           median={pan1Ms.Median:F2}ms (update={pan1Ms.UpdateMedian:F2}ms, render={pan1Ms.RenderMedian:F2}ms, p95={pan1Ms.P95:F2}ms)");
            output.WriteLine($"Pan 500 @ 0.25x (all):    median={panAllMs.Median:F2}ms (update={panAllMs.UpdateMedian:F2}ms, render={panAllMs.RenderMedian:F2}ms, p95={panAllMs.P95:F2}ms)");
            output.WriteLine($"Drag node in 500 graph:   median={dragMs.Median:F2}ms (update={dragMs.UpdateMedian:F2}ms, render={dragMs.RenderMedian:F2}ms, p95={dragMs.P95:F2}ms)");

            // Panning 500 nodes should add negligible CPU/GPU overhead over the baseline 3D frame.
            Assert.True(pan1Ms.UpdateMedian < 4.0, $"Panning 500 nodes @ 1x CPU too slow: {pan1Ms.UpdateMedian:F2}ms");
            Assert.True(panAllMs.UpdateMedian < 4.0, $"Panning 500 nodes @ 0.25x CPU too slow: {panAllMs.UpdateMedian:F2}ms");
            Assert.True(panAllMs.Median < baseMs.Median + 4.0, $"Panning 500 nodes @ 0.25x added >4ms over baseline: {panAllMs.Median:F2}ms vs {baseMs.Median:F2}ms");

            (double Median, double P95, double UpdateMedian, double RenderMedian) Measure(int frames, Func<int, PointerInput> pointerAt)
            {
                var totals = new double[frames];
                var updates = new double[frames];
                var renders = new double[frames];
                for (var i = 0; i < frames; i++)
                {
                    var p = pointerAt(i);
                    var t0 = Stopwatch.GetTimestamp();
                    runtime.Update(1.0 / 60.0, p, default);
                    var t1 = Stopwatch.GetTimestamp();
                    runtime.Render(1.0 / 60.0);
                    var t2 = Stopwatch.GetTimestamp();
                    updates[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
                    renders[i] = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
                    totals[i] = updates[i] + renders[i];
                }
                Array.Sort(totals);
                Array.Sort(updates);
                Array.Sort(renders);
                return (totals[frames / 2], totals[(int)(frames * 0.95)], updates[frames / 2], renders[frames / 2]);
            }
        }
        finally
        {
            editor.Shutdown();
        }
    }
}
