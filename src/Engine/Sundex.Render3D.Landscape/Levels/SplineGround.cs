using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     The stamped splines of a level, by the chunks they pass, and the ground as they grade it. Each one is a layer over
///     those stamped before it, with the paved roads over all others. <see cref="Sync" /> takes up the splines that changed;
///     everything else may be called from any thread.
/// </summary>
public sealed class SplineGround
{
    // Every segment is graded along this many straight pieces.
    public const int StepsPerSegment = 28;

    // Level ground beside a paved road, so that a slope doesn't start under its edge.
    private const float Verge = 1f;

    // Metres to either side of the edge of a clearing that its distance is kept for.
    internal const float ClearBand = 2f;

    /// <summary>One segment of a stamped spline that reaches a chunk.</summary>
    internal readonly record struct Piece(Cut Cut, int Segment);

    /// <summary>A stamped spline in the grid.</summary>
    internal sealed class Cut(LevelSpline spline)
    {
        public LevelSpline Spline = spline;
        public RoadLinks? Links; // null until something asks for them
        public List<RoadJunction>? Junctions; // as the links, which they come from
        public RoadLayout? Layout;
    }

    private readonly ConcurrentDictionary<Vector2i, Piece[]> _pieces = new();
    private readonly ConcurrentDictionary<Guid, Cut> _cuts = new();
    private readonly JunctionIndex _settings = new();
    private LevelSpline[] _splines = [];
    private volatile int _count;
    private volatile int _version; // goes up before and after the splines change

    private static readonly Piece[] NoPieces = [];

    /// <summary>The level's houses, whose floors lie under the splines, or null.</summary>
    internal LevelPlots? Plots { get; set; }

    /// <summary>About how many chunks have a stamped spline or a house in them; those with both may count twice.</summary>
    internal int Count => _count + (Plots?.ChunkCount ?? 0);

    internal IEnumerable<Vector2i> Coords
    {
        get
        {
            foreach (var (coord, _) in _pieces) yield return coord;
            if (Plots is not { } plots) yield break;
            foreach (var coord in plots.Coords)
                if (!_pieces.ContainsKey(coord)) yield return coord;
        }
    }

    /// <summary>The splines in a chunk, none when there are only houses, or null when there's neither.</summary>
    internal Piece[]? At(Vector2i coord) =>
        _count > 0 && _pieces.TryGetValue(coord, out var pieces) ? pieces : Plots?.Contains(coord) == true ? NoPieces : null;

    /// <summary>Half of what the spline covers. With a sidewalk on one side only, the other side is graded as wide.</summary>
    public static float HalfWidth(LevelSpline spline)
    {
        var half = MathF.Max(0.25f, spline.Width * 0.5f);
        return spline.Road is { } road ? half + Verge + road.WidestSide : half;
    }

    /// <summary>How far from its middle the spline's stamp reaches.</summary>
    public static float OuterRadius(LevelSpline spline) => HalfWidth(spline) + MathF.Max(0f, spline.BlendWidth);

    // Grass grows up to the edge of a paved road.
    private static float HalfClearing(LevelSpline spline) => HalfWidth(spline) + (spline.Road is null ? 0.5f : 0.2f - Verge);

    private static float Reach(LevelSpline spline) =>
        spline.ClearVegetation ? MathF.Max(OuterRadius(spline), HalfClearing(spline) + ClearBand) : OuterRadius(spline);

    // Added to the order of a paved road, whose ground nothing may dig away.
    private const int PavedOrder = 1 << 20;

    /// <summary>The <see cref="LevelSpline.Stamp" /> of a spline that's the <paramref name="order" />th to be stamped.</summary>
    public static int OrderFor(LevelSpline spline, int order) => order % PavedOrder + (spline.Road is null ? 0 : PavedOrder);

    /// <summary>The highest <see cref="OrderFor" /> among the splines, not counting that paved roads are over others.</summary>
    public static int TopOrder(List<LevelSpline> splines)
    {
        var top = -1;
        foreach (var spline in splines)
            if (spline.Stamp is { } stamp) top = Math.Max(top, stamp % PavedOrder);
        return top;
    }

    /// <summary>Where a spline comes among those that take each other's height where they meet: paved roads give theirs first.</summary>
    public static (bool IsPainted, int Order) Rank(LevelSpline spline) => (spline.Stamp is null or < PavedOrder, spline.Stamp ?? int.MaxValue);

    private static bool IsStamped(LevelSpline spline) => spline.Stamp is not null && spline.Points.Count >= 2;

