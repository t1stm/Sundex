using System.Text.Json;
using OpenTK.Mathematics;
using Serilog;
using Sundex.ECS;
using Sundex.Physics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Scripting;

/// <summary>Something that went wrong with a graph while it ran. The graph is stopped on that object, and others go on.</summary>
/// <param name="Node">The node it was at, or null when it has to do with the whole graph.</param>
public sealed record ScriptError(Guid ObjectId, string ObjectName, string Graph, string? Node, string Message)
{
    public override string ToString() => $"{ObjectName}, {Graph}{(Node is null ? "" : $", node {Node}")}: {Message}";
}

/// <summary>
///     Runs the graphs on the objects of a level. Make one when the level starts, call <see cref="Update" /> each frame
///     after its physics, and dispose it to put the level back as it was. Call it from the render thread.
/// </summary>
public sealed partial class ScriptHost : IDisposable
{
    private sealed class LoadedGraph
    {
        public string? Json;
        public GraphProgram? Program;
    }

    private readonly record struct Listener(GraphInstance Graph, int Node);

    private readonly record struct Message(string Name, string To, GraphInstance? From, Guid Target, string Tag, GraphValue Value);

    private readonly ILogger? _logger;
    private readonly Dictionary<string, LoadedGraph> _graphs = new(StringComparer.Ordinal);
    private readonly List<GraphInstance> _instances = [];
    private readonly List<Listener> _ticks = [], _interactions = [], _enters = [], _exits = [], _sunsets = [], _sunrises = [], _times = [], _customs = [];
    private readonly HashSet<Guid> _destroyed = [];
    private readonly List<ScriptError> _errors = [];
    private List<Message> _messages = [], _delivering = [];
    private bool _dirty = true;
    private int _objectsVersion;
    private bool _wasNight;
    private float _lastTime;

    public ScriptHost(LevelRuntime runtime, NodeRegistry registry, ILogger? logger = null) : this(runtime.Level, registry, logger)
    {
        Runtime = runtime;
        _wasNight = IsNight;
        _lastTime = runtime.DayNight.TimeOfDay;
    }

    /// <summary>Runs graphs without a level that is drawn, for tests. Nodes that need one give an error.</summary>
    internal ScriptHost(Level level, NodeRegistry registry, ILogger? logger = null)
    {
        Level = level;
        Registry = registry;
        _logger = logger;
        registry.Changed += OnNodesChanged;
    }

    public LevelRuntime? Runtime { get; }
    public Level Level { get; }
    public NodeRegistry Registry { get; }

    /// <summary>The ECS world that component nodes also read from and write to, when the game keeps one for the level.</summary>
    public LevelEcsBridge? Entities { get; init; }

    /// <summary>Seconds since the level started.</summary>
    public double Seconds { get; private set; }

    public float DeltaTime { get; private set; }

    /// <summary>Whether the sun is down.</summary>
    public bool IsNight => Runtime is { } runtime && SunAltitude(runtime) <= 0.08f;

    /// <summary>What went wrong so far.</summary>
    public IReadOnlyList<ScriptError> Errors => _errors;

    public event Action<ScriptError>? Failed;

    /// <summary>Raised by debug/log with the object and the text.</summary>
    public event Action<Guid, string>? Logged;

    /// <summary>Raised by debug/showText with the text and how many seconds to show it.</summary>
    public event Action<string, float>? TextShown;

    /// <summary>Raised when a graph plays a sound, with the object and the clip.</summary>
    public event Action<Guid, string>? SoundPlayed;

    private static float SunAltitude(LevelRuntime runtime) => Ephemeris.Altitude(runtime.DayNight.Sky.TowardSun);

    /// <summary>Runs what happened since the last frame, and goes on with nodes that take time.</summary>
    public void Update(float dt)
    {
        DeltaTime = dt;
        Seconds += dt;
        Sync();
        Deliver();
        for (var i = 0; i < _instances.Count; i++)
        {
            var graph = _instances[i];
            if (graph.Started) continue;
            graph.Started = true;
            for (var n = 0; n < graph.Program.Nodes.Length; n++)
                if (graph.Program.Nodes[n].Definition.Type == EventNodes.OnStart)
                    graph.Raise(n);
        }
        if (Runtime is not null) RaiseWorldEvents(Runtime);
        for (var i = 0; i < _ticks.Count; i++) _ticks[i].Graph.Raise(_ticks[i].Node, dt, (float)Seconds);
        for (var i = 0; i < _instances.Count; i++)
            if (!_instances[i].Stopped)
                _instances[i].Update(dt);
        UpdateSounds();
    }

