using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using OpenTK.Mathematics;
using Sundex.Editor.Graphs;
using Sundex.Editor.Mcp;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Scripting;

namespace Sundex.Editor;

public sealed partial class EditorScene
{
    internal sealed partial class McpTools
    {
        [McpServerTool(ReadOnly = true), Description("The types of nodes that graphs are made of, with their sockets and options. Without a search it lists only their names; search by words of the name, category or description, such as 'light' or 'rotate'. The type of a socket marked generic follows the node's 'type' option or its variable.")]
        public Task<string> list_node_types(string? search = null) => Do(() =>
        {
            var words = search?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            if (words.Length == 0)
                return scene.Nodes.Definitions.GroupBy(d => d.Category).ToDictionary(g => g.Key, g => g.Select(d => $"{d.Type}: {d.Description}").ToArray());
            var found = scene.Nodes.Definitions.Where(d => Array.TrueForAll(words, w =>
                d.Type.Contains(w, StringComparison.OrdinalIgnoreCase) || d.DisplayName.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                d.Category.Contains(w, StringComparison.OrdinalIgnoreCase) || d.Description.Contains(w, StringComparison.OrdinalIgnoreCase))).Select(Describe).ToArray();
            return found.Length > 0 ? found : throw new ArgumentException($"No node type has '{search}'. Call list_node_types without a search for all of them.");
        });

        private static object Describe(NodeDefinition d) => new
        {
            d.Type, d.Kind, d.Description,
            flowInputs = d.FlowInputs, flowOutputs = d.FlowOutputs,
            inputs = d.Inputs.Select(Socket).ToArray(), outputs = d.Outputs.Select(Socket).ToArray(),
            options = d.Options.Select(o => new { o.Name, value = GraphEdits.ParseJson(o.DefaultJson), o.Choices, description = o.Description.Length > 0 ? o.Description : null }).ToArray()
        };

        private static object Socket(ValueSocket s) => new
        {
            s.Name, type = GraphLinks.Name(s.Type), generic = s.Generic ? true : (bool?)null,
            value = s.DefaultJson is { } json ? GraphEdits.ParseJson(json) : (JsonElement?)null, s.Choices,
            description = s.Description.Length > 0 ? s.Description : null
        };

        [McpServerTool(ReadOnly = true), Description("The node graphs of the level, how many objects run each, and the variables that objects can set. Also the ready-made graphs, which attach_graph adds to the level.")]
        public Task<string> list_graphs() => Do(() => new
        {
            graphs = Level.Graphs.Keys.Select(path =>
            {
                try
                {
                    var graph = LevelGraphs.Read(Level, path)!;
                    return new
                    {
                        name = GraphName(path), description = (string?)graph.Description, nodes = graph.Nodes.Count, objects = scene.GraphUsers(path),
                        variables = graph.Variables.Where(v => v.Exposed).ToDictionary(v => v.Name, v => v.Value ?? GraphEdits.DefaultOf(v.Type)),
                        errors = GraphValidator.Validate(graph, scene.Nodes).Count(p => p.IsError)
                    };
                }
                catch (JsonException ex)
                {
                    return new { name = GraphName(path), description = (string?)ex.Message, nodes = 0, objects = scene.GraphUsers(path), variables = new Dictionary<string, JsonElement>(), errors = 1 };
                }
            }).ToArray(),
            readyMade = LevelGraphs.BuiltIn.Where(p => !Level.Graphs.ContainsKey(p)).Select(GraphName).ToArray()
        });

        [McpServerTool(ReadOnly = true), Description("A whole graph as JSON, in the form write_graph takes, with its problems.")]
        public Task<string> read_graph(string graph) => Do(() =>
        {
            var path = FindGraph(graph);
            return new { graph = GraphEdits.ParseJson(LevelGraphs.Read(Level, path)!.ToJson()), problems = Problems(path) };
        });