    /// <summary>
    ///     Takes up the splines that changed, and what was chosen for junctions, and adds the chunks whose ground that may
    ///     change to <paramref name="touched" />. Gives false when none changed.
    /// </summary>
    internal bool Sync(List<LevelSpline> level, List<LevelJunction> junctions, HashSet<Vector2i> touched)
    {
        if (_settings.Sync(CollectionsMarshal.AsSpan(junctions)) is not { } chosen) return SyncSplines(level, touched);
        // Whoever began with what was chosen before doesn't keep what comes of it.
        _version++;
        RenewJunctions(chosen, touched);
        SyncSplines(level, touched);
        return true;
    }

    private bool SyncSplines(List<LevelSpline> level, HashSet<Vector2i> touched)
    {
        var splines = CollectionsMarshal.AsSpan(level);
        var first = 0;
        var shorter = Math.Min(splines.Length, _splines.Length);
        while (first < shorter && ReferenceEquals(splines[first], _splines[first])) first++;
        if (first == splines.Length && first == _splines.Length) return false;
        var last = 0;
        while (last < shorter - first && ReferenceEquals(splines[^(last + 1)], _splines[^(last + 1)])) last++;

        _version++;
        var roads = new List<(LevelSpline Spline, RoadLayout? Layout)>(); // as they were, or new
        var gone = new Dictionary<Guid, LevelSpline>();
        foreach (var spline in _splines.AsSpan(first, _splines.Length - first - last))
            if (IsStamped(spline)) gone[spline.Id] = spline;
        var now = splines[first..^last];
        foreach (var spline in now)
        {
            if (!IsStamped(spline)) continue;
            var isKnown = gone.Remove(spline.Id, out var before);
            // Those that only stand between two that changed.
            if (isKnown && ReferenceEquals(before, spline)) continue;
            if (spline.Road is not null) roads.Add((spline, null));
            if (before is null) Add(spline, touched, null);
            else if (SameStamp(before, spline))
            {
                // Its potholes and lines may be others.
                if (spline.Road is not null) roads.Add((before, _cuts[spline.Id].Layout));
                _cuts[spline.Id].Spline = spline;
            }
            else
            {
                if (before.Road is not null) roads.Add((before, _cuts[spline.Id].Layout));
                var changed = ChangedSegments(before, spline);
                Remove(before, touched, changed is { } c ? (c.First, c.LastBefore) : null);
                Add(spline, touched, changed is { } d ? (d.First, d.LastNow) : null);
            }
        }
        foreach (var spline in gone.Values)
        {
            if (spline.Road is not null) roads.Add((spline, _cuts[spline.Id].Layout));
            Remove(spline, touched, null);
        }
        _version++;
        if (roads.Count > 0) RenewLayouts(roads, touched);
        _splines = splines.ToArray();
        return true;
    }

    // Finds out which roads meet others now, and touches the ground where that changed.
    private void RenewLayouts(List<(LevelSpline Spline, RoadLayout? Layout)> changed, HashSet<Vector2i> touched)
    {
        var before = new Dictionary<Cut, RoadLayout>();
        var near = new HashSet<Cut>();
        foreach (var (spline, _) in changed)
        foreach (var (coord, _) in Coverage(spline))
            // A road can have a say a little further than it reaches.
            for (var z = -1; z <= 1; z++)
            for (var x = -1; x <= 1; x++)
                if (_pieces.TryGetValue(coord + new Vector2i(x, z), out var pieces))
                    foreach (var piece in pieces) near.Add(piece.Cut);
        foreach (var cut in near)
            lock (cut)
            {
                if (cut is { Spline.Road: not null, Layout: { } layout }) before[cut] = layout;
                (cut.Links, cut.Junctions, cut.Layout) = (null, null, null);
            }
        foreach (var (spline, layout) in changed)
            if (layout is not null && _cuts.TryGetValue(spline.Id, out var cut)) before[cut] = layout;
        TouchChanged(before, touched);
    }

    // The same after something else was chosen for junctions, which may lead ways over what wasn't paved.
    private void RenewJunctions(HashSet<LevelJunction> chosen, HashSet<Vector2i> touched)
    {
        var before = new Dictionary<Cut, RoadLayout>();
        foreach (var settings in chosen)
        {
            var (from, to) = (ChunkAt(settings.Position - new Vector2(60f)), ChunkAt(settings.Position + new Vector2(60f)));
            for (var z = from.Y; z <= to.Y; z++)
            for (var x = from.X; x <= to.X; x++)
                foreach (var piece in _pieces.GetValueOrDefault(new Vector2i(x, z)) ?? [])
                    lock (piece.Cut)
                    {
                        if (piece.Cut.Junctions is not { } known || !known.Exists(j => (j.Position - settings.Position).Length < JunctionIndex.Reach + 0.1f)) continue;
                        if (piece.Cut.Layout is { } layout) before[piece.Cut] = layout;
                        (piece.Cut.Junctions, piece.Cut.Layout) = (null, null);
                    }
        }
        TouchChanged(before, touched);
    }