    private void RaiseWorldEvents(LevelRuntime runtime)
    {
        if (runtime.Physics is { TriggerEvents.Count: > 0 } physics && _enters.Count + _exits.Count > 0)
            foreach (var trigger in physics.TriggerEvents)
                RaiseTrigger(physics, trigger);

        var night = IsNight;
        if (night != _wasNight)
        {
            _wasNight = night;
            var listeners = night ? _sunsets : _sunrises;
            for (var i = 0; i < listeners.Count; i++) listeners[i].Graph.Raise(listeners[i].Node);
        }

        var now = runtime.DayNight.TimeOfDay;
        var before = _lastTime;
        _lastTime = now;
        // Half a day or more is the clock being turned back.
        if (Around(now - before) is not (var passed and > 0f and < 12f)) return;
        for (var i = 0; i < _times.Count; i++)
        {
            var (graph, node) = _times[i];
            var after = Around(graph.Program.Nodes[node].Options[0].Float - before);
            if (after > 0f && after <= passed) graph.Raise(node);
        }

        static float Around(float hours) => hours - 24f * MathF.Floor(hours / 24f);
    }

    /// <summary>Makes onTime leave out the hours up to now, since the clock was set and didn't pass them.</summary>
    internal void SkipTime() => _lastTime = Runtime!.DayNight.TimeOfDay;

    private void RaiseTrigger(LevelPhysics physics, in VolumeTriggerEvent trigger)
    {
        var isPlayer = false;
        foreach (var character in physics.Characters) isPlayer |= character.SensorShape == trigger.Visitor;
        var visitor = isPlayer || !physics.Physics.IsValid(trigger.Visitor) ? null : physics.FindObject(trigger.Visitor);
        var volume = Level.FindVolume(trigger.VolumeId);
        var listeners = trigger.Entered ? _enters : _exits;
        for (var i = 0; i < listeners.Count; i++)
        {
            var (graph, node) = listeners[i];
            var name = graph.Program.Nodes[node].Options[0].String;
            if (name.Length > 0 ? volume?.Name != name : !Runtime!.IsUnder(volume?.ParentId, graph.Object)) continue;
            graph.Raise(node, trigger.VolumeId, visitor ?? Guid.Empty, isPlayer);
        }
    }

    /// <summary>Runs the custom events called <paramref name="name" /> on every graph of an object, in the next frame.</summary>
    public void Send(Guid objectId, string name, GraphValue value = default) =>
        _messages.Add(new Message(name, "object", null, objectId, "", value));

    internal void Send(string name, string to, GraphInstance from, Guid target, string tag, GraphValue value) =>
        _messages.Add(new Message(name, to, from, target, tag, value));

    private void Deliver()
    {
        if (_messages.Count == 0) return;
        // What is sent while these are delivered waits for the next frame, so two graphs can't keep each other busy forever.
        (_messages, _delivering) = (_delivering, _messages);
        foreach (var message in _delivering)
            for (var i = 0; i < _customs.Count; i++)
            {
                var (graph, node) = _customs[i];
                if (graph.Program.Nodes[node].Options[0].String != message.Name) continue;
                var meant = message.To switch
                {
                    "self" => graph == message.From,
                    "tag" => FindData(graph.Object) is { } obj && obj.Tags.Contains(message.Tag),
                    _ => graph.Object == message.Target
                };
                if (meant) graph.Raise(node, message.Value);
            }
        _delivering.Clear();
    }

