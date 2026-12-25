using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenTK.Mathematics;
using Sundex.ECS;
using Sundex.ECS.Generator;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Scripting.Tests;

public sealed class GraphTests
{
    private static readonly NodeRegistry Nodes = new();

    private static ScriptGraph Graph(string nodes, string variables = "") =>
        ScriptGraph.Parse($$"""{ "variables": [{{variables}}], "nodes": [{{nodes}}] }""");

    // Runs a graph on an object of a level that isn't drawn, and gives what it logged.
    private static (ScriptHost Host, List<string> Log, LevelObject Object) Run(string nodes, string variables = "", string own = "{}")
    {
        var level = new Level();
        LevelGraphs.Write(level, "Graphs/test.snx.graph", Graph(nodes, variables));
        var obj = new LevelObject
        {
            Name = "Thing", Tags = ["things"],
            Graphs = [new LevelGraphRef { Graph = "Graphs/test.snx.graph", Variables = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(own)! }]
        };
        level.Objects.Add(obj);
        var host = new ScriptHost(level, Nodes);
        var log = new List<string>();
        host.Logged += (_, text) => log.Add(text);
        return (host, log, obj);
    }

    private const string LogIndex = """{ "id": "log", "type": "debug/log", "inputs": { "text": { "link": { "node": "loop", "socket": "index" } } } }""";

    [Fact]
    public void Parse_KeepsStartValuesOfFieldsAFileLeavesOut()
    {
        var graph = ScriptGraph.Parse("""{"nodes":[{"id":"a","type":"math/add"}]}""");
        Assert.Equal(ScriptGraph.CurrentVersion, graph.Version);
        Assert.Equal("Graph", graph.Name);
        Assert.Empty(graph.Variables);
        Assert.Empty(graph.Nodes[0].Config);
        Assert.Empty(graph.Nodes[0].Inputs);
        Assert.Empty(graph.Nodes[0].Flows);
        Assert.Equal([0f, 0f], graph.Nodes[0].Position);
        Assert.Empty(GraphValidator.Validate(graph, Nodes));
        Assert.Equal(graph.ToJson(), ScriptGraph.Parse(graph.ToJson()).ToJson());
    }

    [Fact]
    public void Registry_HasTheNodesOfThePlan()
    {
        string[] planned =
        [
            "event/onStart", "event/onTick", "event/onInteract", "event/onTriggerEnter", "event/onTriggerExit", "event/onSunset", "event/onSunrise",
            "event/onTime", "event/custom", "event/send", "flow/branch", "flow/sequence", "flow/doOnce", "flow/flipFlop", "flow/forLoop", "flow/whileLoop",
            "flow/delay", "flow/cancelDelay", "flow/switchInt", "variable/get", "variable/set", "object/getPosition", "object/setPosition",
            "object/getRotation", "object/setRotation", "object/moveTo", "object/rotateTo", "object/setVisible", "object/isVisible", "object/setCollider",
            "object/spawn", "object/destroy", "object/findByName", "object/findByTag", "object/parent", "object/distance", "light/setEnabled",
            "light/isEnabled", "light/setIntensity", "light/fadeTo", "light/setColor", "material/setGlow", "audio/play", "audio/stop",
            "environment/getTime", "environment/setTime", "environment/getSeason", "environment/setSeason", "environment/getWeather",
            "environment/setWeather", "environment/isNight", "component/get", "component/set", "physics/addImpulse", "physics/setVelocity",
            "physics/getVelocity", "physics/castRay", "debug/log", "debug/showText"
        ];
        Assert.Empty(planned.Where(type => Nodes.Find(type) is null));
        // Start values are of the type of their socket.
        foreach (var definition in Nodes.Definitions)
            foreach (var socket in definition.Inputs)
                if (socket.DefaultJson is { } json)
                    Assert.True(GraphValue.TryRead(JsonDocument.Parse(json).RootElement, socket.Type, out _), $"{definition.Type} {socket.Name}: {json}");
    }

    [Theory]
    [InlineData("Graphs/door.snx.graph")]
    [InlineData("Graphs/lantern.snx.graph")]
    public void BuiltInGraphs_HaveNoProblems(string path)
    {
        var level = new Level();
        LevelGraphs.AddBuiltIn(level, path);
        Assert.Empty(GraphValidator.Validate(LevelGraphs.Read(level, path)!, Nodes));
    }