    // Works out layouts again, and touches the ground of those that aren't as they were.
    private void TouchChanged(Dictionary<Cut, RoadLayout> before, HashSet<Vector2i> touched)
    {
        Parallel.ForEach(before.Keys, cut => LayoutOf(cut));
        var areas = new List<(Vector2 Min, Vector2 Max)>();
        foreach (var (cut, old) in before)
        {
            if (LayoutOf(cut) is not { } now) continue;
            if (now.IsSame(old))
            {
                // The same one again tells a road that it needn't be built anew.
                if (ReferenceEquals(old.Path, now.Path))
                    lock (cut) cut.Layout = old;
                continue;
            }
            areas.Clear();
            now.AddAreas(areas);
            old.AddAreas(areas);
            var reach = new Vector2(Reach(cut.Spline));
            foreach (var (min, max) in areas)
            {
                var (from, to) = (ChunkAt(min - reach), ChunkAt(max + reach));
                for (var z = from.Y; z <= to.Y; z++)
                for (var x = from.X; x <= to.X; x++)
                    // Another array tells whoever is composing the chunk that it's out of date.
                    if (_pieces.TryGetValue(new Vector2i(x, z), out var pieces) && touched.Add(new Vector2i(x, z)))
                        _pieces[new Vector2i(x, z)] = pieces.AsSpan().ToArray();
            }
        }
    }

    /// <summary>A paved road among those that it meets.</summary>
    internal RoadLayout LayoutOf(LevelSpline spline) =>
        _cuts.TryGetValue(spline.Id, out var cut) && ReferenceEquals(cut.Spline, spline) && LayoutOf(cut) is { } layout
            ? layout
            : RoadLayout.Alone(RoadPath.Create(spline)!);

    /// <summary>The junctions along a paved road.</summary>
    /// <param name="asChosen">Whether what was chosen for them counts.</param>
    internal (RoadLinks? Links, List<RoadJunction> Junctions) JunctionsOf(LevelSpline spline, bool asChosen)
    {
        if (!_cuts.TryGetValue(spline.Id, out var cut) || !ReferenceEquals(cut.Spline, spline) || LinksOf(cut) is not { } links) return (null, []);
        return (links, asChosen ? JunctionsOf(cut, links) : Find(links, asChosen: false));
    }

    private List<RoadJunction> JunctionsOf(Cut cut, RoadLinks links)
    {
        if (Volatile.Read(ref cut.Junctions) is { } known) return known;
        var version = _version;
        var junctions = Find(links, asChosen: true);
        lock (cut)
        {
            if (_version != version || !ReferenceEquals(cut.Links, links)) return junctions;
            return cut.Junctions ??= junctions;
        }
    }

    private List<RoadJunction> Find(RoadLinks links, bool asChosen)
    {
        return RoadJunction.Along(links, other => _cuts.TryGetValue(other.SplineId, out var there) ? LinksOf(there) : null, InOrderOf, asChosen ? _settings.At : null);

        int InOrderOf(RoadPath a, RoadPath b) =>
            _cuts.TryGetValue(a.SplineId, out var one) && _cuts.TryGetValue(b.SplineId, out var other) ? InOrder(one.Spline, other.Spline) : a.SplineId.CompareTo(b.SplineId);
    }

    private RoadLayout? LayoutOf(Cut cut)
    {
        if (Volatile.Read(ref cut.Layout) is { } known) return known;
        var version = _version;
        var spline = cut.Spline;
        if (LinksOf(cut) is not { } links) return null;
        var layout = RoadLayout.Create(links, other => _cuts.TryGetValue(other.SplineId, out var there) ? LinksOf(there) : null, (a, b) => InOrder(SplineOf(a), SplineOf(b)), JunctionsOf(cut, links));
        lock (cut)
        {
            if (cut.Layout is { } done) return done;
            // The splines may have changed in the meantime.
            if (_version == version && ReferenceEquals(cut.Spline, spline)) cut.Layout = layout;
        }
        return layout;

        LevelSpline SplineOf(RoadPath path) => _cuts.TryGetValue(path.SplineId, out var there) ? there.Spline : spline;
    }

    private RoadLinks? LinksOf(Cut cut)
    {
        if (Volatile.Read(ref cut.Links) is { } known) return known;
        var version = _version;
        var spline = cut.Spline;
        if (RoadPath.Create(spline) is not { } path) return null;
        var near = new HashSet<LevelSpline>();
        Near(spline, near);
        near.RemoveWhere(other => other.Road is null || other.Id == spline.Id);
        var others = near.ToList();
        others.Sort(InOrder);
        var (first, later) = (new List<RoadPath>(), new List<RoadPath>());
        foreach (var other in others)
            if (RoadPath.Create(other) is { } road) (InOrder(other, spline) < 0 ? first : later).Add(road);
        var links = RoadLinks.Create(path, first, later);
        lock (cut)
        {
            if (cut.Links is { } done) return done;
            if (_version == version && ReferenceEquals(cut.Spline, spline)) cut.Links = links;
        }
        return links;
    }

