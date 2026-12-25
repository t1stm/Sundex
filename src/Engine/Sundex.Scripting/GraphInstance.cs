using System.Text.Json;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Scripting;

/// <summary>A graph as one object runs it, with its own variables. <see cref="ScriptHost" /> makes and updates these.</summary>
internal sealed class GraphInstance
{
    /// <summary>How many nodes one flow may run before it counts as one that never ends.</summary>
    public const int NodeLimit = 10_000;

    private const int DepthLimit = 200;

    /// <summary>A node that goes on over time.</summary>
    private struct Latent
    {
        public int Node;
        public IEnumerator<float> Steps;
        public float Wait;
        public bool Finished;
    }

    private readonly NodeContext _context;
    private readonly List<Latent> _latents = [];

    // The evaluation each pure node last ran in. Within one, it runs once however many inputs read it.
    private readonly int[] _evaluated;
    private int _evaluation;
    private int _ran;
    private int _depth;

    public GraphInstance(ScriptHost host, Guid objectId, int index, LevelGraphRef reference, GraphProgram program)
    {
        Host = host;
        Object = objectId;
        Index = index;
        Reference = reference;
        Program = program;
        _context = new NodeContext(this);
        _evaluated = new int[program.Nodes.Length];
        State = new int[program.Nodes.Length];
        Inputs = [.. program.Inputs];
        Outputs = [.. program.Outputs];
        for (var n = 0; n < program.Nodes.Length; n++)
        {
            // An object that isn't set is the one the graph is on.
            ref readonly var node = ref program.Nodes[n];
            for (var i = 0; i < node.Inputs.Length; i++)
                if (node.Inputs[i] is { Node: -1, Type: GraphValueType.Object } && Inputs[node.FirstInput + i].Object == Guid.Empty)
                    Inputs[node.FirstInput + i] = objectId;
        }

        Variables = new GraphValue[program.Variables.Length];
        for (var i = 0; i < Variables.Length; i++)
        {
            var variable = program.Variables[i];
            Variables[i] = variable.Exposed && reference.Variables.TryGetValue(variable.Name, out var json)
                                            && GraphValue.TryRead(json, variable.Type, out var own)
                ? own
                : variable.Value;
            if (variable.Type == GraphValueType.Object && Variables[i].Object == Guid.Empty) Variables[i] = objectId;
        }
    }

    public ScriptHost Host { get; }
    public Guid Object { get; }

    /// <summary>Which of the object's graphs it is.</summary>
    public int Index { get; }

    public LevelGraphRef Reference { get; }
    public GraphProgram Program { get; }
    public GraphValue[] Inputs { get; }
    public GraphValue[] Outputs { get; }
    public GraphValue[] Variables { get; }
    public int[] State { get; }
    public string? Hint { get; set; }

    /// <summary>What went wrong. It doesn't run any more then.</summary>
    public ScriptError? Error { get; private set; }

    /// <summary>Whether it ended, by an error or because its object is gone.</summary>
    public bool Stopped { get; private set; }

    /// <summary>When each node last ran, by <see cref="ScriptHost.Seconds" />, while someone watches it.</summary>
    public double[]? LastRun { get; set; }

    /// <summary>Whether it was given its onStart.</summary>
    public bool Started { get; set; }

    /// <summary>Runs what follows an event node.</summary>
    public void Raise(int node, params ReadOnlySpan<GraphValue> outputs)
    {
        if (Stopped) return;
        for (var i = 0; i < outputs.Length; i++) SetOutput(node, i, outputs[i]);
        if (LastRun is not null) LastRun[node] = Host.Seconds;
        Guard(node, flow: 0);
    }

    /// <summary>Goes on with the nodes that take time.</summary>
    public void Update(float dt)
    {
        // Ones that are started here have their first turn in the next frame.
        var count = _latents.Count;
        for (var i = 0; i < count && i < _latents.Count; i++)
        {
            var latent = _latents[i];
            if (latent.Finished)
            {
                _latents.RemoveAt(i--);
                count--;
                Guard(latent.Node, flow: 1);
                if (Stopped) return;
                continue;
            }
            if (latent.Wait > dt)
            {
                latent.Wait -= dt;
                _latents[i] = latent;
                continue;
            }

            var alive = Step(ref latent);
            if (Stopped) return;
            // The step can have cancelled it, or others before it.
            var at = IndexOf(latent.Steps);
            if (at < 0) continue;
            if (alive)
            {
                _latents[at] = latent;
                continue;
            }
            _latents.RemoveAt(at);
            i--;
            count--;
            if (latent.Finished) Guard(latent.Node, flow: 1);
            if (Stopped) return;
        }
    }

