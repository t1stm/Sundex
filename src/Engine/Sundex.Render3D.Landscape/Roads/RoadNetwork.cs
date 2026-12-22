using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>A paved road as it's built now. Its shape and its mesh are made when something first asks for them.</summary>
public sealed class Road
{
    internal Road(LevelSpline spline, SplineGround ground, Func<float, float, float>? groundAt)
    {
        _groundAt = groundAt;
        Spline = spline;
        _builtFrom = spline;
        _layout = new Lazy<RoadLayout>(() => ground.LayoutOf(Spline));
    }

    private readonly LevelSpline _builtFrom;
    private readonly Lazy<RoadLayout> _layout;
    private readonly Func<float, float, float>? _groundAt;
    private RoadPath? _path;
    private Task<RoadMesh>? _mesh;

    /// <summary>The spline it was last built from.</summary>
    public LevelSpline Spline { get; internal set; }

    public RoadPath Path => _path ??= RoadPath.Create(_builtFrom)!;

    /// <summary>The road among those it meets.</summary>
    internal RoadLayout Layout => _layout.Value;

    /// <summary>Whether it meets other roads now than when it was built.</summary>
    internal bool IsOutdated(SplineGround ground) => _layout.IsValueCreated && !ReferenceEquals(_layout.Value, ground.LayoutOf(Spline));

    /// <summary>Its triangles. Waits for them while they're still being built. For the main thread, as the next two.</summary>
    internal RoadMesh Mesh => Building().GetAwaiter().GetResult();

    /// <summary>Whether its triangles are there. Starts building them if not.</summary>
    internal bool HasMesh => Building().IsCompleted;

    internal void ReleaseMesh() => _mesh = null;

    private Task<RoadMesh> Building() => _mesh ??= Task.Run(() => new RoadMesh(Layout, _groundAt));

    // Where it comes in the level, and the last time it was found there.
    internal int Order;
    internal int Seen;

    internal bool IsBuiltFrom(LevelSpline spline) =>
        ReferenceEquals(Spline, spline) || Spline.Id == spline.Id && Spline.Closed == spline.Closed && Spline.Width == spline.Width &&
        ReferenceEquals(Spline.Points, spline.Points) && Spline.Even == spline.Even &&
        (ReferenceEquals(Spline.Joins, spline.Joins) || Spline.Joins.SequenceEqual(spline.Joins)) && Spline.Road == spline.Road;

    internal static bool IsRoad(LevelSpline spline)
    {
        if (spline.Road is null || spline.Points.Count < 2) return false;
        var length = 0f;
        for (var i = 1; i < spline.Points.Count && length < 1f; i++)
            length += (spline.Points[i].Position.Xz - spline.Points[i - 1].Position.Xz).Length;
        // A road is at least as long as the way straight from point to point. Shorter ones have to be measured.
        return length >= 1f || RoadPath.Create(spline) is not null;
    }
}

/// <summary>
///     The paved roads of a level. <see cref="Sync" /> takes up those that changed; everything else may be called from any
///     thread and sees the roads as of the last one.
/// </summary>
/// <param name="groundAt">The height of the ground without its roads, which the piers of bridges go down to. Called from any thread.</param>
// ponytail: sculpting under a bridge doesn't rebuild its piers, which end a few metres in the ground.
public sealed class RoadNetwork(Func<float, float, float>? groundAt = null)
{
    private const float CellSize = 128f;

    private readonly ConcurrentDictionary<(int X, int Z), Road[]> _cells = new();
    private readonly ConcurrentDictionary<Guid, Road> _byId = new();
    private volatile Road[] _roads = [];
    private LevelSpline[] _splines = [];
    private Road?[] _splineRoads = [];
    private List<Road> _gone = [];
    private int _syncs;

    public IReadOnlyList<Road> Roads => _roads;

    /// <summary>Goes up whenever a road came, went or changed.</summary>
    internal int Version => Volatile.Read(ref _syncs);

    /// <summary>Takes up the roads of <paramref name="level" /> that changed. Cheap when none did.</summary>
    public void Sync(Level? level)
    {
        var splines = level is null ? default : CollectionsMarshal.AsSpan(level.Splines);
        if (IsAsBefore(splines)) return;
        level?.SyncSplines();

        var sync = _syncs + 1;
        var now = new Road?[splines.Length];
        var roads = new List<Road>(_roads.Length + 1);
        List<Road>? added = null;
        for (var i = 0; i < splines.Length; i++)
        {
            var spline = splines[i];
            Road? road;
            if (i < _splines.Length && ReferenceEquals(_splines[i], spline)) road = _splineRoads[i];
            else if (!Road.IsRoad(spline)) road = null;
            else if (_byId.TryGetValue(spline.Id, out road) && road.IsBuiltFrom(spline)) road.Spline = spline;
            else
            {
                // One that just went too: a drag goes back to where it started for every step it takes.
                road = _gone.Find(r => r.IsBuiltFrom(spline) && !r.IsOutdated(level!.Stamps)) ?? new Road(spline, level!.Stamps, groundAt);
                road.Spline = spline;
                (added ??= []).Add(road);
            }
            now[i] = road;
            if (road is null) continue;
            (road.Order, road.Seen) = (i, sync);
            roads.Add(road);
        }

        var gone = new List<Road>();
        foreach (var road in _roads)
            if (road.Seen != sync)
            {
                gone.Add(road);
                _byId.TryRemove(new KeyValuePair<Guid, Road>(road.Spline.Id, road));
                foreach (var cell in CellsOf(road.Spline)) Remove(cell, road);
            }
        foreach (var road in added ?? [])
        {
            _byId[road.Spline.Id] = road;
            foreach (var cell in CellsOf(road.Spline))
                _cells[cell] = _cells.TryGetValue(cell, out var there) ? [.. there, road] : [road];
        }
        if (level is not null) RenewNeighbours();
        if (gone.Count > 0) _gone = gone;
        (_splines, _splineRoads) = (splines.ToArray(), now);
        _roads = [.. roads];
        Volatile.Write(ref _syncs, sync);

        // The roads that meet one that came, went or changed are built anew.
        void RenewNeighbours()
        {
            var near = new HashSet<Road>();
            foreach (var changed in gone.Concat(added ?? []))
            foreach (var cell in CellsOf(changed.Spline))
                if (_cells.TryGetValue(cell, out var there)) near.UnionWith(there);
            foreach (var road in near)
            {
                if (!road.IsOutdated(level.Stamps)) continue;
                var renewed = new Road(road.Spline, level.Stamps, groundAt) { Order = road.Order, Seen = sync };
                gone.Add(road);
                now[road.Order] = _byId[road.Spline.Id] = renewed;
                roads[roads.IndexOf(road)] = renewed;
                foreach (var cell in CellsOf(road.Spline))
                    if (_cells.TryGetValue(cell, out var there)) _cells[cell] = Array.ConvertAll(there, r => r == road ? renewed : r);
            }
        }
    }