    private static int InOrder(LevelSpline a, LevelSpline b)
    {
        var order = a.Stamp!.Value.CompareTo(b.Stamp!.Value);
        return order != 0 ? order : a.Id.CompareTo(b.Id);
    }

    private void Add(LevelSpline spline, HashSet<Vector2i> touched, (int First, int Last)? changed)
    {
        var cut = _cuts[spline.Id] = new Cut(spline);
        foreach (var (coord, segment) in Coverage(spline))
        {
            if (changed is not { } part || segment >= part.First && segment <= part.Last) touched.Add(coord);
            var piece = new Piece(cut, segment);
            if (!_pieces.TryGetValue(coord, out var there))
            {
                _pieces[coord] = [piece];
                _count++;
                continue;
            }
            var at = there.Length;
            while (at > 0 && Compare(piece, there[at - 1]) < 0) at--;
            var with = new Piece[there.Length + 1];
            there.AsSpan(0, at).CopyTo(with);
            with[at] = piece;
            there.AsSpan(at).CopyTo(with.AsSpan(at + 1));
            _pieces[coord] = with;
        }

        static int Compare(in Piece a, in Piece b)
        {
            if (ReferenceEquals(a.Cut, b.Cut)) return a.Segment.CompareTo(b.Segment);
            return InOrder(a.Cut.Spline, b.Cut.Spline);
        }
    }

    private void Remove(LevelSpline spline, HashSet<Vector2i> touched, (int First, int Last)? changed)
    {
        if (!_cuts.TryRemove(spline.Id, out var cut)) return;
        foreach (var (coord, segment) in Coverage(spline))
        {
            if (changed is not { } part || segment >= part.First && segment <= part.Last) touched.Add(coord);
            if (!_pieces.TryGetValue(coord, out var there)) continue;
            var rest = Array.FindAll(there, p => !ReferenceEquals(p.Cut, cut));
            if (rest.Length > 0) _pieces[coord] = rest;
            else if (_pieces.TryRemove(coord, out _)) _count--;
        }
    }

    /// <summary>Adds the stamped splines that share a chunk with <paramref name="spline" /> to <paramref name="found" />, itself too.</summary>
    public void Near(LevelSpline spline, HashSet<LevelSpline> found)
    {
        if (_count == 0 || spline.Points.Count < 2) return;
        foreach (var (coord, _) in Coverage(spline)) Near(coord, found);
    }

    /// <summary>Adds the stamped splines in the chunks between two corners to <paramref name="found" />.</summary>
    public void Near(Vector2 min, Vector2 max, HashSet<LevelSpline> found)
    {
        if (_count == 0) return;
        var (from, to) = (ChunkAt(min), ChunkAt(max));
        for (var z = from.Y; z <= to.Y; z++)
        for (var x = from.X; x <= to.X; x++)
            Near(new Vector2i(x, z), found);
    }

    private void Near(Vector2i coord, HashSet<LevelSpline> found)
    {
        if (!_pieces.TryGetValue(coord, out var pieces)) return;
        foreach (var piece in pieces) found.Add(piece.Cut.Spline);
    }

    internal static Vector2i ChunkAt(Vector2 at) =>
        new(LevelChunk.FloorDiv32((int)MathF.Floor(at.X)), LevelChunk.FloorDiv32((int)MathF.Floor(at.Y)));

    // The chunks with samples that each segment could reach.
    private static List<(Vector2i Coord, int Segment)> Coverage(LevelSpline spline)
    {
        const float longest = 16f;
        var reach = new Vector2(Reach(spline) + MathF.Abs(spline.Road?.Offset ?? 0f));
        var found = new List<(Vector2i Coord, int Segment)>();
        for (var segment = 0; segment < LevelSplineMath.SegmentCount(spline); segment++)
        {
            var first = found.Count;
            LevelSplineMath.GetSegmentControls(spline, segment, out var a, out var b, out var c, out var d);
            var (min, max) = (a.Xz, a.Xz);
            for (var step = 1; step <= StepsPerSegment; step++)
            {
                var at = LevelSplineMath.Position(a, b, c, d, (float)step / StepsPerSegment).Xz;
                (min, max) = (Vector2.ComponentMin(min, at), Vector2.ComponentMax(max, at));
                if (step < StepsPerSegment && (max - min).LengthSquared < longest * longest) continue;
                var (from, to) = (ChunkAt(min - reach), ChunkAt(max + reach));
                for (var z = from.Y; z <= to.Y; z++)
                for (var x = from.X; x <= to.X; x++)
                {
                    var coord = new Vector2i(x, z);
                    var known = false;
                    for (var i = first; i < found.Count && !known; i++) known = found[i].Coord == coord;
                    if (!known) found.Add((coord, segment));
                }
                (min, max) = (at, at);
            }
        }
        return found;
    }