        [McpServerTool, Description("""
            Makes a graph, or replaces the whole of one. Content: {"description", "variables": [{"name", "type", "value", "exposed": true}], "nodes": [...]}.
            A node: {"id": "open", "type": "object/rotateTo", "config": {option: value}, "inputs": {socket: {"value": 1.5} or {"link": {"node": id, "socket": output}}}, "flows": {flow output: {"node": id, "socket": "in"}}, "comment"}.
            A flow starts at an event node and follows 'flows'. Values are linked at the input that takes them. Types of values: Bool, Int, Float, Float2, Float3, Float4, String, Object (an id, or "" for the object the graph is on). Nodes without a 'position' are arranged. It's kept with problems too, but only runs without errors.
            """)]
        public Task<string> write_graph(string name, JsonElement content) => Do(() =>
        {
            var path = GraphPath(name);
            var given = NodeOf(content) as JsonObject ?? throw new ArgumentException("Content is a JSON object with 'nodes' and 'variables'.");
            given["name"] = GraphName(path);
            var arranges = given["nodes"] is JsonArray nodes && nodes.Any(n => n?["position"] is null);
            var graph = ScriptGraph.Parse(given.ToJsonString());
            if (graph.Nodes.Select(n => n.Id).Distinct().Count() != graph.Nodes.Count) throw new ArgumentException("Two nodes have the same id.");
            return PutGraph(path, Level.Graphs.ContainsKey(path) ? $"Change graph {GraphName(path)}" : $"Add graph {GraphName(path)}", arranges ? Arrange(graph) : graph);
        });