    [Theory]
    [InlineData("""{ "id": "a", "type": "math/nope" }""", null, "math/nope")]
    [InlineData("""{ "id": "a", "type": "math/not", "inputs": { "b": { "value": true } } }""", "b", "no input 'b'")]
    [InlineData("""{ "id": "a", "type": "math/not", "inputs": { "a": { "value": "x" } } }""", "a", "true or false")]
    [InlineData("""{ "id": "a", "type": "math/not", "inputs": { "a": { "link": { "node": "b", "socket": "value" } } } }, { "id": "b", "type": "math/toText" }""", "a", "text")]
    [InlineData("""{ "id": "a", "type": "math/not", "inputs": { "a": { "link": { "node": "a", "socket": "value" } } } }""", "a", "itself")]
    [InlineData("""{ "id": "a", "type": "variable/get", "config": { "variable": "nope" } }""", "variable", "no variable 'nope'")]
    [InlineData("""{ "id": "a", "type": "event/onStart", "flows": { "out": { "node": "gone", "socket": "in" } } }""", "out", "'gone'")]
    [InlineData("""{ "id": "a", "type": "component/get", "config": { "component": "sundex.light_emitter", "field": "nope" } }""", "field", "'nope'")]
    public void Validate_NamesTheNodeAndSocket(string nodes, string? socket, string message)
    {
        var problem = Assert.Single(GraphValidator.Validate(Graph(nodes), Nodes));
        Assert.Equal(("a", socket, true), (problem.NodeId, problem.Socket, problem.IsError));
        Assert.Contains(message, problem.Message);
    }

    [Fact]
    public void Resolve_GivesGenericNodesTheirTypes()
    {
        var graph = Graph("""
            { "id": "add", "type": "math/add", "config": { "type": "float3" } }, { "id": "get", "type": "variable/get", "config": { "variable": "name" } },
            { "id": "field", "type": "component/get", "config": { "component": "sundex.light_emitter", "field": "nightOnly" } },
            { "id": "steps", "type": "flow/sequence", "config": { "outputs": 3 } }, { "id": "switch", "type": "flow/switchInt", "config": { "cases": "4,7" } }
            """, """{ "name": "name", "type": "String" }""");
        NodeDefinition Of(int node) => Nodes.Resolve(graph, graph.Nodes[node])!;
        Assert.All(Of(0).Inputs, s => Assert.Equal(GraphValueType.Float3, s.Type));
        Assert.Equal(GraphValueType.String, Of(1).Outputs[0].Type);
        Assert.Equal([GraphValueType.Bool, GraphValueType.Bool], Of(2).Outputs.Select(s => s.Type));
        Assert.Equal(["1", "2", "3"], Of(3).FlowOutputs);
        Assert.Equal(["4", "7", "default"], Of(4).FlowOutputs);
    }

    [Fact]
    public void Flow_LoopsSwitchesAndCounts()
    {
        var (host, log, _) = Run($$"""
            { "id": "start", "type": "event/onStart", "flows": { "out": { "node": "loop", "socket": "in" } } },
            { "id": "loop", "type": "flow/forLoop", "inputs": { "end": { "value": 3 } }, "flows": { "body": { "node": "switch", "socket": "in" }, "done": { "node": "while", "socket": "in" } } },
            { "id": "switch", "type": "flow/switchInt", "config": { "cases": "0,2" }, "inputs": { "value": { "link": { "node": "loop", "socket": "index" } } },
              "flows": { "2": { "node": "log", "socket": "in" }, "default": { "node": "one", "socket": "in" } } },
            {{LogIndex}},
            { "id": "one", "type": "debug/log", "inputs": { "text": { "value": "other" } } },
            { "id": "n", "type": "variable/get", "config": { "variable": "n" } },
            { "id": "more", "type": "math/less", "inputs": { "a": { "link": { "node": "n", "socket": "value" } }, "b": { "value": 6 } } },
            { "id": "while", "type": "flow/whileLoop", "inputs": { "condition": { "link": { "node": "more", "socket": "value" } } },
              "flows": { "body": { "node": "count", "socket": "in" }, "done": { "node": "end", "socket": "in" } } },
            { "id": "plus", "type": "math/add", "inputs": { "a": { "link": { "node": "n", "socket": "value" } }, "b": { "value": 2 } } },
            { "id": "count", "type": "variable/set", "config": { "variable": "n" }, "inputs": { "value": { "link": { "node": "plus", "socket": "value" } } } },
            { "id": "end", "type": "debug/log", "inputs": { "text": { "link": { "node": "n", "socket": "value" } } } }
            """, """{ "name": "n", "type": "Float", "value": 1, "exposed": true }""", """{ "n": 3 }""");
        host.Update(0.1f);
        Assert.Empty(host.Errors);
        Assert.Equal(["other", "2", "7"], log);
        host.Update(0.1f);
        Assert.Equal(3, log.Count);
    }