    /// <summary>Whether two versions of a spline do the same to the ground.</summary>
    public static bool SameStamp(LevelSpline a, LevelSpline b) =>
        a.Stamp == b.Stamp && a.Closed == b.Closed && a.Even == b.Even && SameSection(a, b) && RoadProfile.ShareGround(a.Road, b.Road) &&
        (ReferenceEquals(a.Points, b.Points) || a.Points.SequenceEqual(b.Points)) &&
        (ReferenceEquals(a.Joins, b.Joins) || a.Joins.SequenceEqual(b.Joins));

    private static bool SameSection(LevelSpline a, LevelSpline b) =>
        a.Width == b.Width && a.BlendWidth == b.BlendWidth && a.Kind == b.Kind && a.MaterialId == b.MaterialId &&
        a.BankMaterialId == b.BankMaterialId && a.ChannelDepth == b.ChannelDepth && a.ClearVegetation == b.ClearVegetation &&
        RoadProfile.ShareGround(WithoutPlaces(a.Road), WithoutPlaces(b.Road));

    private static RoadProfile? WithoutPlaces(RoadProfile? road) => road is null ? null : road with { Stretches = [], Details = [], Bridges = [] };

    // The segments that aren't as they were, or null for all.
    private static (int First, int LastBefore, int LastNow)? ChangedSegments(LevelSpline before, LevelSpline now)
    {
        if (before.Stamp != now.Stamp || !SameSection(before, now) || HalfWidth(before) != HalfWidth(now)) return null;
        var (from, to) = (ShapeOf(before), ShapeOf(now));
        var (start, end) = (0, 0);
        var shorter = Math.Min(from.Length, to.Length);
        while (start < shorter && Same(from[start], to[start])) start++;
        while (end < shorter - start && Same(from[^(end + 1)], to[^(end + 1)])) end++;
        // A segment runs from one of its samples to the next one's first.
        return (Math.Max(0, start - 1) / StepsPerSegment, (from.Length - 1 - end) / StepsPerSegment, (to.Length - 1 - end) / StepsPerSegment);

        static bool Same(in Shape a, in Shape b) =>
            (a.At - b.At).LengthSquared < 1e-8f && MathF.Abs(a.Height - b.Height) < 1e-4f && (a.Sides - b.Sides).LengthSquared < 1e-4f &&
            MathF.Abs(a.Bridge - b.Bridge) < 0.01f;
    }

    // Where the spline runs, how wide and high the road's edges are there, and how far it is inside a bridge.
    private readonly record struct Shape(Vector2 At, float Height, Vector4 Sides, float Bridge);

    private static Shape[] ShapeOf(LevelSpline spline)
    {
        var line = LevelSplineMath.SamplePolyline(spline, StepsPerSegment);
        var road = RoadPath.Create(spline);
        var shape = new Shape[line.Count];
        for (var i = 0; i < shape.Length; i++)
        {
            var sides = Vector4.Zero;
            var bridge = 0f;
            if (road is not null)
            {
                var along = float.Lerp(road.PointDistances[i / StepsPerSegment],
                    road.PointDistances[Math.Min(i / StepsPerSegment + 1, road.PointDistances.Count - 1)], i % StepsPerSegment / (float)StepsPerSegment);
                var (left, right) = (road.CoverAt(false, along), road.CoverAt(true, along));
                sides = new Vector4(left, right, road.GroundRise(along, -left, false), road.GroundRise(along, right, false));
                bridge = road.Profile.Bridges.Count > 0 ? MathF.Max(0f, road.Profile.InsideBridge(along)) : 0f;
            }
            shape[i] = new Shape(line[i].Position.Xz, LevelSplineMath.EvaluateGradedHeight(spline, line[i].SegmentIndex, line[i].SegmentT), sides, bridge);
        }
        return shape;
    }

    // The nearest place of a spline to every sample of a chunk.
    private sealed class Scratch
    {
        [ThreadStatic] private static Scratch? _own;
        public static Scratch Own => _own ??= new Scratch();
        public readonly float[] DistanceSquared = new float[LevelChunk.SampleCount];
        public readonly float[] Place = new float[LevelChunk.SampleCount];
        public readonly float[] Base = new float[LevelChunk.SampleCount];
    }

