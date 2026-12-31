using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Reactive;
using Sundex.Render3D;

namespace Sundex.Editor.Mcp;

internal enum PlaceShape
{
    Box,
    Ground,
    Camera,
    Ray
}

/// <summary>Where a call looked or what it changed, to mark in the view and to go to. A ray goes from the minimum to the maximum.</summary>
internal sealed record AgentPlace(PlaceShape Shape, Vector3 Min, Vector3 Max)
{
    /// <summary>Places a box, whose corners are in its own space.</summary>
    public Matrix4 World { get; init; } = Matrix4.Identity;

    /// <summary>The camera of a picture.</summary>
    public PerspectiveCamera? Camera { get; init; }

    /// <summary>What the picture shows: the lit level or one of its buffers.</summary>
    public ShadingView Mode { get; init; }

    /// <summary>The ground under it in rows from the minimum to the maximum, once it was drawn.</summary>
    public Vector3[]? Ground { get; set; }

    public Vector3 Center => Vector3.TransformPosition((Min + Max) * 0.5f, World);

    /// <summary>One box around several places.</summary>
    public static (Vector3 Min, Vector3 Max) Around(IEnumerable<AgentPlace> places)
    {
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        foreach (var place in places)
            for (var i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) == 0 ? place.Min.X : place.Max.X, (i & 2) == 0 ? place.Min.Y : place.Max.Y, (i & 4) == 0 ? place.Min.Z : place.Max.Z);
                var at = Vector3.TransformPosition(corner, place.World);
                (min, max) = (Vector3.ComponentMin(min, at), Vector3.ComponentMax(max, at));
            }
        return (min, max);
    }
}

/// <summary>One client of the MCP server, which subagents of the same session share. The states are for the Agents tab.</summary>
internal sealed class AgentConnection(string session, string name, Vector4 color)
{
    public string Session { get; set; } = session;
    public string Name { get; } = name;
    public Vector4 Color { get; } = color;
    public bool HasLeft { get; set; }

    /// <summary>When its last request came in or its last call ended.</summary>
    public long LastSeen { get; set; } = Environment.TickCount64;

    public AgentCall? Latest { get; set; }

    /// <summary>Its latest call that has a place. Belongs to the main thread.</summary>
    public AgentCall? LatestPlaced { get; set; }

    public State<string> Doing { get; } = Rx.State("");
    public State<string> Time { get; } = Rx.State("");

    /// <summary>The file of the last picture it took, or empty.</summary>
    public State<string> Picture { get; } = Rx.State("");
}

/// <summary>One call of a tool. Any thread may finish it; its text, places and edit belong to the main thread, and the states to the Agents tab.</summary>
internal sealed class AgentCall(int id, AgentConnection by, string tool, string text, bool isReadOnly, IDictionary<string, JsonElement>? arguments)
{
    public int Id => id;
    public AgentConnection By => by;
    public string Tool => tool;

    /// <summary>Until it's done.</summary>
    public IDictionary<string, JsonElement>? Arguments { get; set; } = arguments;

    /// <summary>What it did to its places, for their label in the view.</summary>
    public string Word { get; } = tool switch
    {
        "screenshot" => "camera",
        "top_view" => "map",
        _ when isReadOnly => "looked",
        "undo" => "took back",
        "paint" or "auto_paint" => "painted",
        "sculpt" or "ramp" or "set_height_grid" or "terrain_file" => "shaped",
        _ when tool.StartsWith("create_") || tool.StartsWith("scatter") || tool.StartsWith("place_") || tool.StartsWith("plant_") || tool == "generate_water" => "added",
        _ when tool.StartsWith("delete_") => "removed",
        _ => "changed"
    };

    public string Icon { get; } = tool switch
    {
        "screenshot" => EditorIcons.Perspective,
        "top_view" => EditorIcons.TopDown,
        _ => isReadOnly ? EditorIcons.Eye : EditorIcons.Edit
    };

    public string Text { get; set; } = text;
    public string? Error { get; set; }

    /// <summary>When it was done, or 0 while it runs.</summary>
    public long Ended { get; set; }

    public IReadOnlyList<AgentPlace> Places { get; set; } = [];

    /// <summary>When its places were last marked in the view.</summary>
    public long MarkedAt { get; set; }

    /// <summary>The number to undo it by, or 0 when it changed nothing.</summary>
    public int Edit { get; set; }

    public State<string> ShownText { get; } = Rx.State(text);
    public State<string> ShownTime { get; } = Rx.State("");
    public State<bool> Failed { get; } = Rx.State(false);
}

/// <summary>Who is connected to the MCP server and the latest calls of each. Calls come in on any thread.</summary>
internal sealed class AgentActivity
{
    public const int MostCalls = 100; // of each client, so that a busy one leaves the others theirs
    private const int MostText = 80;

    // Clients that left stay in the list while it's this short, to look at what they did.
    private const int KeptConnections = 4;

    // A client that holds no stream open and asks for nothing for so long has ended without saying so. It's back with its next request.
    internal const long IdleMs = 120_000;

    // Flagging tape: a colour for each client that reads on the dark glass, on the scene and under dark text.
    internal static readonly Vector4[] Colors =
    [
        Rgb(0xffa04d), Rgb(0x6cc6ff), Rgb(0xc8ec5a), Rgb(0xc0a8ff), Rgb(0x5fe0c4), Rgb(0xf3e3bb), Rgb(0xff8f7a), Rgb(0xdfe6ea)
    ];

    // What says best which thing a call is about.
    private static readonly string[] TellingArguments = ["name", "search", "query", "kind", "what", "graph", "mesh", "prefab", "material", "action", "text", "path"];

