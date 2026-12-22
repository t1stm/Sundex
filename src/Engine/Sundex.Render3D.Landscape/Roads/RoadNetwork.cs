using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>A paved road as it's built now.</summary>
public sealed class Road
{
    internal Road(LevelSpline spline, RoadPath path)
    {
        Spline = spline;
        Path = path;
        _mesh = Task.Run(() => new RoadMesh(path));
    }

    private readonly Task<RoadMesh> _mesh;

    /// <summary>The spline it was last built from.</summary>
    public LevelSpline Spline { get; internal set; }

    public RoadPath Path { get; }

    /// <summary>Its triangles. Waits for them while they're still being built.</summary>
    internal RoadMesh Mesh => _mesh.GetAwaiter().GetResult();

    internal bool HasMesh => _mesh.IsCompleted;

    internal bool IsBuiltFrom(LevelSpline spline) =>
        ReferenceEquals(Spline, spline) || Spline.Id == spline.Id && Spline.Closed == spline.Closed && Spline.Width == spline.Width &&
        ReferenceEquals(Spline.Points, spline.Points) && Spline.Even == spline.Even &&
        (ReferenceEquals(Spline.Joins, spline.Joins) || Spline.Joins.SequenceEqual(spline.Joins)) && Spline.Road == spline.Road;
}

/// <summary>
///     The paved roads of a level. <see cref="Sync" /> builds those that changed; everything else may be called from any
///     thread and sees the roads as of the last one.
/// </summary>
public sealed class RoadNetwork
{
    private volatile Road[] _roads = [];
    private Road[] _previous = [];

    public IReadOnlyList<Road> Roads => _roads;

    /// <summary>Builds the roads of <paramref name="level" /> that changed. Cheap when none did.</summary>
    public void Sync(Level? level)
    {
        var current = _roads;
        var count = 0;
        var same = true;
        if (level is not null)
            foreach (var spline in level.Splines)
            {
                if (spline.Road is null || spline.Points.Count < 2) continue;
                same &= count < current.Length && current[count].IsBuiltFrom(spline);
                count++;
            }
        if (same && count == current.Length) return;

        var roads = new List<Road>(count);
        foreach (var spline in level?.Splines ?? [])
        {
            // The one before too: a drag goes back to where it started for every step it takes.
            var road = Array.Find(current, r => r.IsBuiltFrom(spline)) ?? Array.Find(_previous, r => r.IsBuiltFrom(spline));
            if (road is not null) road.Spline = spline;
            else if (RoadPath.Create(spline) is { } path) road = new Road(spline, path);
            if (road is not null) roads.Add(road);
        }
        _previous = current;
        _roads = [.. roads];
    }

    /// <summary>The road that a spline is built as, or null.</summary>
    public Road? Of(Guid? splineId)
    {
        foreach (var road in _roads)
            if (road.Spline.Id == splineId)
                return road;
        return null;
    }

    /// <summary>The road at a place, and where on it that is. The last one in the level where two cross.</summary>
    public Road? Find(float x, float z, out float along, out float side)
    {
        var roads = _roads;
        for (var i = roads.Length - 1; i >= 0; i--)
            if (roads[i].Path.TryLocate(new Vector2(x, z), out along, out side))
                return roads[i];
        along = side = 0f;
        return null;
    }

    /// <summary><paramref name="ground" />, or the surface of the road above it.</summary>
    public float Raise(float x, float z, float ground)
    {
        if (_roads.Length == 0 || Find(x, z, out var along, out var side) is not { } road) return ground;
        return MathF.Max(ground, road.Path.Point(along, side).Y);
    }
}