    // Fills in how far the samples of a chunk are from the spline, and the segment plus how far along it that is.
    // ponytail: walks a box around each step of the spline, so it slows with the square of the width.
    private static void Locate(ReadOnlySpan<Piece> pieces, LevelSpline spline, Vector2i coord, float reach, Scratch scratch)
    {
        var (nearest, place) = (scratch.DistanceSquared, scratch.Place);
        Array.Fill(nearest, reach * reach);
        var origin = new Vector2(coord.X * LevelChunk.Side, coord.Y * LevelChunk.Side);
        var aside = spline.Road?.Offset ?? 0f;
        foreach (var piece in pieces)
        {
            LevelSplineMath.GetSegmentControls(spline, piece.Segment, out var p0, out var p1, out var p2, out var p3);
            var a = At(0f);
            for (var step = 1; step <= StepsPerSegment; step++)
            {
                var b = At((float)step / StepsPerSegment);
                var along = b - a;
                var lengthSquared = along.LengthSquared;
                var x0 = Math.Max((int)MathF.Ceiling(MathF.Min(a.X, b.X) - reach), 0);
                var x1 = Math.Min((int)MathF.Floor(MathF.Max(a.X, b.X) + reach), LevelChunk.Side - 1);
                var z0 = Math.Max((int)MathF.Ceiling(MathF.Min(a.Y, b.Y) - reach), 0);
                var z1 = Math.Min((int)MathF.Floor(MathF.Max(a.Y, b.Y) + reach), LevelChunk.Side - 1);
                for (var z = z0; z <= z1; z++)
                for (var x = x0; x <= x1; x++)
                {
                    var offset = new Vector2(x, z) - a;
                    var t = lengthSquared > 1e-10f ? Math.Clamp(Vector2.Dot(offset, along) / lengthSquared, 0f, 1f) : 0f;
                    var distanceSquared = (offset - along * t).LengthSquared;
                    var at = (z << 5) | x;
                    if (distanceSquared >= nearest[at]) continue;
                    nearest[at] = distanceSquared;
                    place[at] = piece.Segment + (step - 1 + t) / StepsPerSegment;
                }
                a = b;
            }

            // Along the middle of a roadway beside its spline.
            Vector2 At(float t)
            {
                var at = LevelSplineMath.Position(p0, p1, p2, p3, t);
                if (aside != 0f) at += LevelSplineMath.Aside(LevelSplineMath.Direction(p0, p1, p2, p3, t), aside);
                return at.Xz - origin;
            }
        }
    }

    // A paved road and the part of it that can be in the chunk.
    private readonly record struct Paved(RoadLayout Layout, RoadPath Path, int FirstRow, int LastRow)
    {
        public static Paved? Of(LevelSpline spline, RoadLayout? layout, ReadOnlySpan<Piece> pieces)
        {
            if (RoadPath.Create(spline) is not { } path) return null;
            layout ??= RoadLayout.Alone(path);
            const float margin = 8f;
            return new Paved(layout, path, path.RowAt(path.PointDistances[pieces[0].Segment] - margin),
                path.RowAt(path.PointDistances[pieces[^1].Segment + 1] + margin) + 1);
        }

        public bool Meets { get; } = Layout.IsMeeting(Path.Rows[FirstRow].Distance, Path.Rows[LastRow].Distance);

        public bool TryLocate(Vector2 at, out float along, out float side) => Path.TryLocate(at, FirstRow, LastRow, out along, out side);
    }

    /// <summary>The <see cref="LevelChunk.Clearing" /> of a sample so far outside a clearing, or inside it when negative.</summary>
    internal static byte ClearingAt(float distance) => (byte)MathF.Round(128f + Math.Clamp(distance / ClearBand, -1f, 1f) * 127f);

    // The ground under a bridge: it slopes down from where the bridge starts, and stays clear of the deck.
    private static float UnderBridge(float ground, float road, float inside)
    {
        const float slope = 0.8f;
        const float below = RoadProfile.DeckDepth + 0.4f;
        return MathF.Max(MathF.Min(ground, road - below), road - 0.4f - inside * slope);
    }

