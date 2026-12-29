using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Reactive;

namespace Sundex.Editor.Session;

/// <summary>A session that the People tab lists under Nearby.</summary>
internal sealed class NearbySession(Guid id, string address, string host)
{
    public Guid Id { get; } = id;
    public string Address { get; } = address;
    public string Host { get; } = host;
    public State<string> Title { get; } = Rx.State("");
    public State<string> Who { get; } = Rx.State("");

    /// <summary>The file of the level's picture, or empty.</summary>
    public State<string> Picture { get; } = Rx.State("");
}

/// <summary>Somebody in the session, the user included.</summary>
internal sealed class SessionPersonRow(int id, string name, Vector4 color, SessionGuestSeat? seat)
{
    public int Id { get; } = id;
    public string Name { get; } = name;
    public Vector4 Color { get; } = color;
    public string Initial { get; } = name[..1].ToUpperInvariant();

    /// <summary>Their connection, at the host.</summary>
    public SessionGuestSeat? Seat { get; } = seat;

    public State<bool> IsYou { get; } = Rx.State(false);
    public State<string> Doing { get; } = Rx.State("");

    /// <summary>Where they looked last, or null before they said.</summary>
    public SessionPresence? Presence { get; set; }

    /// <summary>The objects that they drag.</summary>
    public HashSet<Guid> Holds { get; set; } = [];

    public PerspectiveCamera Camera { get; } = new(Vector3.Zero, new Vector2i(16, 9));
    public EditorScene.AgentLabel? Label { get; set; }
}
