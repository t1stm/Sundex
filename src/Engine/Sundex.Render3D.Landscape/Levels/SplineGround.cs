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
    private const float ClearBand = 2f;

    /// <summary>One segment of a stamped spline that reaches a chunk.</summary>
    internal readonly record struct Piece(Cut Cut, int Segment);

    /// <summary>A stamped spline in the grid.</summary>
    internal sealed class Cut(LevelSpline spline)
    {
        public LevelSpline Spline = spline;
    }

    private readonly ConcurrentDictionary<Vector2i, Piece[]> _pieces = new();
    private readonly Dictionary<Guid, Cut> _cuts = [];
    private LevelSpline[] _splines = [];
    private volatile int _count;

    /// <summary>How many chunks have a stamped spline in them.</summary>
    internal int Count => _count;

    internal IEnumerable<Vector2i> Coords
    {
        get
        {
            foreach (var (coord, _) in _pieces) yield return coord;
        }
    }

    internal Piece[]? At(Vector2i coord) => _count > 0 && _pieces.TryGetValue(coord, out var pieces) ? pieces : null;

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
    ///     Takes up the splines that changed and adds the chunks whose ground that may change to <paramref name="touched" />.
    ///     Gives false when none changed.
    /// </summary>
    internal bool Sync(List<LevelSpline> level, HashSet<Vector2i> touched)
    {
        var splines = CollectionsMarshal.AsSpan(level);
        var first = 0;
        var shorter = Math.Min(splines.Length, _splines.Length);
        while (first < shorter && ReferenceEquals(splines[first], _splines[first])) first++;
        if (first == splines.Length && first == _splines.Length) return false;
        var last = 0;
        while (last < shorter - first && ReferenceEquals(splines[^(last + 1)], _splines[^(last + 1)])) last++;

        var gone = new Dictionary<Guid, LevelSpline>();
        foreach (var spline in _splines.AsSpan(first, _splines.Length - first - last))
            if (IsStamped(spline)) gone[spline.Id] = spline;
        var now = splines[first..^last];
        foreach (var spline in now)
        {
            if (!IsStamped(spline)) continue;
            if (!gone.Remove(spline.Id, out var before)) Add(spline, touched, null);
            else if (ReferenceEquals(before, spline)) continue;
            else if (SameStamp(before, spline)) _cuts[spline.Id].Spline = spline;
            else
            {
                var changed = ChangedSegments(before, spline);
                Remove(before, touched, changed is { } c ? (c.First, c.LastBefore) : null);
                Add(spline, touched, changed is { } d ? (d.First, d.LastNow) : null);
            }
        }
        foreach (var spline in gone.Values) Remove(spline, touched, null);
        _splines = splines.ToArray();
        return true;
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
            var order = a.Cut.Spline.Stamp!.Value.CompareTo(b.Cut.Spline.Stamp!.Value);
            return order != 0 ? order : a.Cut.Spline.Id.CompareTo(b.Cut.Spline.Id);
        }
    }

    private void Remove(LevelSpline spline, HashSet<Vector2i> touched, (int First, int Last)? changed)
    {
        if (!_cuts.Remove(spline.Id, out var cut)) return;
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

    private static Vector2i ChunkAt(Vector2 at) =>
        new(LevelChunk.FloorDiv32((int)MathF.Floor(at.X)), LevelChunk.FloorDiv32((int)MathF.Floor(at.Y)));

    // The chunks with samples that each segment could reach.
    private static List<(Vector2i Coord, int Segment)> Coverage(LevelSpline spline)
    {
        const float longest = 16f;
        var reach = new Vector2(Reach(spline));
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

    private static RoadProfile? WithoutPlaces(RoadProfile? road) => road is null ? null : road with { Stretches = [], Details = [] };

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
            (a.At - b.At).LengthSquared < 1e-8f && MathF.Abs(a.Height - b.Height) < 1e-4f && (a.Sides - b.Sides).LengthSquared < 1e-4f;
    }

    // Where the spline runs, and how wide and high the road's edges are there.
    private readonly record struct Shape(Vector2 At, float Height, Vector4 Sides);

    private static Shape[] ShapeOf(LevelSpline spline)
    {
        var line = LevelSplineMath.SamplePolyline(spline, StepsPerSegment);
        var road = RoadPath.Create(spline);
        var shape = new Shape[line.Count];
        for (var i = 0; i < shape.Length; i++)
        {
            var sides = Vector4.Zero;
            if (road is not null)
            {
                var along = float.Lerp(road.PointDistances[i / StepsPerSegment],
                    road.PointDistances[Math.Min(i / StepsPerSegment + 1, road.PointDistances.Count - 1)], i % StepsPerSegment / (float)StepsPerSegment);
                var (left, right) = (road.CoverAt(false, along), road.CoverAt(true, along));
                sides = new Vector4(left, right, road.GroundRise(along, -left, false), road.GroundRise(along, right, false));
            }
            shape[i] = new Shape(line[i].Position.Xz, LevelSplineMath.EvaluateGradedHeight(spline, line[i].SegmentIndex, line[i].SegmentT), sides);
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
        foreach (var piece in pieces)
        {
            LevelSplineMath.GetSegmentControls(spline, piece.Segment, out var p0, out var p1, out var p2, out var p3);
            var a = p0.Xz - origin;
            for (var step = 1; step <= StepsPerSegment; step++)
            {
                var b = LevelSplineMath.Position(p0, p1, p2, p3, (float)step / StepsPerSegment).Xz - origin;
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
        }
    }

    // A paved road and the part of it that can be in the chunk.
    private readonly record struct Paved(RoadPath Path, int FirstRow, int LastRow)
    {
        public static Paved? Of(LevelSpline spline, ReadOnlySpan<Piece> pieces)
        {
            if (RoadPath.Create(spline) is not { } path) return null;
            const float margin = 8f;
            return new Paved(path, path.RowAt(path.PointDistances[pieces[0].Segment] - margin),
                path.RowAt(path.PointDistances[pieces[^1].Segment + 1] + margin) + 1);
        }

        public bool TryLocate(Vector2 at, out float along, out float side) => Path.TryLocate(at, FirstRow, LastRow, out along, out side);
    }

    /// <summary>
    ///     The ground of a chunk: <paramref name="under" /> as the splines in it grade it, with <paramref name="over" />, what
    ///     was edited on top of them, over that.
    /// </summary>
    /// <param name="bare">The level's ground without its chunks.</param>
    internal static LevelChunk Compose(Level level, World bare, Vector2i coord, ReadOnlySpan<Piece> pieces, LevelChunk? under, LevelChunk? over, long revision)
    {
        var (heights, surfaces) = under is not null ? under.CloneBuffers() : LevelChunk.CreateEmptyBuffers();
        byte[]? clearing = null;
        var range = level.HeightRange;
        var scratch = Scratch.Own;
        var ground = scratch.Base;
        Array.Fill(ground, float.NaN);
        var roads = new List<Paved>();
        for (var first = 0; first < pieces.Length;)
        {
            var end = first + 1;
            while (end < pieces.Length && ReferenceEquals(pieces[end].Cut, pieces[first].Cut)) end++;
            Grade(pieces[first].Cut.Spline, pieces[first..end]);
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

        void Grade(LevelSpline spline, ReadOnlySpan<Piece> part)
        {
            var reach = Reach(spline);
            Locate(part, spline, coord, reach, scratch);
            var halfWidth = HalfWidth(spline);
            var outer = OuterRadius(spline);
            var shoulder = MathF.Max(outer - halfWidth, 1e-4f);
            var halfClearing = HalfClearing(spline);
            var paints = level.Materials[spline.MaterialId] is { Paintable: true };
            var bank = spline.BankMaterialId is { } id && level.Materials[id] is { Paintable: true } ? id : (byte?)null;
            var paved = Paved.Of(spline, part);
            for (var i = 0; i < LevelChunk.SampleCount; i++)
            {
                if (scratch.DistanceSquared[i] >= reach * reach) continue;
                var distance = MathF.Sqrt(scratch.DistanceSquared[i]);
                if (spline.ClearVegetation && distance < halfClearing + ClearBand)
                {
                    if (clearing is null) Array.Fill(clearing = new byte[LevelChunk.SampleCount], byte.MaxValue);
                    var edge = Math.Clamp((distance - halfClearing) / ClearBand, -1f, 1f);
                    clearing[i] = Math.Min(clearing[i], (byte)MathF.Round(128f + edge * 127f));
                }
                if (distance >= outer) continue;

                var at = new Vector2(coord.X * LevelChunk.Side + (i & 31), coord.Y * LevelChunk.Side + (i >> 5));
                var segment = Math.Min((int)scratch.Place[i], LevelSplineMath.SegmentCount(spline) - 1);
                var target = LevelSplineMath.EvaluateGradedHeight(spline, segment, scratch.Place[i] - segment);
                var here = GroundAt(i) + heights[i];
                var weight = 1f;
                var underRoad = false;
                if (paved is { } road)
                {
                    // The ground is dug out under the road and meets the edge of its sidewalk or shoulder.
                    var onRoad = road.TryLocate(at, out var along, out var side);
                    // Its own height there: the spline's is off by the bend of its pieces, which shows where the road is steep.
                    if (onRoad || side != 0f) target = road.Path.At(along).Position.Y;
                    var cover = road.Path.CoverAt(side > 0f, along);
                    underRoad = onRoad && MathF.Abs(side) < cover - 1f;
                    target += road.Path.GroundRise(along, side, beyondEnd: !onRoad && MathF.Abs(side) <= cover);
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
                if (paved is not null)
                    foreach (var below in roads)
                        if ((below.TryLocate(at, out var along, out var side) || side != 0f) &&
                            MathF.Abs(side) < below.Path.CoverAt(side > 0f, along) + 1.5f)
                            target = MathF.Min(target, here);
                heights[i] = Math.Clamp(float.Lerp(here, target, weight), range.Min, range.Max) - GroundAt(i);

                var (material, amount) =
                    // Grass grows up to the pavement unless its bank has a material.
                    paved is not null ? underRoad ? (paints ? spline.MaterialId : (byte?)null, 1f) : (bank, weight)
                    : distance <= halfWidth ? (paints ? spline.MaterialId : (byte?)null, 1f)
                    : bank is not null ? (bank, weight)
                    : (paints ? spline.MaterialId : (byte?)null, weight * 0.85f);
                if (material is { } paint && amount > 0.002f) surfaces[i] = LevelChunk.BlendSurface(surfaces[i], paint, amount);
            }
            if (paved is { } done) roads.Add(done);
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