    /// <summary>
    ///     The ground of a chunk: <paramref name="under" /> as the splines in it grade it, with <paramref name="over" />, what
    ///     was edited on top of them, over that.
    /// </summary>
    /// <param name="bare">The level's ground without its chunks.</param>
    internal LevelChunk Compose(Level level, World bare, Vector2i coord, ReadOnlySpan<Piece> pieces, LevelChunk? under, LevelChunk? over, long revision)
    {
        var (heights, surfaces) = under is not null ? under.CloneBuffers() : LevelChunk.CreateEmptyBuffers();
        byte[]? clearing = null;
        var range = level.HeightRange;
        var scratch = Scratch.Own;
        var ground = scratch.Base;
        Array.Fill(ground, float.NaN);
        var roads = new List<Paved>();
        level.Plots?.Paint(coord, level.Materials, surfaces, ref clearing);
        for (var first = 0; first < pieces.Length;)
        {
            var end = first + 1;
            while (end < pieces.Length && ReferenceEquals(pieces[end].Cut, pieces[first].Cut)) end++;
            Grade(pieces[first].Cut, pieces[first..end]);
            first = end;
        }

        if (over is not null)
            for (var i = 0; i < LevelChunk.SampleCount; i++)
            {
                if (over.HeightDelta[i] != 0f)
                    heights[i] = Math.Clamp(GroundAt(i) + heights[i] + over.HeightDelta[i], range.Min, range.Max) - GroundAt(i);
                if (over.Surface[i] is not 0u and var painted) surfaces[i] = painted == LevelChunk.NoPaint ? 0u : painted;
            }
        return new LevelChunk(coord, heights, surfaces, revision) { Sources = new ChunkSources(under, over), Clearing = clearing };

        float GroundAt(int i)
        {
            if (float.IsNaN(ground[i])) ground[i] = bare.EvalBaseHeight(coord.X * LevelChunk.Side + (i & 31), coord.Y * LevelChunk.Side + (i >> 5));
            return ground[i];
        }

        void Grade(Cut cut, ReadOnlySpan<Piece> part)
        {
            var spline = cut.Spline;
            var reach = Reach(spline);
            Locate(part, spline, coord, reach, scratch);
            var halfWidth = HalfWidth(spline);
            var outer = OuterRadius(spline);
            var shoulder = MathF.Max(outer - halfWidth, 1e-4f);
            var halfClearing = HalfClearing(spline);
            var paints = level.Materials[spline.MaterialId] is { Paintable: true };
            var bank = spline.BankMaterialId is { } id && level.Materials[id] is { Paintable: true } ? id : (byte?)null;
            var paved = Paved.Of(spline, spline.Road is null ? null : LayoutOf(cut), part);
            for (var i = 0; i < LevelChunk.SampleCount; i++)
            {
                if (scratch.DistanceSquared[i] >= reach * reach) continue;
                var distance = MathF.Sqrt(scratch.DistanceSquared[i]);
                var at = new Vector2(coord.X * LevelChunk.Side + (i & 31), coord.Y * LevelChunk.Side + (i >> 5));
                // Where it meets other roads, the ground is graded for the surface that they share.
                RoadLayout.Spot? shared = null;
                if (paved is { Meets: true } meeting &&
                    meeting.Path.Locate(at, meeting.FirstRow, meeting.LastRow) is var place && meeting.Layout.IsMeeting(place.Along, place.Along))
                {
                    var spot = meeting.Layout.At(at, place);
                    // The nearest of them does so.
                    if (spot.Own < 0f) continue;
                    shared = spot;
                    distance = MathF.Min(distance, MathF.Max(0f, spot.Outside + meeting.Path.HalfWidth));
                }
                if (spline.ClearVegetation && distance < halfClearing + ClearBand)
                {
                    if (clearing is null) Array.Fill(clearing = new byte[LevelChunk.SampleCount], byte.MaxValue);
                    clearing[i] = Math.Min(clearing[i], ClearingAt(distance - halfClearing));
                }
                if (distance >= outer) continue;

                var segment = Math.Min((int)scratch.Place[i], LevelSplineMath.SegmentCount(spline) - 1);
                var target = LevelSplineMath.EvaluateGradedHeight(spline, segment, scratch.Place[i] - segment);
                var here = GroundAt(i) + heights[i];
                var weight = 1f;
                var underRoad = false;
                var inside = float.MinValue; // how far inside a bridge
                if (shared is { } surface)
                {
                    underRoad = surface.Outside < surface.Cover - 1f;
                    target = surface.Height - RoadProfile.Lift + surface.Beside.Ground(surface.Outside);
                    inside = InsideBridge(paved!.Value.Path.Locate(at, paved.Value.FirstRow, paved.Value.LastRow).Along);
                    if (inside > 0f) target = UnderBridge(here, surface.Height, inside);
                }
                else if (paved is { } road)
                {
                    // The ground is dug out under the road and meets the edge of its sidewalk or shoulder.
                    var onRoad = road.TryLocate(at, out var along, out var side);
                    // Its own height there: the spline's is off by the bend of its pieces, which shows where the road is steep.
                    if (onRoad || side != 0f) target = road.Path.At(along).Position.Y;
                    var cover = road.Path.CoverAt(side > 0f, along);
                    underRoad = onRoad && MathF.Abs(side) < cover - 1f;
                    if (onRoad || side != 0f) inside = InsideBridge(along);
                    target = inside > 0f ? UnderBridge(here, target, inside)
                        : target + road.Path.GroundRise(along, side, beyondEnd: !onRoad && MathF.Abs(side) <= cover);
                }
                if (distance > halfWidth)
                {
                    var inner = 1f - Math.Clamp((distance - halfWidth) / shoulder, 0f, 1f);
                    weight = inner * inner * (3f - 2f * inner);
                }
                else if (spline.Kind == SplineKind.River)
                {
                    // The banks come in here and there.
                    var narrow = 1f + 0.45f * ValueNoise(at.X / 6f, at.Y / 6f, 7151);
                    var across = MathF.Min(distance / halfWidth * narrow, 1f);
                    target -= MathF.Max(0f, spline.ChannelDepth) * (1f - across * across);
                }
                // Another paved road keeps its bed, and the ground beside it that slopes up to its edge.
                if (paved is not null && shared is null)
                    foreach (var below in roads)
                        if ((below.TryLocate(at, out var along, out var side) || side != 0f) &&
                            MathF.Abs(side) < below.Path.CoverAt(side > 0f, along) + 1.5f && !below.Path.IsBridge(along))
                            target = MathF.Min(target, here);
                heights[i] = Math.Clamp(float.Lerp(here, target, weight), range.Min, range.Max) - GroundAt(i);
                if (inside > 0f) continue;

                var (material, amount) =
                    // Grass grows up to the pavement unless its bank has a material.
                    paved is not null ? underRoad ? (paints ? spline.MaterialId : (byte?)null, 1f) : (bank, weight)
                    : distance <= halfWidth ? (paints ? spline.MaterialId : (byte?)null, 1f)
                    : bank is not null ? (bank, weight)
                    : (paints ? spline.MaterialId : (byte?)null, weight * 0.85f);
                if (material is { } paint && amount > 0.002f) surfaces[i] = LevelChunk.BlendSurface(surfaces[i], paint, amount);
            }
            if (paved is { } done) roads.Add(done);

            float InsideBridge(float along) => spline.Road!.Bridges.Count > 0 ? spline.Road.InsideBridge(along) : float.MinValue;
        }
    }