    [Fact]
    public void Delay_WaitsRestartsAndIsCancelled()
    {
        var (host, log, obj) = Run("""
            { "id": "go", "type": "event/onInteract", "flows": { "out": { "node": "delay", "socket": "in" } } },
            { "id": "delay", "type": "flow/delay", "inputs": { "seconds": { "value": 1 } }, "flows": { "out": { "node": "now", "socket": "in" }, "done": { "node": "later", "socket": "in" } } },
            { "id": "now", "type": "debug/log", "inputs": { "text": { "value": "now" } } }, { "id": "later", "type": "debug/log", "inputs": { "text": { "value": "later" } } },
            { "id": "stop", "type": "event/custom", "config": { "name": "stop" }, "flows": { "out": { "node": "cancel", "socket": "in" } } },
            { "id": "cancel", "type": "flow/cancelDelay" }
            """);
        Assert.True(host.Interact(obj.Id));
        for (var i = 0; i < 3; i++) host.Update(0.25f);
        Assert.Equal(["now"], log);
        host.Interact(obj.Id); // Starts over.
        for (var i = 0; i < 3; i++) host.Update(0.25f);
        Assert.Equal(["now", "now"], log);
        for (var i = 0; i < 2; i++) host.Update(0.25f);
        Assert.Equal(["now", "now", "later"], log);
        host.Interact(obj.Id);
        host.Send(obj.Id, "stop");
        for (var i = 0; i < 8; i++) host.Update(0.25f);
        Assert.Equal(["now", "now", "later", "now"], log);
    }

    [Fact]
    public void Error_StopsOnlyThatGraphAndIsReportedOnce()
    {
        var (host, _, obj) = Run("""
            { "id": "tick", "type": "event/onTick", "flows": { "out": { "node": "loop", "socket": "in" } } },
            { "id": "loop", "type": "flow/whileLoop", "inputs": { "condition": { "value": true } }, "flows": { "body": { "node": "log", "socket": "in" } } },
            { "id": "log", "type": "math/nope" }
            """);
        // One graph that can't start, one that never ends and one that needs a level that runs, next to one that's fine.
        LevelGraphs.Write(host.Level, "Graphs/endless.snx.graph", Graph("""
            { "id": "tick", "type": "event/onTick", "flows": { "out": { "node": "loop", "socket": "in" } } },
            { "id": "loop", "type": "flow/whileLoop", "inputs": { "condition": { "value": true } } }
            """));
        LevelGraphs.Write(host.Level, "Graphs/world.snx.graph", Graph("""
            { "id": "tick", "type": "event/onTick", "flows": { "out": { "node": "hide", "socket": "in" } } }, { "id": "hide", "type": "object/setVisible" }
            """));
        LevelGraphs.Write(host.Level, "Graphs/fine.snx.graph", Graph("""
            { "id": "tick", "type": "event/onTick", "flows": { "out": { "node": "log", "socket": "in" } } }, { "id": "log", "type": "debug/log", "inputs": { "text": { "value": "fine" } } }
            """));
        host.Level.Objects[0] = obj with { Graphs = [.. obj.Graphs, .. new[] { "endless", "world", "fine" }.Select(name => new LevelGraphRef { Graph = $"Graphs/{name}.snx.graph" })] };
        var fine = 0;
        host.Logged += (_, _) => fine++;
        for (var i = 0; i < 3; i++) host.Update(0.1f);
        Assert.Equal(3, fine);
        Assert.Equal([("Thing", "Graphs/test.snx.graph", "log"), ("Thing", "Graphs/endless.snx.graph", "loop"), ("Thing", "Graphs/world.snx.graph", "hide")],
            host.Errors.Select(e => (e.ObjectName, e.Graph, e.Node)));
    }

    [Fact]
    public void Events_GoToTagsAndCarryAValue_AndAWatchSeesThem()
    {
        var (host, log, obj) = Run("""
            { "id": "start", "type": "event/onStart", "flows": { "out": { "node": "send", "socket": "in" } } },
            { "id": "send", "type": "event/send", "config": { "name": "hi", "to": "tag", "type": "string" }, "inputs": { "tag": { "value": "things" }, "value": { "value": "there" } } },
            { "id": "hi", "type": "event/custom", "config": { "name": "hi", "type": "string" }, "flows": { "out": { "node": "log", "socket": "in" } } },
            { "id": "log", "type": "debug/log", "inputs": { "text": { "link": { "node": "hi", "socket": "value" } } } }
            """, """{ "name": "v", "type": "Int", "value": 5 }""");
        var watch = host.Watch(obj.Id, 0);
        host.Update(0.1f);
        Assert.Empty(log);
        Assert.Null(watch.SecondsSinceRun("log"));
        host.Update(0.1f);
        host.Update(0.1f);
        Assert.Equal(["there"], log);
        Assert.Equal(0.1f, watch.SecondsSinceRun("log")!.Value, 0.001f);
        Assert.Equal(5, watch.Variable("v")!.Value.Int);
        Assert.True(watch.IsRunning);
    }

