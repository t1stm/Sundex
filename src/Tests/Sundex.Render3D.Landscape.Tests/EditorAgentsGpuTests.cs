using System.Net;
using System.Net.Sockets;
using System.Reflection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Components;
using Sundex.Editor;
using Sundex.Editor.Mcp;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>The MCP server as the user switches it, with real clients, and what the Agents tab knows about them.</summary>
[Collection("VulkanGpu")]
public sealed class EditorAgentsGpuTests(ITestOutputHelper output)
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void Agents_AreTold_Apart_Followed_AndCutOff()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(1080, 720), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        using var runtime = new GameRuntime(logger,
            [typeof(EditorScene).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
            device, new EditorCpuPerfReproTests.OffscreenHost(window));
        runtime.Initialize();
        var editor = new EditorScene(runtime);
        runtime.SceneManager.LoadScene("editor", _ => editor);
        runtime.SceneManager.TransitionTo("editor");
        for (var i = 0; i < 2; i++) runtime.Update(1.0 / 60.0, default, default);
        T Field<T>(string name) => (T)typeof(EditorScene).GetField(name, Private)!.GetValue(editor)!;
        var state = Field<EditorState>("_state");
        var agents = Field<AgentActivity>("_agents");
        var camera = Field<EditorCamera>("_editorCamera");
        state.LeftTab.Value = "agents";
        editor.SwitchLevel(new Level { Generator = LevelGenerator.Flat });

        // Blocks on purpose: the editor's frames belong to one thread.
#pragma warning disable xUnit1031
        void Until(Func<bool> isDone, string what)
        {
            output.WriteLine($"Waiting for {what}");
            for (var end = Environment.TickCount64 + 30_000; !isDone(); Thread.Sleep(1))
            {
                Assert.True(Environment.TickCount64 < end, $"Waited too long for {what}. {state.McpProblem.Peek}");
                runtime.Update(1.0 / 60.0, default, default);
            }
        }
        T Wait<T>(Task<T> task, string what)
        {
            Until(() => task.IsCompleted, what);
            return task.GetAwaiter().GetResult();
        }
        McpClient Connect(string path) => Wait(McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"http://127.0.0.1:{state.McpPort.Peek}{path}"), TransportMode = HttpTransportMode.StreamableHttp
        }), new McpClientOptions { ClientInfo = new Implementation { Name = "test-client", Title = "Tester", Version = "1" } }), "a client to connect");
        CallToolResult Call(McpClient client, string tool, Dictionary<string, object?> arguments) => Wait(client.CallToolAsync(tool, arguments).AsTask(), tool);

        // The port is taken, then free.
        Assert.False(state.McpOn.Peek);
        using (var other = new TcpListener(IPAddress.Loopback, 0))
        {
            other.Start();
            editor.StartMcp(((IPEndPoint)other.LocalEndpoint).Port);
            Until(() => state.McpProblem.Peek.Length > 0, "the port to be refused");
            Assert.True(state.McpPortIsTaken.Peek);
            Assert.False(state.McpOn.Peek);
        }
        editor.StartMcp(state.McpPort.Peek);
        Until(() => state.McpWord.Peek == "Waiting", "the server to start");
        Assert.Equal("", state.McpProblem.Peek);

        // Two clients at once, one of them with a name of its own.
        var houses = Connect("/mcp/houses");
        var nameless = Connect("/mcp");
        var tools = Wait(houses.ListToolsAsync().AsTask(), "the tools");
        Assert.Contains(tools, t => t.Name == "screenshot");
        var added = Call(houses, "create_entities", new() { ["kind"] = "light", ["items"] = new object[] { new { position = new object[] { 40, "+3", 40 } }, new { position = new object[] { 44, "+3", 40 } } } });
        Assert.NotEqual(true, added.IsError);
        var light = editor.ActiveLevel.Lights[0].Id.ToString();
        Assert.True(Call(nameless, "get_entities", new() { ["ids"] = new[] { "nonsense" } }).IsError);
        var mixed = Enumerable.Range(0, 10).Select(i => (i % 2 == 0 ? houses : nameless).CallToolAsync(i % 2 == 0 ? "level_info" : "list_materials").AsTask()).ToArray();
        Wait(Task.WhenAll(mixed), "calls of both");
        var (connections, calls) = agents.Snapshot();
        Assert.Equal(["houses", "Tester 1"], connections.Select(c => c.Name));
        Assert.All(calls.Where(c => c.Tool == "level_info"), c => Assert.Equal("houses", c.By.Name));
        Assert.All(calls.Where(c => c.Tool == "list_materials"), c => Assert.Equal("Tester 1", c.By.Name));
        var add = calls.Single(c => c.Tool == "create_entities");
        Assert.Equal(("Add 2 lights", "added", 2), (add.Text, add.Word, add.Places.Count));
        Assert.NotEqual(0, add.Edit);
        Assert.NotNull(calls.Single(c => c.Tool == "get_entities").Error);
        Until(() => state.McpWord.Peek == "2 connected", "the tab to count them");

        // What's gone still has a place.
        Call(houses, "delete_entities", new() { ["ids"] = new[] { light } });
        var delete = agents.Snapshot().Calls[0];
        Assert.Equal(("removed", 40f), (delete.Word, Assert.Single(delete.Places).Center.X));

        // Following looks through its camera, until the user moves.
        state.OnFollowAgent!(connections[0]);
        Call(houses, "screenshot", new() { ["position"] = new[] { 10, 5, 20 }, ["target"] = new[] { 40, 3, 40 }, ["width"] = 128, ["height"] = 72 });
        Until(() => camera.Position == new Vector3(10f, 5f, 20f), "the camera to follow");
        Assert.Equal(connections[0], state.FollowedAgent.Peek);
        Until(() => File.Exists(connections[0].Picture.Peek), "the picture");
        Assert.Equal(EditorViewMode.Lit, state.ViewMode.Peek);

        // In the mode of its pictures too, and back in the user's own after.
        void Picture(string mode) => Call(houses, "screenshot", new() { ["position"] = new[] { 10, 5, 20 }, ["target"] = new[] { 40, 3, 40 }, ["width"] = 128, ["height"] = 72, ["mode"] = mode });
        void Move()
        {
            camera.Position += Vector3.UnitX;
            runtime.Update(1.0 / 60.0, default, default);
            Assert.Null(state.FollowedAgent.Peek);
        }
        state.SelectViewMode(EditorViewMode.Roughness);
        Picture("Normals");
        Until(() => state.ViewMode.Peek == EditorViewMode.Normals, "the normals");
        Assert.Equal(ShadingView.Normals, editor.Renderer.ShadingView);
        Picture("Albedo");
        Until(() => state.ViewMode.Peek == EditorViewMode.Albedo, "the albedo");
        Move();
        Assert.Equal((EditorViewMode.Roughness, ShadingView.Roughness), (state.ViewMode.Peek, editor.Renderer.ShadingView));

        // One that the user picks meanwhile stays.
        state.OnFollowAgent!(connections[0]);
        Until(() => state.ViewMode.Peek == EditorViewMode.Albedo, "the albedo again");
        state.SelectViewMode(EditorViewMode.Lit);
        Move();
        Assert.Equal(EditorViewMode.Lit, state.ViewMode.Peek);

        // Off: what waits is told so, and no more work gets done.
        var lights = editor.ActiveLevel.Lights.Count;
        var late = houses.CallToolAsync("create_entities", new Dictionary<string, object?> { ["kind"] = "light", ["items"] = new object[] { new { position = new[] { 1, 1, 1 } } } }).AsTask();
        SpinWait.SpinUntil(() => agents.Snapshot().Calls[0].Tool == "create_entities", 10_000);
        editor.StopMcp();
        Until(() => late.IsCompleted, "the late call to end");
        Assert.True(late.IsFaulted || late.Result.IsError == true);
        Assert.Equal(lights, editor.ActiveLevel.Lights.Count);
        Assert.All(agents.Snapshot().Connections, c => Assert.True(c.HasLeft));
        Until(() => state.McpWord.Peek == "Off", "the tab to say so");

        // On again at the same port, where edits from before can still be undone and a name is known.
        editor.StartMcp(state.McpPort.Peek);
        Until(() => state.McpWord.Peek == "Waiting", "the server to start again");
        var back = Connect("/mcp/houses");
        Assert.NotEqual(true, Call(back, "undo", new() { ["edits"] = new[] { delete.Edit } }).IsError);
        Assert.Contains(editor.ActiveLevel.Lights, l => l.Id.ToString() == light);
        Assert.Equal(2, agents.Snapshot().Connections.Length);
        Assert.False(connections[0].HasLeft);
        foreach (var client in (McpClient[])[houses, nameless, back])
        {
            var closing = client.DisposeAsync().AsTask();
            Until(() => closing.IsCompleted, "a client to leave");
        }
