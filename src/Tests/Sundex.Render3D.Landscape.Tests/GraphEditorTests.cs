using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Editor.Graphs;
using Sundex.Scripting;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class GraphEditorTests
{
    private readonly NodeRegistry _nodes = new();

    [Fact]
    public void FreeId_StripsCategoryAndIncrementsWhenTaken()
    {
        HashSet<string> taken = ["rotateTo", "rotateTo2"];
        Assert.Equal("rotateTo3", GraphEdits.FreeId(taken, "object/rotateTo"));
        Assert.Equal("onInteract", GraphEdits.FreeId(taken, "event/onInteract"));
    }

    [Fact]
    public void Add_PopulatesDefaultOptionsAndFirstVariable()
    {
        var graph = new ScriptGraph
        {
            Name = "test",
            Variables = [new GraphVariable { Name = "speed", Type = GraphValueType.Float, Value = GraphEdits.ParseJson("5") }]
        };
        var withVar = GraphEdits.Add(graph, _nodes.Find("variable/get")!, new Vector2(12.6f, -4.4f), out var varId);
        var varNode = withVar.FindNode(varId)!;
        Assert.Equal("speed", GraphEdits.Shown(varNode.Config["variable"]));
        Assert.Equal([13f, -4f], varNode.Position);

        var withAdd = GraphEdits.Add(withVar, _nodes.Find("math/add")!, new Vector2(100f, 50f), out var addId);
        Assert.Equal("float", GraphEdits.Shown(withAdd.FindNode(addId)!.Config["type"]));
    }

    [Fact]
    public void Move_OnlyMovesSelectedNodesAndReturnsSameGraphOnZero()
    {
        var graph = new ScriptGraph
        {
            Name = "move",
            Nodes =
            [
                new GraphNode { Id = "a", Type = "event/onStart", Position = [10f, 20f] },
                new GraphNode { Id = "b", Type = "debug/log", Position = [50f, 60f] }
            ]
        };
        Assert.Same(graph, GraphEdits.Move(graph, new HashSet<string> { "a" }, Vector2.Zero));
        var moved = GraphEdits.Move(graph, new HashSet<string> { "a" }, new Vector2(5.4f, -3.6f));
        Assert.Equal([15f, 16f], moved.FindNode("a")!.Position);
        Assert.Equal([50f, 60f], moved.FindNode("b")!.Position);
    }

    [Fact]
    public void ConnectDisconnectDelete_ManageLinksAndPreserveLiteralValues()
    {
        var graph = new ScriptGraph
        {
            Name = "links",
            Nodes =
            [
                new GraphNode { Id = "start", Type = "event/onStart" },
                new GraphNode { Id = "log1", Type = "debug/log" },
                new GraphNode { Id = "log2", Type = "debug/log" },
                new GraphNode { Id = "join", Type = "math/joinText" }
            ]
        };
        graph = GraphEdits.SetValue(graph, "log1", "text", GraphEdits.Text("fallback"));
        graph = GraphEdits.Connect(graph, "start", "out", "log1", "in", flow: true);
        graph = GraphEdits.Connect(graph, "join", "value", "log1", "text", flow: false);
        Assert.Equal(new GraphLink("log1", "in"), graph.FindNode("start")!.Flows["out"]);
        Assert.Equal(new GraphLink("join", "value"), graph.FindNode("log1")!.Inputs["text"].Link);

        // Disconnecting a value link restores the literal value typed earlier.
        var unlinked = GraphEdits.Disconnect(graph, "log1", "text", flow: false, output: false);
        Assert.Null(unlinked.FindNode("log1")!.Inputs["text"].Link);
        Assert.Equal("fallback", GraphEdits.Shown(unlinked.FindNode("log1")!.Inputs["text"].Value!.Value));

        // Disconnecting an output value cuts incoming links on downstream nodes.
        var cutOutput = GraphEdits.Disconnect(graph, "join", "value", flow: false, output: true);
        Assert.Null(cutOutput.FindNode("log1")!.Inputs["text"].Link);
        Assert.Equal("fallback", GraphEdits.Shown(cutOutput.FindNode("log1")!.Inputs["text"].Value!.Value));

        // Disconnecting a flow input cuts upstream flow links targeting it.
        var cutFlowIn = GraphEdits.Disconnect(graph, "log1", "in", flow: true, output: false);
        Assert.DoesNotContain("out", cutFlowIn.FindNode("start")!.Flows.Keys);

        // Deleting a node removes both flow and value links pointing to it while preserving literals.
        var deleted = GraphEdits.Delete(graph, new HashSet<string> { "join", "log2" });
        Assert.Null(deleted.FindNode("join"));
        Assert.Null(deleted.FindNode("log2"));
        Assert.Null(deleted.FindNode("log1")!.Inputs["text"].Link);
        Assert.Equal("fallback", GraphEdits.Shown(deleted.FindNode("log1")!.Inputs["text"].Value!.Value));
    }

    [Fact]
    public void SetValueOptionComment_UpdateAndClearCleanly()
    {
        var graph = new ScriptGraph
        {
            Name = "fields",
            Nodes = [new GraphNode { Id = "log", Type = "debug/log" }]
        };
        graph = GraphEdits.SetValue(graph, "log", "text", GraphEdits.Text("hi"));
        Assert.Equal("hi", GraphEdits.Shown(graph.FindNode("log")!.Inputs["text"].Value!.Value));
        graph = GraphEdits.SetValue(graph, "log", "text", null);
        Assert.DoesNotContain("text", graph.FindNode("log")!.Inputs.Keys);

        graph = GraphEdits.SetOption(graph, "log", "custom", GraphEdits.Text("abc"));
        Assert.Equal("abc", GraphEdits.Shown(graph.FindNode("log")!.Config["custom"]));

        graph = GraphEdits.SetComment(graph, "log", "  hello  ");
        Assert.Equal("hello", graph.FindNode("log")!.Comment);
        graph = GraphEdits.SetComment(graph, "log", "   ");
        Assert.Null(graph.FindNode("log")!.Comment);
    }

    [Fact]
    public void CopyAndPaste_RemapsInternalLinksAndDropsExternalOnes()
    {
        var graph = new ScriptGraph
        {
            Name = "copy",
            Nodes =
            [
                new GraphNode { Id = "ext", Type = "event/onStart", Position = [0f, 0f], Flows = new() { ["out"] = new("a", "in") } },
                new GraphNode { Id = "a", Type = "debug/log", Position = [100f, 10f], Flows = new() { ["out"] = new("b", "in") } },
                new GraphNode { Id = "src", Type = "math/joinText", Position = [100f, 80f] },
                new GraphNode
                {
                    Id = "b",
                    Type = "debug/log",
                    Position = [240f, 10f],
                    Inputs = new() { ["text"] = new() { Link = new("src", "value") } }
                }
            ]
        };

        // Copy a and b, leaving out ext and src.
        var clip = GraphEdits.Copy(graph, new HashSet<string> { "a", "b" });
        Assert.True(GraphEdits.TryReadCopy(clip, out var copied));
        Assert.Equal(2, copied.Count);
        Assert.False(GraphEdits.TryReadCopy("not json", out _));
        Assert.False(GraphEdits.TryReadCopy("{}", out _));

        var pasted = GraphEdits.Paste(graph, copied, new Vector2(30f, 40f), out var added);
        Assert.Equal(2, added.Count);
        Assert.Equal(6, pasted.Nodes.Count);
        var newNodes = pasted.Nodes.Where(n => added.Contains(n.Id)).ToList();
        var pastedA = newNodes.Single(n => n.Flows.ContainsKey("out"));
        var pastedB = newNodes.Single(n => !n.Flows.ContainsKey("out"));
        Assert.Equal(pastedB.Id, pastedA.Flows["out"].Node);
        Assert.DoesNotContain("text", pastedB.Inputs.Keys);
        Assert.Equal([130f, 50f], pastedA.Position);
        Assert.Equal([270f, 50f], pastedB.Position);
    }

    [Fact]
    public void Variables_AddRenameAndRemoveUpdateNodes()
    {
        var graph = new ScriptGraph { Name = "vars" };
        graph = GraphEdits.AddVariable(graph, out var first);
        Assert.Equal("value", first);
        graph = GraphEdits.Add(graph, _nodes.Find("variable/get")!, Vector2.Zero, out var getter);
        graph = GraphEdits.Add(graph, _nodes.Find("variable/set")!, Vector2.Zero, out var setter);

        var renamed = GraphEdits.SetVariable(graph, "value", graph.Variables[0] with { Name = "count" });
        Assert.Equal("count", renamed.Variables[0].Name);
        Assert.Equal("count", GraphEdits.Shown(renamed.FindNode(getter)!.Config["variable"]));
        Assert.Equal("count", GraphEdits.Shown(renamed.FindNode(setter)!.Config["variable"]));

        var removed = GraphEdits.SetVariable(renamed, "count", null);
        Assert.Empty(removed.Variables);
    }

    [Fact]
    public void Arrange_PlacesDownstreamNodesToTheRightAndHandlesCycles()
    {
        var graph = new ScriptGraph
        {
            Name = "cycle",
            Nodes =
            [
                new GraphNode { Id = "start", Type = "event/onStart", Flows = new() { ["out"] = new("mid", "in") } },
                new GraphNode { Id = "mid", Type = "debug/log", Flows = new() { ["out"] = new("end", "in") } },
                new GraphNode { Id = "end", Type = "debug/log", Flows = new() { ["out"] = new("mid", "in") } }
            ]
        };
        var arranged = GraphEdits.Arrange(graph, _ => new Vector2(140f, 60f));
        Assert.True(arranged.FindNode("start")!.At().X < arranged.FindNode("mid")!.At().X);
        Assert.True(arranged.FindNode("mid")!.At().X < arranged.FindNode("end")!.At().X);
    }

    [Fact]
    public void TryReadAndShown_HandleAllGraphValueTypes()
    {
        Assert.True(GraphEdits.TryRead(GraphValueType.Bool, "true", out var b));
        Assert.Equal("true", GraphEdits.Shown(b));
        Assert.False(GraphEdits.TryRead(GraphValueType.Bool, "yes", out _));

        Assert.True(GraphEdits.TryRead(GraphValueType.Int, "42", out var whole));
        Assert.Equal("42", GraphEdits.Shown(whole));
        Assert.False(GraphEdits.TryRead(GraphValueType.Int, "3.5", out _));

        Assert.True(GraphEdits.TryRead(GraphValueType.Float3, "1, 2.5, -3", out var vec));
        Assert.Equal("1, 2.5, -3", GraphEdits.Shown(vec));

        // Single number fills the whole vector.
        Assert.True(GraphEdits.TryRead(GraphValueType.Float3, "2", out var splat));
        Assert.Equal("2, 2, 2", GraphEdits.Shown(splat));
        Assert.False(GraphEdits.TryRead(GraphValueType.Float3, "1, 2", out _));
        Assert.False(GraphEdits.TryRead(GraphValueType.Float, "NaN", out _));

        Assert.True(GraphEdits.TryRead(GraphValueType.String, "hello", out var str));
        Assert.Equal("hello", GraphEdits.Shown(str));
    }

    [Fact]
    public void GraphLinks_TryLinkConnectsFlowsConvertsValuesAndRejectsMismatches()
    {
        var graph = new ScriptGraph
        {
            Name = "link-rules",
            Nodes =
            [
                new GraphNode { Id = "start", Type = "event/onStart" },
                new GraphNode { Id = "log", Type = "debug/log" },
                new GraphNode { Id = "intAdd", Type = "math/add", Config = new() { ["type"] = GraphEdits.Text("int") } },
                new GraphNode { Id = "rot", Type = "object/rotateTo" }
            ]
        };

        var flowOut = new LinkEnd("start", "out", Flow: true, Output: true, default);
        var flowIn = new LinkEnd("log", "in", Flow: true, Output: false, default);
        Assert.True(GraphLinks.TryLink(_nodes, graph, flowIn, flowOut, out var linkedFlow));
        Assert.Equal(new GraphLink("log", "in"), linkedFlow.FindNode("start")!.Flows["out"]);

        // Int converts to Float on RotateTo.seconds.
        var intOut = new LinkEnd("intAdd", "value", Flow: false, Output: true, GraphValueType.Int);
        var secIn = new LinkEnd("rot", "seconds", Flow: false, Output: false, GraphValueType.Float);
        Assert.True(GraphLinks.TryLink(_nodes, graph, intOut, secIn, out var linkedConv));
        Assert.Equal(new GraphLink("intAdd", "value"), linkedConv.FindNode("rot")!.Inputs["seconds"].Link);

        // Self-link, flow-to-value, and same-direction are rejected with plain reasons.
        Assert.False(GraphLinks.TryLink(_nodes, graph, flowOut, flowOut, out _));
        Assert.Contains("itself", GraphLinks.WhyNot(flowOut, flowOut));
        Assert.False(GraphLinks.TryLink(_nodes, graph, flowOut, secIn, out _));
        Assert.Contains("flow links to a flow", GraphLinks.WhyNot(flowOut, secIn));
        var otherOut = new LinkEnd("log", "out", Flow: true, Output: true, default);
        Assert.False(GraphLinks.TryLink(_nodes, graph, flowOut, otherOut, out _));
        Assert.Contains("Both", GraphLinks.WhyNot(flowOut, otherOut));
        var vecIn = new LinkEnd("rot", "rotation", Flow: false, Output: false, GraphValueType.Float3);
        Assert.Contains("float3", GraphLinks.WhyNot(intOut, vecIn));
    }

    [Fact]
    public void GraphLinks_RetypesUnlinkedGenericNodeAndStopsOnceLinked()
    {
        var graph = new ScriptGraph
        {
            Name = "generic",
            Nodes =
            [
                new GraphNode { Id = "vec", Type = "math/makeVector3" },
                new GraphNode
                {
                    Id = "add",
                    Type = "math/add",
                    Config = new() { ["type"] = GraphEdits.Text("float") },
                    Inputs = new() { ["a"] = new() { Value = JsonSerializer.SerializeToElement(5f) } }
                },
                new GraphNode { Id = "num", Type = "math/length" }
            ]
        };

        var vecOut = new LinkEnd("vec", "value", Flow: false, Output: true, GraphValueType.Float3);
        var addA = new LinkEnd("add", "a", Flow: false, Output: false, GraphValueType.Float);
        Assert.True(GraphLinks.TryLink(_nodes, graph, vecOut, addA, out var retyped));
        Assert.Equal("float3", GraphEdits.Shown(retyped.FindNode("add")!.Config["type"]));
        Assert.Null(retyped.FindNode("add")!.Inputs["a"].Value);
        Assert.Equal(new GraphLink("vec", "value"), retyped.FindNode("add")!.Inputs["a"].Link);

        // Once 'a' is linked as float3, linking a float to 'b' cannot retype 'add' back to float.
        var floatOut = new LinkEnd("num", "value", Flow: false, Output: true, GraphValueType.Float);
        var addB = new LinkEnd("add", "b", Flow: false, Output: false, GraphValueType.Float3);
        Assert.False(GraphLinks.TryLink(_nodes, retyped, floatOut, addB, out _));
    }

    [Fact]
    public void GraphLinks_TryLinkNewPicksExactTypeBeforeConvertible()
    {
        var graph = new ScriptGraph
        {
            Name = "new-link",
            Nodes = [new GraphNode { Id = "vec", Type = "math/makeVector3" }]
        };
        graph = GraphEdits.Add(graph, _nodes.Find("object/rotateTo")!, Vector2.Zero, out var rotId);
        var vecOut = new LinkEnd("vec", "value", Flow: false, Output: true, GraphValueType.Float3);
        Assert.True(GraphLinks.TryLinkNew(_nodes, graph, vecOut, rotId, out var linked));
        Assert.Equal(new GraphLink("vec", "value"), linked.FindNode(rotId)!.Inputs["rotation"].Link);
    }
}