    /// <summary>
    ///     The closest object that the player looks at and can use, meaning that one of its graphs has an onInteract, and
    ///     what the screen should say for it.
    /// </summary>
    public bool FindInteractable(Vector3 eyes, Vector3 direction, out Guid id, out string hint, float reach = 2.5f)
    {
        (id, hint) = (Guid.Empty, "");
        if (Runtime is not { } runtime || _interactions.Count == 0) return false;
        var nearest = reach;
        if (runtime.Physics is { } physics && physics.Physics.CastRay((Vector3d)eyes, direction * reach, out var hit,
                CollisionLayers.Solid & ~CollisionLayers.Character))
        {
            nearest = hit.Fraction * reach;
            // Something small on the object, such as a door's handle, counts as the object.
            var at = physics.FindObject(hit.Shape);
            for (var depth = 0; at is { } found && depth < 32; depth++, at = runtime.FindObject(found)?.Data.ParentId)
                if (HintOf(found) is { } shown)
                {
                    (id, hint) = (found, shown);
                    return true;
                }
        }

        // Things without a collider, in front of what the player looks at.
        foreach (var (graph, _) in _interactions)
        {
            if (graph.Stopped || runtime.FindObject(graph.Object) is not { Hidden: false } live) continue;
            if (!Hits(live, eyes, direction, nearest, out var distance)) continue;
            (nearest, id, hint) = (distance, graph.Object, HintOf(graph.Object) ?? "");
        }
        return id != Guid.Empty;
    }

    private string? HintOf(Guid id)
    {
        foreach (var (graph, node) in _interactions)
            if (!graph.Stopped && graph.Object == id)
                return graph.Hint ?? graph.Program.Nodes[node].Options[0].String;
        return null;
    }

    private static bool Hits(LevelObjectRuntime live, Vector3 eyes, Vector3 direction, float reach, out float distance)
    {
        distance = 0f;
        // A light without a mesh is taken to be as big as a lantern.
        var (min, max) = live.Asset is { } asset ? (asset.BoundsMin, asset.BoundsMax) : (new Vector3(-0.2f), new Vector3(0.2f));
        var world = live.WorldMatrix;
        var size = MathF.Max(MathF.Max(world.Row0.Xyz.Length, world.Row1.Xyz.Length), world.Row2.Xyz.Length);
        var center = Vector3.TransformPosition((min + max) * 0.5f, world);
        if ((center - eyes).Length > reach + (max - min).Length * 0.5f * size) return false;
        if (MathF.Abs(world.Determinant) < 1e-12f) return false;
        var inverse = world.Inverted();
        var origin = Vector3.TransformPosition(eyes, inverse);
        var way = Vector3.TransformVector(direction, inverse);
        var (enter, leave) = (0f, reach);
        for (var axis = 0; axis < 3; axis++)
        {
            if (MathF.Abs(way[axis]) < 1e-9f)
            {
                if (origin[axis] < min[axis] || origin[axis] > max[axis]) return false;
                continue;
            }
            var (a, b) = ((min[axis] - origin[axis]) / way[axis], (max[axis] - origin[axis]) / way[axis]);
            enter = MathF.Max(enter, MathF.Min(a, b));
            leave = MathF.Min(leave, MathF.Max(a, b));
        }
        distance = enter;
        return enter <= leave;
    }

    /// <summary>Runs the onInteract nodes of an object, as when the player presses E on it. Returns false when it has none.</summary>
    public bool Interact(Guid id, Vector3 playerPosition = default)
    {
        Sync();
        var any = false;
        for (var i = 0; i < _interactions.Count; i++)
        {
            var (graph, node) = _interactions[i];
            if (graph.Object != id || graph.Stopped) continue;
            any = true;
            graph.Raise(node, playerPosition);
        }
        return any;
    }

    private void OnNodesChanged()
    {
        // Code of an assembly that is unloaded has to be let go of right away.
        foreach (var graph in _graphs.Values)
            if (graph.Program is not { } program || Array.Exists(program.Nodes, n => Registry.FindRegistration(n.Definition.Type) != n.Code))
                (graph.Json, graph.Program) = (null, null);
        DropOld();
        _dirty = true;
    }

    private bool IsOutOfDate(string path, LoadedGraph graph) =>
        !ReferenceEquals(Level.Graphs.TryGetValue(path, out var json) ? json : null, graph.Json);

    // Brings the graphs that run in line with those the objects have now.
    private void Sync()
    {
        foreach (var (path, graph) in _graphs) _dirty |= IsOutOfDate(path, graph);
        var version = Runtime?.ObjectsVersion ?? 0;
        if (_dirty || version != _objectsVersion) Restart(version);
    }