#pragma warning restore xUnit1031
    }

    [Fact]
    public void Activity_KeepsTheLatestCalls_AndNamesThem()
    {
        var agents = new AgentActivity();
        var by = agents.Connect("a", "Claude Code");
        agents.Begin(agents.Connect("quiet", "Quiet"), "list_notes", true, null);
        for (var i = 0; i < AgentActivity.MostCalls + 5; i++) agents.End(agents.Begin(by, "level_info", true, null), null);
        var (_, calls) = agents.Snapshot(by);
        Assert.Equal(AgentActivity.MostCalls + 1, agents.Snapshot().Calls.Length);
        Assert.Equal(AgentActivity.MostCalls, calls.Length);
        Assert.Equal(AgentActivity.MostCalls + 6, calls[0].Id);
        Assert.Equal("Level info", calls[0].Text);
        Assert.Same(by, agents.Connect("a", "Claude Code"));
        Assert.Equal("Claude Code 2", agents.Connect("b", "Claude Code").Name);
        for (var i = 0; i < 12; i++) agents.Connect($"{i}", "Other");
        Assert.Equal(8, agents.Snapshot().Connections.Select(c => c.Color).Distinct().Count());
        agents.EveryoneLeft();
        Assert.Equal(4, agents.Snapshot().Connections.Length);
        Assert.Equal(["now", "59 s", "1 min", "2 h"], new[] { 4_000, 59_000, 60_000, 7_200_000 }.Select(ms => AgentActivity.Ago(ms)));
    }
}