        [McpServerTool, Description("""
            Makes small changes to a graph, in order and as one edit. Each has an 'op':
            {"op":"add","node":{...as in write_graph, id optional}}, {"op":"remove","nodes":[ids]}, {"op":"connect","from":"node.socket","to":"node.socket"} for a flow or a value, {"op":"disconnect","at":"node.socket"},
            {"op":"set","at":"node.input","value":v} (null for the default), {"op":"option","at":"node.option","value":v}, {"op":"comment","node":id,"text":t}, {"op":"move","nodes":[ids],"by":[x,y]}, {"op":"arrange"},
            {"op":"variable","name":n,"type":t,"value":v,"exposed":b,"rename":newName} adds or changes one, {"op":"removeVariable","name":n}, {"op":"describe","text":t}.
            """)]
        public Task<string> edit_graph(string graph, Dictionary<string, JsonElement>[] edits) => Do(() =>
        {
            var path = FindGraph(graph);
            var next = LevelGraphs.Read(Level, path)!;
            var added = new List<string>();
            var renamed = new List<(string From, string To)>();
            var i = 0;
            try
            {
                foreach (var edit in Items(edits))
                {
                    next = Apply(next, edit, added, renamed);
                    i++;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException or FormatException)
            {
                throw new ArgumentException($"Edit {i + 1} of {edits.Length}: {ex.Message} Nothing was changed.");
            }
            return PutGraph(path, $"Change graph {GraphName(path)}", next, added, renamed);
        });

        [McpServerTool(ReadOnly = true), Description("The problems of a graph, or of every graph in the level. A graph with an error doesn't run.")]
        public Task<string> validate_graphs(string? graph = null) => Do(() =>
            (graph is null ? [.. Level.Graphs.Keys] : new[] { FindGraph(graph) }).ToDictionary(GraphName, Problems));

        [McpServerTool, Description("Gives a graph another name. The objects that run it go on running it.")]
        public Task<string> rename_graph(string graph, string name) => Do(() =>
        {
            var (path, to) = (FindGraph(graph), GraphPath(name));
            if (Level.Graphs.ContainsKey(to)) throw new ArgumentException($"There's already a graph '{GraphName(to)}'.");
            return new { edit = Commit($"Rename graph {GraphName(path)}", [scene.RenameGraph(path, to)]), graph = GraphName(to) };
        });

        [McpServerTool, Description("Deletes graphs. One that objects still run is only deleted with 'evenIfUsed', which takes it off them.")]
        public Task<string> delete_graphs(string[] graphs, bool evenIfUsed = false) => Do(() =>
        {
            var paths = graphs.Select(FindGraph).Distinct().ToArray();
            foreach (var path in paths)
                if (!evenIfUsed && scene.GraphUsers(path) is > 0 and var users)
                    throw new ArgumentException($"{users} objects run '{GraphName(path)}'. Detach it first, or set evenIfUsed.");
            return new { edit = Commit($"Delete {paths.Length} graphs", [.. paths.Select(scene.DeleteGraph)]), deleted = paths.Select(GraphName).ToArray() };
        });

        [McpServerTool, Description("Makes objects run a graph, with start values for its exposed variables. An object that has the graph already gets the new values and keeps the others; 'again' adds it a second time instead. Also adds a ready-made graph, such as 'door' or 'lantern', to the level.")]
        public Task<string> attach_graph(Guid[] ids, string graph, Dictionary<string, JsonElement>? variables = null, bool enabled = true, bool again = false) => Do(() =>
        {
            var objects = ObjectsOf(ids);
            var steps = new List<IUndoCommand>();
            var path = GraphPath(graph);
            var addedBuiltIn = false;
            if (!Level.Graphs.ContainsKey(path) && LevelGraphs.BuiltIn.Contains(path))
            {
                LevelGraphs.AddBuiltIn(Level, path);
                addedBuiltIn = true;
                steps.Add(new GraphFileCommand(scene._runtime, path, $"Add graph {GraphName(path)}", null, Level.Graphs[path]));
            }
            try
            {
                path = FindGraph(graph);
                var known = LevelGraphs.Read(Level, path)!.Variables;
                foreach (var (name, value) in variables ?? [])
                {
                    if (known.Find(v => v.Name == name) is not { Exposed: true } variable)
                        throw new ArgumentException($"'{GraphName(path)}' has no exposed variable '{name}'. It has: {string.Join(", ", known.Where(v => v.Exposed).Select(v => v.Name))}.");
                    if (!GraphValue.TryRead(value, variable.Type, out _)) throw new ArgumentException($"'{name}' takes a {variable.Type}, not {value.GetRawText()}.");
                }
            }
            catch
            {
                if (addedBuiltIn) Level.Graphs.Remove(path);
                throw;
            }
            var changes = objects.Select(obj =>
            {
                var at = again ? -1 : obj.Graphs.ToList().FindIndex(g => g.Graph == path);
                var values = at < 0 ? [] : new Dictionary<string, JsonElement>(obj.Graphs[at].Variables);
                foreach (var (name, value) in variables ?? []) values[name] = value.Clone();
                var reference = new LevelGraphRef { Graph = path, Enabled = enabled, Variables = values };
                return scene.ApplyObjectGraphs(obj, at < 0 ? [.. obj.Graphs, reference] : With(obj.Graphs, at, reference));
            }).ToArray();
            steps.Add(new ObjectsEditCommand(scene._runtime, $"Add graph {GraphName(path)}", changes));
            return new { edit = Commit($"Add graph {GraphName(path)} to {changes.Length} objects", steps), objects = changes.Length };
        });

        [McpServerTool, Description("Takes a graph off objects, or all their graphs when none is named.")]
        public Task<string> detach_graph(Guid[] ids, string? graph = null) => Do(() =>
        {
            // One that the level doesn't have any more can still be on an object.
            var path = graph is null ? null : GraphPath(graph);
            var changes = ObjectsOf(ids).Where(o => o.Graphs.Any(g => path is null || g.Graph == path))
                .Select(o => scene.ApplyObjectGraphs(o, path is null ? [] : [.. o.Graphs.Where(g => g.Graph != path)])).ToArray();
            return changes.Length == 0
                ? throw new ArgumentException("None of these objects has it.")
                : new { edit = Commit($"Remove graphs from {changes.Length} objects", [new ObjectsEditCommand(scene._runtime, "Remove graphs", changes)]), objects = changes.Length };
        });

        // Of real time, which the window stands still for.
        private const double MostGraphSeconds = 10;

        [McpServerTool, Description("Runs the level's graphs for a number of seconds in one step, optionally pressing E on objects ('interact') and reporting poses, visibility, lights, variables and errors of objects ('watch'), and the texts and sounds of all, each with the second it came at. Puts everything back afterwards without moving the user's view. Refuses while the user is walking or simulating.")]
        public Task<string> run_graphs([Description("Up to 600. It stops early, and says so, when that takes more than 10 seconds of real time.")] float seconds = 1f, Guid[]? interact = null, Guid[]? watch = null,
            [Description("Move objects by physics too. Off, long runs are much faster.")] bool physics = true) => Do(() =>
        {
            if (scene._walk is not null || scene._simulating || scene.Scripts is not null)
                throw new InvalidOperationException("Stop Walk or Simulate before running graphs.");
            if (!float.IsFinite(seconds) || seconds < 0f || seconds > 600f)
                throw new ArgumentException("'seconds' must be between 0 and 600.");
            var interactObjects = interact is { Length: > 0 } ? ObjectsOf(interact) : [];
            var watchIds = watch is { Length: > 0 }
                ? [.. ObjectsOf(watch).Select(o => o.Id)]
                : interactObjects.Select(o => o.Id).ToArray();
            var runtime = scene._runtime;
            var logs = new List<object>();
            var texts = new List<object>();
            var sounds = new List<object>();
            var ran = 0f;
            var interacted = new Dictionary<Guid, bool>();
            const float dt = 1f / 60f;
            runtime.MoveObjects = true;
            try
            {
                using var host = new ScriptHost(runtime, scene.Nodes);
                host.Logged += (id, text) => logs.Add(new { id, text, at = MathF.Round(ran, 2) });
                host.TextShown += (text, duration) => texts.Add(new { text, seconds = duration, at = MathF.Round(ran, 2) });
                host.SoundPlayed += (id, clip) => sounds.Add(new { id, clip, at = MathF.Round(ran, 2) });
                host.Update(0f);
                foreach (var obj in interactObjects) interacted[obj.Id] = host.Interact(obj.Id);
                var started = Stopwatch.GetTimestamp();
                while (seconds - ran > 1e-4f && Stopwatch.GetElapsedTime(started).TotalSeconds < MostGraphSeconds)
                {
                    var step = MathF.Min(dt, seconds - ran);
                    if (physics) runtime.Physics?.Update(step, []);
                    ran += step;
                    host.Update(step);
                }
                var watched = watchIds.Select(id =>
                {
                    var obj = runtime.FindObject(id)!.Data;
                    var pose = runtime.PoseOf(id)!.Value;
                    var light = runtime.LightOverrideOf(id);
                    var graphs = new Dictionary<string, Dictionary<string, JsonElement>>();
                    for (var i = 0; i < obj.Graphs.Count; i++)
                    {
                        var reference = obj.Graphs[i];
                        if (!reference.Enabled || LevelGraphs.Read(Level, reference.Graph) is not { Variables.Count: > 0 } parsed) continue;
                        var watchedGraph = host.Watch(id, i);
                        if (!watchedGraph.IsRunning && watchedGraph.Error is null) continue;
                        var values = new Dictionary<string, JsonElement>();
                        foreach (var variable in parsed.Variables)
                            if (watchedGraph.Variable(variable.Name) is { } live)
                                values[variable.Name] = live.ToJson();
                        var key = graphs.ContainsKey(GraphName(reference.Graph)) ? $"{GraphName(reference.Graph)}#{i + 1}" : GraphName(reference.Graph);
                        graphs[key] = values;
                    }
                    host.StopWatching();
                    return new
                    {
                        id,
                        obj.Name,
                        position = pose.Position,
                        rotation = EulerAngles.FromMatrix(Matrix3.CreateFromQuaternion(pose.Rotation)),
                        visible = runtime.IsObjectVisible(id),
                        light = light == default ? null : new { on = light.On, intensity = light.Intensity, color = light.Color },
                        variables = graphs.Count > 0 ? graphs : null
                    };
                }).ToArray();
                var errors = host.Errors.Select(e => new { objectId = e.ObjectId, e.ObjectName, graph = GraphName(e.Graph), e.Node, e.Message }).ToArray();
                return new
                {
                    seconds = MathF.Round(ran, 2),
                    stoppedEarly = seconds - ran > 1e-4f ? "It took too long. Ask for fewer seconds, or leave physics out." : null,
                    interacted = interactObjects.Length > 0 ? interacted : null,
                    watched,
                    logs = logs.Count > 0 ? logs : null,
                    texts = texts.Count > 0 ? texts : null,
                    sounds = sounds.Count > 0 ? sounds : null,
                    errors
                };
            }
            finally
            {
                runtime.MoveObjects = false;
                runtime.Update(0f);
            }
        });

        // ---------------------------------------------------------------- pieces

        private string FindGraph(string graph) => GraphPath(graph) is var path && Level.Graphs.ContainsKey(path)
            ? path
            : throw new ArgumentException($"There's no graph '{graph}'. The level has: {string.Join(", ", Level.Graphs.Keys.Select(GraphName))}.");

        private LevelObject[] ObjectsOf(Guid[] ids) =>
            [.. ids.Distinct().Select(id => scene._runtime.FindObject(id)?.Data ?? throw new ArgumentException($"There's no object {id}."))];

        private object[] Problems(string path)
        {
            try
            {
                return [.. GraphValidator.Validate(LevelGraphs.Read(Level, path)!, scene.Nodes).Select(p => new { node = p.NodeId, at = p.Socket, p.Message, error = p.IsError })];
            }
            catch (JsonException ex)
            {
                return [new { node = (string?)null, at = (string?)null, ex.Message, error = true }];
            }
        }

        private object PutGraph(string path, string description, ScriptGraph graph, List<string>? added = null, List<(string From, string To)>? renamed = null)
        {
            var steps = new List<IUndoCommand> { scene.PutGraph(path, description, graph) };
            foreach (var (from, to) in renamed ?? []) scene.RenameOnObjects(steps, description, path, from, to);
            return new { edit = Commit(description, steps), graph = GraphName(path), added = added is { Count: > 0 } ? added : null, problems = Problems(path) };
        }

        // Close enough to what the canvas measures, which isn't there when no graph is open.
        private ScriptGraph Arrange(ScriptGraph graph) => GraphEdits.Arrange(graph, node =>
            GraphNodeBox.Build(node, scene.Nodes.Resolve(graph, node), (text, size) => text.Length * size * 0.52f, id => id.Length == 0 ? "This object" : "Another object").Size);

        private ScriptGraph Apply(ScriptGraph graph, JsonObject edit, List<string> added, List<(string From, string To)> renamed)
        {
            switch (Text("op"))
            {
                case "add":
                {
                    var given = edit["node"] as JsonObject ?? throw new ArgumentException("'node' is missing.");
                    var type = given["type"]?.GetValue<string>() ?? throw new ArgumentException("The node has no 'type'.");
                    var isPlaced = given["position"] is not null;
                    var id = given["id"]?.GetValue<string>() ?? GraphEdits.FreeId([.. graph.Nodes.Select(n => n.Id)], type);
                    if (graph.FindNode(id) is not null) throw new ArgumentException($"There's already a node '{id}'.");
                    var copy = given.DeepClone();
                    copy["id"] = id;
                    var node = ScriptGraph.Parse(new JsonObject { ["nodes"] = new JsonArray(copy) }.ToJsonString()).Nodes[0];
                    // Right of the others until it's arranged.
                    if (!isPlaced && graph.Nodes.Count > 0)
                        node = node with { Position = [graph.Nodes.Max(n => n.At().X) + 240f, graph.Nodes[^1].At().Y] };
                    added.Add(id);
                    return graph with { Nodes = [.. graph.Nodes, node] };
                }
                case "remove":
                    return GraphEdits.Delete(graph, Ids());
                case "connect":
                {
                    var (from, output) = Split("from");
                    var (to, input) = Split("to");
                    var source = Definition(from);
                    var target = Definition(to);
                    if (source.FlowOutputs.Contains(output) && target.FlowInputs.Contains(input)) return GraphEdits.Connect(graph, from, output, to, input, true);
                    var start = source.Outputs.FirstOrDefault(s => s.Name == output) ??
                                throw new ArgumentException($"'{from}' has no output '{output}'. It has: {string.Join(", ", source.FlowOutputs.Concat(source.Outputs.Select(s => s.Name)))}.");
                    var end = target.Inputs.FirstOrDefault(s => s.Name == input) ??
                              throw new ArgumentException($"'{to}' has no input '{input}'. It has: {string.Join(", ", target.FlowInputs.Concat(target.Inputs.Select(s => s.Name)))}.");
                    var a = new LinkEnd(from, output, false, true, start.Type);
                    var b = new LinkEnd(to, input, false, false, end.Type);
                    return GraphLinks.TryLink(scene.Nodes, graph, a, b, out var linked) ? linked : throw new ArgumentException($"{GraphLinks.WhyNot(a, b)}.");
                }
                case "disconnect":
                {
                    var (node, socket) = Split("at");
                    var definition = Definition(node);
                    var isFlow = definition.FlowInputs.Contains(socket) || definition.FlowOutputs.Contains(socket) || graph.FindNode(node)!.Flows.ContainsKey(socket);
                    var isOutput = isFlow ? !definition.FlowInputs.Contains(socket) : definition.Outputs.Any(s => s.Name == socket) && !graph.FindNode(node)!.Inputs.ContainsKey(socket);
                    return GraphEdits.Disconnect(graph, node, socket, isFlow, isOutput);
                }
                case "set":
                {
                    var (node, input) = Split("at");
                    var definition = Definition(node);
                    if (definition.Inputs.All(s => s.Name != input))
                        throw new ArgumentException($"'{node}' has no input '{input}'. It has: {string.Join(", ", definition.Inputs.Select(s => s.Name))}.");
                    return GraphEdits.SetValue(graph, node, input, Value());
                }
                case "option":
                {
                    var (node, option) = Split("at");
                    var definition = Definition(node);
                    if (definition.Options.All(o => o.Name != option))
                        throw new ArgumentException($"'{node}' has no option '{option}'. It has: {string.Join(", ", definition.Options.Select(o => o.Name))}.");
                    return GraphEdits.SetOption(graph, node, option, Value() ?? throw new ArgumentException("'value' is missing."));
                }
                case "comment":
                    return GraphEdits.SetComment(graph, Known(Text("node")).Id, edit["text"]?.GetValue<string>());
                case "move":
                    var by = edit["by"].Deserialize<Vector2>(McpJson.Options);
                    return GraphEdits.Move(graph, Ids(), by);
                case "arrange":
                    return Arrange(graph);
                case "describe":
                    return graph with { Description = Text("text") };
                case "removeVariable":
                    return GraphEdits.SetVariable(graph, Variable(Text("name")).Name, null);
                case "variable":
                {
                    var name = Text("name");
                    if (graph.Variables.All(v => v.Name != name))
                        graph = graph with { Variables = [.. graph.Variables, new GraphVariable { Name = name, Exposed = true }] };
                    var variable = Variable(name);
                    if (edit["type"] is { } type)
                        variable = variable with
                        {
                            Type = NodeRegistry.TryParseType(type.GetValue<string>(), out var parsed)
                                ? parsed
                                : throw new ArgumentException($"'type' is one of {string.Join(", ", Enum.GetNames<GraphValueType>())}.")
                        };
                    if (Value() is { } value) variable = variable with { Value = value };
                    if (variable.Value is { } start && !GraphValue.TryRead(start, variable.Type, out _))
                        throw new ArgumentException($"'{name}' takes a {variable.Type}, not {start.GetRawText()}.");
                    if (edit["exposed"] is { } exposed) variable = variable with { Exposed = exposed.GetValue<bool>() };
                    if (edit["rename"] is { } rename)
                    {
                        variable = variable with { Name = rename.GetValue<string>() };
                        if (graph.Variables.Exists(v => v.Name == variable.Name)) throw new ArgumentException($"There's already a variable '{variable.Name}'.");
                        renamed.Add((name, variable.Name));
                    }
                    return GraphEdits.SetVariable(graph, name, variable);
                }
                case var op:
                    throw new ArgumentException($"There's no op '{op}'.");
            }

            string Text(string field) => edit[field]?.GetValue<string>() ?? throw new ArgumentException($"'{field}' is missing.");
            JsonElement? Value() => edit["value"] is { } value ? GraphEdits.ParseJson(value.ToJsonString()) : null;
            GraphNode Known(string id) => graph.FindNode(id) ?? throw new ArgumentException($"There's no node '{id}'. The graph has: {string.Join(", ", graph.Nodes.Select(n => n.Id))}.");
            GraphVariable Variable(string name) => graph.Variables.Find(v => v.Name == name) ?? throw new ArgumentException($"There's no variable '{name}'.");
            NodeDefinition Definition(string id) => scene.Nodes.Resolve(graph, Known(id)) ?? throw new ArgumentException($"Node '{id}' has an unknown type '{Known(id).Type}'.");

            HashSet<string> Ids() => [.. (edit["nodes"] as JsonArray ?? throw new ArgumentException("'nodes' is missing.")).Select(n => Known(n!.GetValue<string>()).Id)];

            (string Node, string Socket) Split(string field)
            {
                var text = Text(field);
                var dot = text.LastIndexOf('.');
                return dot > 0 ? (Known(text[..dot]).Id, text[(dot + 1)..]) : throw new ArgumentException($"'{field}' is \"node.socket\", such as \"branch.condition\".");
            }
        }
    }
}