    private readonly Lock _lock = new();
    private readonly List<AgentConnection> _connections = [];
    private readonly Dictionary<string, string> _names = []; // that a session has in its URL
    private readonly HashSet<string> _listening = []; // sessions with a stream open
    private readonly LinkedList<AgentCall> _calls = [];
    private readonly Dictionary<string, int> _clients = []; // how many there were of each
    private int _lastCall;

    /// <summary>
    ///     Notes a request of a session: the name in its URL, if any, and whether it's there or has just left. One that
    ///     <paramref name="listens" /> holds a stream open until it leaves.
    /// </summary>
    public void Seen(string session, string? name, bool hasLeft, bool listens = false)
    {
        lock (_lock)
        {
            if (listens) _listening.Add(session);
            if (hasLeft) _listening.Remove(session);
            if (!string.IsNullOrWhiteSpace(name)) _names[session] = name.Trim() is { Length: > 24 } full ? full[..24] : name.Trim();
            if (_connections.Find(c => c.Session == session) is { } connection) (connection.HasLeft, connection.LastSeen) = (hasLeft, Environment.TickCount64);
            if (hasLeft) Trim();
        }
    }

    /// <summary>The client of a session, listed from now on. One that comes back under the same name goes on where it left.</summary>
    public AgentConnection Connect(string session, string client)
    {
        lock (_lock)
        {
            if (_connections.Find(c => c.Session == session) is { } known) return known;
            var isNamed = _names.TryGetValue(session, out var name);
            if (isNamed && _connections.Find(c => c.Name == name && (c.HasLeft || IsQuiet(c))) is { } back)
            {
                (back.Session, back.HasLeft, back.LastSeen) = (session, false, Environment.TickCount64);
                return back;
            }

            if (!isNamed) name = $"{client} {_clients[client] = _clients.GetValueOrDefault(client) + 1}";
            var color = Array.Find(Colors, c => !_connections.Exists(other => other.Color == c));
            var connection = new AgentConnection(session, name!, color == default ? Colors[_connections.Count % Colors.Length] : color);
            _connections.Add(connection);
            Trim();
            return connection;
        }
    }

    public void EveryoneLeft()
    {
        lock (_lock)
        {
            foreach (var connection in _connections) connection.HasLeft = true;
            _names.Clear();
            _listening.Clear();
            Trim();
        }
    }

    public AgentCall Begin(AgentConnection by, string tool, bool isReadOnly, IDictionary<string, JsonElement>? arguments)
    {
        lock (_lock)
        {
            var call = new AgentCall(++_lastCall, by, tool, Describe(tool, arguments), isReadOnly, arguments);
            by.Latest = call;
            _calls.AddFirst(call);
            if (_calls.Count(c => c.By == by) > MostCalls) _calls.Remove(_calls.Last(c => c.By == by));
            return call;
        }
    }

    public void End(AgentCall call, string? error)
    {
        lock (_lock)
        {
            call.Error = error;
            call.Arguments = null;
            call.Ended = call.By.LastSeen = Environment.TickCount64;
        }
    }

    /// <summary>Everyone in the order they came, and the calls of one of them or of all, newest first.</summary>
    public (AgentConnection[] Connections, AgentCall[] Calls) Snapshot(AgentConnection? of = null)
    {
        lock (_lock)
        {
            LeaveIdle(Environment.TickCount64);
            return ([.. _connections], [.. _calls.Where(c => of is null || c.By == of)]);
        }
    }

    internal void LeaveIdle(long now)
    {
        lock (_lock)
        {
            foreach (var connection in _connections)
                if (!connection.HasLeft && now - connection.LastSeen > IdleMs && IsQuiet(connection)) connection.HasLeft = true;
            Trim();
        }
    }

    // It may have ended: nothing is open and nothing runs.
    private bool IsQuiet(AgentConnection connection) => !_listening.Contains(connection.Session) && !_calls.Any(c => c.By == connection && c.Ended == 0);

    /// <summary>What a call does in a few words, before it says so itself.</summary>
    public static string Describe(string tool, IDictionary<string, JsonElement>? arguments)
    {
        var words = tool.Length == 0 ? "" : char.ToUpperInvariant(tool[0]) + tool[1..].Replace('_', ' ');
        if (arguments is null) return words;
        if (tool == "top_view") return arguments.TryGetValue("size", out var size) && size.ValueKind == JsonValueKind.Number ? $"{words}, {size.GetSingle():0} m" : words;
        foreach (var key in TellingArguments)
            if (arguments.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                return Short($"{words}: {(key is "mesh" or "path" or "prefab" ? Path.GetFileName(text) : text)}");
        return words;
    }

    /// <summary>A text on one line that a row can hold.</summary>
    public static string Short(string text)
    {
        text = text.ReplaceLineEndings(" ");
        return text.Length > MostText ? text[..(MostText - 1)] + "…" : text;
    }

    /// <summary>How long ago something was, as short as it gets.</summary>
    public static string Ago(long milliseconds) => (milliseconds / 1000) switch
    {
        < 5 => "now",
        < 60 and var seconds => $"{seconds} s",
        < 3600 and var seconds => $"{seconds / 60} min",
        var seconds => $"{seconds / 3600} h"
    };

    private void Trim()
    {
        while (_connections.Count > KeptConnections && _connections.Find(c => c.HasLeft) is { } gone)
        {
            _connections.Remove(gone);
            for (var node = _calls.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.By == gone) _calls.Remove(node);
                node = next;
            }
        }
    }

    private static Vector4 Rgb(int hex) => new((hex >> 16) / 255f, (hex >> 8 & 0xff) / 255f, (hex & 0xff) / 255f, 1f);
}