    private int IndexOf(IEnumerator<float> steps)
    {
        for (var i = 0; i < _latents.Count; i++)
            if (_latents[i].Steps == steps)
                return i;
        return -1;
    }

    // Returns false when the node is over.
    private bool Step(ref Latent latent)
    {
        try
        {
            _ran = 0;
            _context.Node = latent.Node;
            if (latent.Steps.MoveNext())
            {
                latent.Wait = MathF.Max(0f, latent.Steps.Current);
                if (latent.Steps.Current >= 0f) return true;
            }
            else latent.Finished = true;
        }
        catch (Exception ex) when (IsNodeError(ex))
        {
            Fail(ex);
        }
        return false;
    }

    private void Guard(int node, int flow)
    {
        try
        {
            _ran = 0;
            _depth = 0;
            RunFlow(node, flow);
        }
        catch (Exception ex) when (IsNodeError(ex))
        {
            Fail(ex);
        }
    }

    // A game's nodes can throw anything, and one bad graph mustn't end the game.
    private static bool IsNodeError(Exception ex) => ex is not OutOfMemoryException;

    private void Fail(Exception ex)
    {
        Stop();
        var node = Program.Nodes[_context.Node];
        Error = Host.Report(Object, Reference.Graph, node.Id, $"{node.Definition.DisplayName}: {ex.Message}");
    }

    public void Stop()
    {
        Stopped = true;
        foreach (var latent in _latents) latent.Steps.Dispose();
        _latents.Clear();
    }

    public void Cancel(int? node)
    {
        for (var i = _latents.Count - 1; i >= 0; i--)
            if (node is null || _latents[i].Node == node)
                _latents.RemoveAt(i);
    }

    public void RunFlow(int from, int flow)
    {
        // A loop with nothing in it has to come to an end too.
        Count();
        if (++_depth > DepthLimit) throw new InvalidOperationException("The flow leads back into itself over and over.");
        var target = Program.Nodes[from].Flows[flow];
        while (target.Node >= 0)
        {
            var next = RunNode(target);
            target = next >= 0 ? Program.Nodes[target.Node].Flows[next] : new GraphProgram.Target(-1, 0);
        }
        _depth--;
        _context.Node = from;
    }

    private int RunNode(GraphProgram.Target target)
    {
        var index = target.Node;
        ref readonly var node = ref Program.Nodes[index];
        _context.Node = index;
        Count();
        if (LastRun is not null) LastRun[index] = Host.Seconds;
        _evaluation++;
        for (var i = 0; i < node.Inputs.Length; i++) Gather(index, i);
        _context.Node = index;
        _context.FlowInput = target.FlowInput;
        if (node.Code.Invoke is { } invoke) return invoke(_context);

        // Reaching it again starts it over.
        Cancel(index);
        var latent = new Latent { Node = index, Steps = node.Code.Begin!(_context) };
        if (Step(ref latent) || latent.Finished) _latents.Add(latent);
        return Stopped ? -1 : 0;
    }

    private void Count()
    {
        if (++_ran > NodeLimit)
            throw new InvalidOperationException($"The flow ran {NodeLimit} nodes without coming to an end, so it was stopped. Is there a loop that never ends?");
    }

    private void Gather(int node, int input)
    {
        var source = Program.Nodes[node].Inputs[input];
        if (source.Node < 0) return;
        ref readonly var from = ref Program.Nodes[source.Node];
        if (from.Definition.Kind == NodeKind.Pure) Evaluate(source.Node);
        Inputs[Program.Nodes[node].FirstInput + input] = Outputs[from.FirstOutput + source.Output].As(source.Type);
    }

    private void Evaluate(int index)
    {
        if (_evaluated[index] == _evaluation) return;
        _evaluated[index] = _evaluation;
        ref readonly var node = ref Program.Nodes[index];
        Count();
        for (var i = 0; i < node.Inputs.Length; i++) Gather(index, i);
        _context.Node = index;
        node.Code.Invoke!(_context);
        if (LastRun is not null) LastRun[index] = Host.Seconds;
    }

    public GraphValue Reread(int node, int input)
    {
        _evaluation++;
        Gather(node, input);
        _context.Node = node;
        return Inputs[Program.Nodes[node].FirstInput + input];
    }

    public void SetOutput(int node, int index, GraphValue value)
    {
        ref readonly var at = ref Program.Nodes[node];
        Outputs[at.FirstOutput + index] = value.As(at.Outputs[index]);
    }
}
