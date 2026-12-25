namespace Sundex.Scripting;

/// <summary>Follows one graph on one object as it runs, to show in an editor.</summary>
public sealed class GraphWatch
{
    private readonly ScriptHost _host;

    internal GraphWatch(ScriptHost host, Guid objectId, int graphIndex) => (_host, ObjectId, GraphIndex) = (host, objectId, graphIndex);

    public Guid ObjectId { get; }

    /// <summary>Which of the object's graphs it is.</summary>
    public int GraphIndex { get; }

    internal GraphInstance? Graph { get; set; }

    /// <summary>Whether the graph runs now.</summary>
    public bool IsRunning => Graph is { Stopped: false };

    /// <summary>What ended the graph, or null.</summary>
    public ScriptError? Error => Graph?.Error;

    /// <summary>How long ago a node ran last, or null when it hasn't run since it's watched.</summary>
    public float? SecondsSinceRun(string nodeId)
    {
        if (Graph is not { LastRun: { } times } graph) return null;
        for (var i = 0; i < times.Length; i++)
            if (graph.Program.Nodes[i].Id == nodeId)
                return double.IsNaN(times[i]) ? null : (float)(_host.Seconds - times[i]);
        return null;
    }

    /// <summary>What a variable is now, or null when the graph doesn't run or has no such variable.</summary>
    public GraphValue? Variable(string name)
    {
        if (Graph is not { } graph) return null;
        for (var i = 0; i < graph.Variables.Length; i++)
            if (graph.Program.Variables[i].Name == name)
                return graph.Variables[i];
        return null;
    }
}

public sealed partial class ScriptHost
{
    private GraphWatch? _watch;

    /// <summary>Follows a graph of an object, in place of the one that was followed before. The graph can start later than this.</summary>
    public GraphWatch Watch(Guid objectId, int graphIndex)
    {
        StopWatching();
        _watch = new GraphWatch(this, objectId, graphIndex);
        FindWatched();
        return _watch;
    }

    public void StopWatching()
    {
        if (_watch?.Graph is { } graph) graph.LastRun = null;
        _watch = null;
    }

    private void FindWatched()
    {
        if (_watch is not { } watch) return;
        watch.Graph = _instances.Find(graph => graph.Object == watch.ObjectId && graph.Index == watch.GraphIndex);
        if (watch.Graph is not { LastRun: null } found) return;
        found.LastRun = new double[found.Program.Nodes.Length];
        Array.Fill(found.LastRun, double.NaN);
    }
}