    private void Restart(int version)
    {
        _dirty = false;
        _objectsVersion = version;
        foreach (var path in _graphs.Keys.ToArray())
            if (IsOutOfDate(path, _graphs[path]))
                _graphs.Remove(path);
        DropOld();
        var running = _instances.ToDictionary(graph => (graph.Object, graph.Index));
        _instances.Clear();
        foreach (var obj in Level.Objects) Start(obj);
        if (Runtime is not null)
            foreach (var live in Runtime.Spawned)
                Start(live.Data);
        foreach (var gone in running.Values) gone.Stop();
        FindListeners();

        void Start(LevelObject obj)
        {
            if (obj.Graphs.Count == 0 || _destroyed.Contains(obj.Id)) return;
            for (var i = 0; i < obj.Graphs.Count; i++)
            {
                var reference = obj.Graphs[i];
                if (!reference.Enabled || Load(reference.Graph, obj) is not { } program) continue;
                if (running.TryGetValue((obj.Id, i), out var existing) && existing.Program == program
                                                                      && LevelGraphRef.Same([existing.Reference], [reference]))
                {
                    running.Remove((obj.Id, i));
                    _instances.Add(existing);
                }
                else _instances.Add(new GraphInstance(this, obj.Id, i, reference, program));
            }
        }
    }

    // Lets go of graphs whose program was thrown away.
    private void DropOld()
    {
        for (var i = _instances.Count - 1; i >= 0; i--)
        {
            var graph = _instances[i];
            if (_graphs.TryGetValue(graph.Reference.Graph, out var loaded) && loaded.Program == graph.Program) continue;
            graph.Stop();
            _instances.RemoveAt(i);
        }
        FindListeners();
    }

    private void FindListeners()
    {
        _ticks.Clear();
        _interactions.Clear();
        _enters.Clear();
        _exits.Clear();
        _sunsets.Clear();
        _sunrises.Clear();
        _times.Clear();
        _customs.Clear();
        foreach (var graph in _instances)
            for (var n = 0; n < graph.Program.Nodes.Length; n++)
                (graph.Program.Nodes[n].Definition.Type switch
                {
                    EventNodes.OnTick => _ticks,
                    EventNodes.OnInteract => _interactions,
                    EventNodes.OnTriggerEnter => _enters,
                    EventNodes.OnTriggerExit => _exits,
                    EventNodes.OnSunset => _sunsets,
                    EventNodes.OnSunrise => _sunrises,
                    EventNodes.OnTime => _times,
                    EventNodes.Custom => _customs,
                    _ => null
                })?.Add(new Listener(graph, n));
        FindWatched();
    }

    private GraphProgram? Load(string path, LevelObject user)
    {
        if (_graphs.TryGetValue(path, out var loaded)) return loaded.Program;
        _graphs[path] = loaded = new LoadedGraph { Json = Level.Graphs.TryGetValue(path, out var json) ? json : null };
        if (loaded.Json is null)
        {
            Report(user.Id, path, null, "The level has no such graph.");
            return null;
        }

        ScriptGraph graph;
        try
        {
            graph = LevelGraphs.Read(Level, path)!;
        }
        catch (JsonException ex)
        {
            Report(user.Id, path, null, $"The file isn't a graph: {ex.Message}");
            return null;
        }
        if (GraphValidator.Validate(graph, Registry).Find(p => p.IsError) is { } problem)
        {
            Report(user.Id, path, problem.NodeId, problem.Message);
            return null;
        }
        return loaded.Program = new GraphProgram(graph, Registry);
    }

    internal ScriptError Report(Guid objectId, string graph, string? node, string message)
    {
        var error = new ScriptError(objectId, FindData(objectId)?.Name ?? "Object", graph, node, message);
        // A graph can fail the same way again after each edit, and that was logged.
        if (_errors.Contains(error)) return error;
        _errors.Add(error);
        _logger?.Warning("Graph stopped on {Error}", error);
        Failed?.Invoke(error);
        return error;
    }

    internal void Log(Guid objectId, string text)
    {
        _logger?.Information("{Object}: {Text}", FindData(objectId)?.Name ?? "Object", text);
        Logged?.Invoke(objectId, text);
    }

    internal void ShowText(string text, float seconds) => TextShown?.Invoke(text, seconds);

    private LevelObject? FindData(Guid id) => Runtime is { } runtime ? runtime.FindObject(id)?.Data : Level.Objects.Find(o => o.Id == id);

    /// <summary>Stops every graph and puts the level back as it was.</summary>
    public void Dispose()
    {
        Registry.Changed -= OnNodesChanged;
        foreach (var graph in _instances) graph.Stop();
        _instances.Clear();
        FindListeners();
        StopAllSounds();
        Runtime?.ResetOverrides();
    }
}
