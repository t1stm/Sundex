using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Who goes first at a junction.</summary>
public enum JunctionControl : byte
{
    /// <summary>The road that was built first.</summary>
    Auto = 0,
    None = 1,
    Yield = 2,
    Stop = 3,
    Signals = 4
}

/// <summary>A lane of a road and the way one drives on it, <see cref="Forward" /> being the way the road was drawn.</summary>
public readonly record struct LaneRef(Guid Road, int Lane, bool Forward);

/// <summary>The lanes that one may go to from the end of another. None closes it.</summary>
public sealed record LaneRoute(LaneRef From, IReadOnlyList<LaneRef> To);

/// <summary>One may not go from one road to another. The ways are those of <see cref="LaneRef" />.</summary>
public readonly record struct TurnBan(Guid From, bool FromForward, Guid To, bool ToForward);

/// <summary>
///     What's been chosen for the place where roads meet. The rest follows from the roads, so most junctions have none of
///     these.
/// </summary>
public sealed record LevelJunction
{
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>About where the junction is. It's the one closest to here.</summary>
    public Vector2 Position { get; init; }

    public JunctionControl Control { get; init; }

    /// <summary>Whether lines and teeth are painted where cars wait.</summary>
    public bool StopLines { get; init; } = true;

    /// <summary>Whether arrows are painted on the lanes that lead here. By default they are where a lane's turns were chosen.</summary>
    public bool? Arrows { get; init; }

    /// <summary>Whether dashed lines lead through the junction.</summary>
    public bool GuideLines { get; init; }

    public IReadOnlyList<TurnBan> Bans { get; init; } = [];

    /// <summary>Lanes that don't go where they would by themselves.</summary>
    public IReadOnlyList<LaneRoute> Routes { get; init; } = [];

    /// <summary>Whether nothing was chosen.</summary>
    public bool IsPlain => Control == JunctionControl.Auto && StopLines && Arrows is null && !GuideLines && Bans.Count == 0 && Routes.Count == 0;
}