    /// <summary>
    ///     Gives <paramref name="over" /> back in two parts: what's under the stamp of <paramref name="spline" />, added to
    ///     <paramref name="under" />, and the rest. Null when there's nothing under it.
    /// </summary>
    internal static ChunkSources? EditsUnder(LevelSpline spline, Vector2i coord, ReadOnlySpan<Piece> pieces, LevelChunk? under, LevelChunk over)
    {
        var scratch = Scratch.Own;
        var outer = OuterRadius(spline);
        Locate(pieces, spline, coord, outer, scratch);
        var (heights, surfaces) = under is not null ? under.CloneBuffers() : LevelChunk.CreateEmptyBuffers();
        var (restHeights, restSurfaces) = over.CloneBuffers();
        var any = false;
        for (var i = 0; i < LevelChunk.SampleCount; i++)
        {
            if (scratch.DistanceSquared[i] >= outer * outer || restHeights[i] == 0f && restSurfaces[i] == 0u) continue;
            any = true;
            heights[i] += restHeights[i];
            if (restSurfaces[i] != 0u) surfaces[i] = restSurfaces[i] == LevelChunk.NoPaint ? 0u : restSurfaces[i];
            (restHeights[i], restSurfaces[i]) = (0f, 0u);
        }
        return any ? new ChunkSources(new LevelChunk(coord, heights, surfaces, 0), new LevelChunk(coord, restHeights, restSurfaces, 0)) : null;
    }

    /// <summary>The chunks that a spline's stamp reaches, with its segments there.</summary>
    internal static Dictionary<Vector2i, Piece[]> PiecesOf(LevelSpline spline)
    {
        var cut = new Cut(spline);
        var pieces = new Dictionary<Vector2i, Piece[]>();
        foreach (var (coord, segment) in Coverage(spline))
            pieces[coord] = pieces.TryGetValue(coord, out var there) ? [.. there, new Piece(cut, segment)] : [new Piece(cut, segment)];
        return pieces;
    }

    /// <summary>Smooth noise from 0 to 1 that changes once per unit.</summary>
    public static float ValueNoise(float x, float z, int seed)
    {
        var x0 = (int)MathF.Floor(x);
        var z0 = (int)MathF.Floor(z);
        var fx = x - x0;
        var fz = z - z0;
        fx = fx * fx * (3f - 2f * fx);
        fz = fz * fz * (3f - 2f * fz);
        var a = Hash(x0, z0, seed);
        var b = Hash(x0 + 1, z0, seed);
        var c = Hash(x0, z0 + 1, seed);
        var d = Hash(x0 + 1, z0 + 1, seed);
        return float.Lerp(float.Lerp(a, b, fx), float.Lerp(c, d, fx), fz);

        static float Hash(int ix, int iz, int s)
        {
            unchecked
            {
                var h = (uint)ix * 374761393u + (uint)iz * 668265263u + (uint)s * 1442695041u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return (h ^ (h >> 16)) * (1f / 4294967295f);
            }
        }
    }
}