    [Fact]
    public void ReplacedGraph_StartsAgain()
    {
        var (host, log, _) = Run("""{ "id": "s", "type": "event/onStart", "flows": { "out": { "node": "l", "socket": "in" } } }, { "id": "l", "type": "debug/log", "inputs": { "text": { "value": "a" } } }""");
        host.Update(0.1f);
        LevelGraphs.Write(host.Level, "Graphs/test.snx.graph", ScriptGraph.Parse(host.Level.Graphs["Graphs/test.snx.graph"].Replace("\"a\"", "\"b\"")));
        host.Update(0.1f);
        host.Update(0.1f);
        Assert.Equal(["a", "b"], log);
    }

    [Fact]
    public void FrameWithoutEvents_AllocatesNothing()
    {
        var (host, _, obj) = Run("""
            { "id": "use", "type": "event/onInteract", "flows": { "out": { "node": "wait", "socket": "in" } } }, { "id": "wait", "type": "flow/delay", "inputs": { "seconds": { "value": 1000 } } }
            """);
        host.Interact(obj.Id);
        for (var i = 0; i < 100; i++) host.Update(0.01f);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) host.Update(0.01f);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Level_KeepsGraphsThroughSavingPrefabsAndTheArchive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-graphs-" + Guid.NewGuid().ToString("N"));
        try
        {
            var level = new Level();
            LevelGraphs.AddBuiltIn(level, "Graphs/door.snx.graph");
            var graphs = new[] { new LevelGraphRef { Graph = "Graphs/door.snx.graph", Enabled = false, Variables = new Dictionary<string, JsonElement> { ["openAngle"] = JsonSerializer.SerializeToElement(80) } } };
            level.Objects.Add(new LevelObject { Name = "Door", Graphs = graphs });
            LevelFile.Save(level, dir);
            var loaded = LevelFile.Load(dir);
            Assert.Equal(level.Graphs["Graphs/door.snx.graph"], loaded.Graphs["Graphs/door.snx.graph"]);
            Assert.True(LevelGraphRef.Same(graphs, loaded.Objects[0].Graphs));

            loaded.Graphs.Remove("Graphs/door.snx.graph");
            LevelFile.Save(loaded, dir);
            Assert.False(File.Exists(Path.Combine(dir, "Graphs", "door.snx.graph")));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void GameAssembly_BringsItsNodes_AndTakesThemAway()
    {
        using var host = new ComponentPluginHost(registerBuiltIns: true);
        var nodes = new NodeRegistry(host.Registry);
        nodes.Attach(host);
        Load();
        Assert.Equal(["distance", "radius"], nodes.Find("forest/warmth")!.Inputs.Select(s => s.Name));
        host.UnloadAssembly(Path.Combine(AppContext.BaseDirectory, "Forest.Components.dll"));
        Assert.Null(nodes.Find("forest/warmth"));

        void Load() => host.LoadAssembly(Path.Combine(AppContext.BaseDirectory, "Forest.Components.dll"));
    }

    [Fact]
    public void Generator_SaysWhatIsWrongWithAMethod()
    {
        const string source = """
            using Sundex.Scripting;
            public static class Bad
            {
                [SundexNode("bad/type")] public static void Type(decimal number) { }
                [SundexNode("")] public static void Empty() { }
                [SundexNode("bad/private")] private static void Private() { }
                [SundexNode("bad/twice")] public static void A() { }
                [SundexNode("bad/twice")] public static void B() { }
            }
            """;
        var references = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && File.Exists(a.Location)).Select(a => MetadataReference.CreateFromFile(a.Location));
        var compilation = CSharpCompilation.Create("Bad", [CSharpSyntaxTree.ParseText(source)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = CSharpGeneratorDriver.Create(new NodeMetadataGenerator()).RunGenerators(compilation).GetRunResult();
        Assert.Equal(["SNXNODE001", "SNXNODE002", "SNXNODE003", "SNXNODE004"], result.Diagnostics.Select(d => d.Id).Order());
    }

    [Fact]
    public void GraphValue_ConvertsAndRoundTrips()
    {
        GraphValue[] values = [true, 7, 1.5f, new Vector2(1f, 2f), new Vector3(1f, 2f, 3f), new Vector4(1f, 2f, 3f, 4f), "text", Guid.NewGuid()];
        foreach (var value in values)
        {
            Assert.True(GraphValue.TryRead(value.ToJson(), value.Type, out var back));
            Assert.Equal(value, back);
        }
        Assert.Equal(1f, ((GraphValue)true).As(GraphValueType.Float).Float);
        Assert.Equal(2, ((GraphValue)2.9f).As(GraphValueType.Int).Int);
        Assert.Equal("1, 2, 3", ((GraphValue)new Vector3(1f, 2f, 3f)).String);
    }
}
