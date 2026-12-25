using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Scripting;

/// <summary>
///     What a node can reach while it runs: its sockets, the object its graph is on and the running level. It belongs to
///     the graph, so use it only in the node's method and not later.
/// </summary>
public sealed class NodeContext
{
    private readonly GraphInstance _graph;

    internal NodeContext(GraphInstance graph) => _graph = graph;

    /// <summary>What a node that goes on over time yields to stop early, without going on with "done".</summary>
    public const float Cancelled = -1f;

    internal int Node { get; set; }

    /// <summary>The object that the graph is on.</summary>
    public Guid Self => _graph.Object;

    public ScriptHost Host => _graph.Host;

    /// <summary>The level as it runs. What a node changes there has to go through its overrides, so that it's taken back afterwards.</summary>
    public LevelRuntime Runtime => _graph.Host.Running;

    /// <summary>Seconds since the last frame.</summary>
    public float DeltaTime => _graph.Host.DeltaTime;

    /// <summary>The flow input the node was reached through, by its place in the definition.</summary>
    public int FlowInput { get; internal set; }

    public int FlowCount => _graph.Program.Nodes[Node].Flows.Length;

    /// <summary>A number the node keeps between runs. It starts at 0.</summary>
    public ref int State => ref _graph.State[Node];

    /// <summary>The value of an input.</summary>
    public GraphValue In(int index) => _graph.Inputs[_graph.Program.Nodes[Node].FirstInput + index];

    /// <summary>Works out an input again, after other nodes ran.</summary>
    public GraphValue Reread(int index) => _graph.Reread(Node, index);

    public GraphValue Option(int index) => _graph.Program.Nodes[Node].Options[index];

    /// <summary>Sets an output.</summary>
    public void Out(int index, GraphValue value) => _graph.SetOutput(Node, index, value);

    /// <summary>Runs what a flow output leads to, and comes back when that's finished.</summary>
    public void Run(int flow) => _graph.RunFlow(Node, flow);

    /// <summary>Stops the nodes of this graph that go on over time, or only the one at <paramref name="node" />.</summary>
    internal void Cancel(int? node) => _graph.Cancel(node);

    internal GraphValue Variable(string name) => _graph.Variables[_graph.Program.IndexOfVariable(name)];

    internal void SetVariable(string name, GraphValue value)
    {
        var index = _graph.Program.IndexOfVariable(name);
        _graph.Variables[index] = value.As(_graph.Program.Variables[index].Type);
    }

    internal void SendEvent(string name, string to, Guid target, string tag, GraphValue value) => Host.Send(name, to, _graph, target, tag, value);

    internal void SetHint(string hint) => _graph.Hint = hint;
}