    private bool IsAsBefore(ReadOnlySpan<LevelSpline> splines)
    {
        if (splines.Length != _splines.Length) return false;
        for (var i = 0; i < splines.Length; i++)
            if (!ReferenceEquals(splines[i], _splines[i]))
                return false;
        return true;
    }

    private void Remove((int X, int Z) cell, Road road)
    {
        if (!_cells.TryGetValue(cell, out var there)) return;
        var rest = Array.FindAll(there, r => r != road);
        if (rest.Length > 0) _cells[cell] = rest;
        else _cells.TryRemove(cell, out _);
    }

    // The cells a road could cover. A curve stays within the hull of its points and their tangents.
    private static HashSet<(int X, int Z)> CellsOf(LevelSpline spline)
    {
        var reach = new Vector2(spline.Width * 0.5f + 1f + spline.Road!.WidestSide);
        var cells = new HashSet<(int X, int Z)>();
        for (var i = 0; i < LevelSplineMath.SegmentCount(spline); i++)
        {
            LevelSplineMath.GetSegmentControls(spline, i, out var a, out var b, out var c, out var d);
            var min = Vector2.ComponentMin(Vector2.ComponentMin(a.Xz, b.Xz), Vector2.ComponentMin(c.Xz, d.Xz)) - reach;
            var max = Vector2.ComponentMax(Vector2.ComponentMax(a.Xz, b.Xz), Vector2.ComponentMax(c.Xz, d.Xz)) + reach;
            var (from, to) = (CellAt(min.X, min.Y), CellAt(max.X, max.Y));
            for (var z = from.Z; z <= to.Z; z++)
            for (var x = from.X; x <= to.X; x++)
                cells.Add((x, z));
        }
        return cells;
    }

    private static (int X, int Z) CellAt(float x, float z) => ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(z / CellSize));

    /// <summary>The road that a spline is built as, or null.</summary>
    public Road? Of(Guid? splineId) => splineId is { } id && _byId.TryGetValue(id, out var road) ? road : null;

    /// <summary>Adds the roads that may come within <paramref name="reach" /> of a place to <paramref name="found" />.</summary>
    internal void Near(Vector2 at, float reach, HashSet<Road> found)
    {
        if (_roads.Length == 0) return;
        var (from, to) = (CellAt(at.X - reach, at.Y - reach), CellAt(at.X + reach, at.Y + reach));
        for (var z = from.Z; z <= to.Z; z++)
        for (var x = from.X; x <= to.X; x++)
        {
            var aside = new Vector2(at.X - Math.Clamp(at.X, x * CellSize, (x + 1) * CellSize), at.Y - Math.Clamp(at.Y, z * CellSize, (z + 1) * CellSize));
            if (aside.LengthSquared <= reach * reach && _cells.TryGetValue((x, z), out var roads))
                foreach (var road in roads)
                    found.Add(road);
        }
    }

    /// <summary>The road at a place, and where on it that is. The last one in the level where two cross.</summary>
    // ponytail: doesn't know the height, so the ground under a bridge sounds like the bridge. Pass it in once that matters.
    public Road? Find(float x, float z, out float along, out float side)
    {
        Road? found = null;
        along = side = 0f;
        if (_roads.Length == 0 || !_cells.TryGetValue(CellAt(x, z), out var roads)) return null;
        foreach (var road in roads)
            if ((found is null || road.Order > found.Order) && road.Path.TryLocate(new Vector2(x, z), out var a, out var s))
                (found, along, side) = (road, a, s);
        return found;
    }

    /// <summary><paramref name="ground" />, or the surface of the road that lies on it.</summary>
    /// <param name="below">Also counts bridges whose surface is no higher than this.</param>
    public float Raise(float x, float z, float ground, float below = float.MinValue)
    {
        if (_roads.Length == 0 || !_cells.TryGetValue(CellAt(x, z), out var roads)) return ground;
        Road? found = null;
        var (height, deck) = (ground, float.MinValue);
        foreach (var road in roads)
        {
            if (found is not null && road.Order < found.Order && road.Path.Profile.Bridges.Count == 0) continue;
            if (!road.Layout.TrySurface(new Vector2(x, z), out var surface, out var isBridge)) continue;
            if (isBridge) deck = surface <= below ? MathF.Max(deck, surface) : deck;
            else if (found is null || road.Order > found.Order) (found, height) = (road, MathF.Max(ground, surface));
        }
        return MathF.Max(height, deck);
    }
}
