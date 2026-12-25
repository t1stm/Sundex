using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor.Terrain;

/// <summary>Which handle of a spline control point is hovered or dragged.</summary>
public enum SplineHandleKind : byte
{
    Point = 0,
    TangentIn = 1,
    TangentOut = 2
}

/// <summary>
///     Spline authoring helpers: 3D overlay drawing, node/tangent/segment picking, and the props scattered along a
///     spline. <see cref="SplineLayers" /> keeps the terrain in step.
/// </summary>
public static class SplineTool
{
    private static readonly Vector4 SplineColor = new(0.25f, 0.85f, 1.0f, 0.95f);
    private static readonly Vector4 ActiveSplineColor = new(1.0f, 0.85f, 0.25f, 1.0f);
    private static readonly Vector4 CorridorColor = new(0.35f, 0.92f, 0.65f, 0.70f);
    private static readonly Vector4 ShoulderColor = new(0.95f, 0.65f, 0.25f, 0.45f);
    private static readonly Vector4 TangentColor = new(0.95f, 0.45f, 0.85f, 0.90f);

    /// <summary>
    ///     What scattering <paramref name="mesh" /> along a spline adds, changes and removes. The same model already
    ///     scattered on the same side of the spline takes the new spacing and offset instead of getting a second row.
    /// </summary>
    public static List<(LevelObject? Before, LevelObject? After)> Scatter(World world, LevelSpline spline, string mesh,
        IReadOnlyList<LevelObject> objects)
    {
        var plan = new List<(LevelObject? Before, LevelObject? After)>();
        var row = new List<LevelObject>();
        foreach (var obj in objects)
            if (obj.SplineLink is { } existing && existing.SplineId == spline.Id &&
                MathF.Sign(existing.Offset.X) == MathF.Sign(spline.ScatterOffset.X) &&
                string.Equals(obj.Mesh, mesh, StringComparison.OrdinalIgnoreCase))
                row.Add(obj);
        var link = LinkTo(spline, row.Count > 0 ? row[0].SplineLink!.SetId : Guid.NewGuid());
        PlaceAlong(world, spline, link, row, new LevelObject { Mesh = mesh, Layer = spline.Name, Tags = ["spline"] }, plan);
        return plan;
    }

    internal static SplinePropLink LinkTo(LevelSpline spline, Guid setId) =>
        new(spline.Id, setId, spline.ScatterSpacing, spline.ScatterOffset, spline.ScatterAlignTangent);

    /// <summary>
    ///     Where what's scattered by <paramref name="link" /> stands: evenly along the spline, off it by the link's offset
    ///     and that far above the ground there, with the yaw that faces along the spline, in degrees.
    /// </summary>
    internal static List<(Vector3 Position, float Yaw)> Places(World world, LevelSpline spline, SplinePropLink link)
    {
        var samples = LevelSplineMath.SampleBySpacing(spline, MathF.Max(0.5f, link.Spacing));
        var places = new List<(Vector3 Position, float Yaw)>(samples.Count);
        foreach (var sample in samples)
        {
            var along = sample.Tangent.Xz;
            along = along.LengthSquared < 1e-6f ? Vector2.UnitY : Vector2.Normalize(along);
            var at = sample.Position.Xz + new Vector2(-along.Y, along.X) * link.Offset.X + along * link.Offset.Z;
            places.Add((new Vector3(at.X, world.HeightAt(at.X, at.Y, sample.Position.Y + 0.5f) + link.Offset.Y, at.Y),
                MathHelper.RadiansToDegrees(MathF.Atan2(along.X, along.Y))));
        }
        return places;
    }

    /// <summary>What has to change for the props scattered along a spline to stand along it and on the ground again.</summary>
    public static List<(LevelObject? Before, LevelObject? After)> FollowSpline(World world, LevelSpline spline,
        IReadOnlyList<LevelObject> objects)
    {
        var plan = new List<(LevelObject? Before, LevelObject? After)>();
        var rows = new Dictionary<Guid, List<LevelObject>>();
        foreach (var obj in objects)
        {
            if (obj.SplineLink is not { } link || link.SplineId != spline.Id) continue;
            if (!rows.TryGetValue(link.SetId, out var row)) rows[link.SetId] = row = [];
            row.Add(obj);
        }
        foreach (var row in rows.Values) PlaceAlong(world, spline, row[0].SplineLink!, row, row[^1], plan);
        return plan;
    }

    // Moves a row of props to their places along the spline, copies the template for places past its end, and drops
    // the props past the spline's end. Everything else about a prop stays as it was edited.
    private static void PlaceAlong(World world, LevelSpline spline, SplinePropLink link, List<LevelObject> row,
        LevelObject template, List<(LevelObject? Before, LevelObject? After)> plan)
    {
        // Too few points to be a line: the props wait where they are for the next one.
        if (spline.Points.Count < 2) return;
        var places = Places(world, spline, link);
        var name = Path.GetFileNameWithoutExtension(template.Mesh).Split('.')[0];
        for (var i = 0; i < Math.Max(row.Count, places.Count); i++)
        {
            if (i >= places.Count)
            {
                plan.Add((row[i], null));
                continue;
            }

            var before = i < row.Count ? row[i] : null;
            var prop = before ?? template with { Id = Guid.NewGuid(), Name = $"{name}_{i + 1}", ParentId = null };
            var after = prop with
            {
                SplineLink = link,
                Position = places[i].Position,
                Rotation = link.AlignTangent ? new Vector3(0f, places[i].Yaw, 0f) : prop.Rotation
            };
            if (after != before) plan.Add((before, after));
        }
    }

    // The line last drawn along a spline.
    private sealed record MiddleLine(LevelSpline Spline, long Revision, Vector3[] Points);

    private static readonly Dictionary<Guid, MiddleLine> MiddleLines = [];
    private static World? _middleLinesOf;
    private static long _lastRevision;

    // Lines that the ground may have changed under, on their way. A river of many kilometres takes too long for a frame.
    private static Task<MiddleLine[]>? _refresh;

    private static MiddleLine MiddleOf(World world, LevelSpline spline, long revision)
    {
        // Over the crown of a paved road.
        var lift = spline.Road is null ? 0.25f : 0.15f + RoadProfile.Lift + RoadPath.Camber * MathF.Max(0.25f, spline.Width * 0.5f);
        var line = LevelSplineMath.SamplePolyline(spline, StepsPerSegment, throughPoints: true);
        var points = new Vector3[line.Count];
        for (var i = 0; i < points.Length; i++)
        {
            var at = line[i].Position;
            if (spline.Stamp is not null) at.Y = LevelSplineMath.EvaluateGradedHeight(spline, line[i].SegmentIndex, line[i].SegmentT);
            // Not through the heights kept for the frame, since this runs on other threads as well.
            points[i] = new Vector3(at.X, MathF.Max(at.Y, world.HeightAt(at.X, at.Z)) + lift, at.Z);
        }
        return new MiddleLine(spline, revision, points);
    }

    private const int StepsPerSegment = 16;

    /// <summary>How far away the lines and points of a spline that isn't the active one are drawn.</summary>
    public const float SeenFrom = 500f;

    /// <summary>Draws all splines, corridor edges, control points, and tangent handles into <paramref name="debug" />.</summary>
    public static void DrawSplines(
        DebugDraw3D debug,
        World world,
        IReadOnlyList<LevelSpline> splines,
        Guid? activeSplineId,
        int selectedPointIndex,
        in GizmoView view)
    {
        if (_middleLinesOf != world)
        {
            MiddleLines.Clear();
            (_middleLinesOf, _refresh) = (world, null);
        }
        if (_refresh is { IsCompleted: true })
        {
            foreach (var line in _refresh.Result) MiddleLines[line.Spline.Id] = line;
            // Those of splines left behind.
            if (MiddleLines.Count > splines.Count * 2 + 1000)
            {
                var near = new HashSet<Guid>(splines.Count);
                foreach (var spline in splines) near.Add(spline.Id);
                foreach (var id in MiddleLines.Keys)
                    if (!near.Contains(id)) MiddleLines.Remove(id);
            }
            _refresh = null;
        }
        // While something is being dragged, only the spline that it's about keeps up.
        var revision = world.Level?.Revision ?? 0;
        var isChanging = revision != _lastRevision;
        _lastRevision = revision;
        var stale = new List<LevelSpline>();
        foreach (var spline in splines)
        {
            var active = spline.Id == activeSplineId;
            var mainCol = active ? ActiveSplineColor : SplineColor;

            if (spline.Points.Count >= 2)
            {
                var known = MiddleLines.GetValueOrDefault(spline.Id);
                if (known is null || known.Revision != revision || !ReferenceEquals(known.Spline, spline))
                {
                    if (active) MiddleLines[spline.Id] = known = MiddleOf(world, spline, revision);
                    else stale.Add(spline);
                }
                var middle = known?.Points ?? [];
                for (var i = 0; i < middle.Length - 1; i++)
                    if (active || IsSeen(middle[i], view)) debug.Line(middle[i], middle[i + 1], mainCol, width: active ? 3f : 2f);
            }

            if (active && spline.Points.Count >= 2)
            {
                var poly = LevelSplineMath.SamplePolyline(spline, StepsPerSegment);
                var halfW = MathF.Max(0.25f, spline.Width * 0.5f);
                var outerW = halfW + MathF.Max(0f, spline.BlendWidth);
                var stamped = spline.Stamp is not null;

                for (var i = 0; i < poly.Count - 1; i++)
                {
                    var pA = poly[i].Position;
                    var pB = poly[i + 1].Position;
                    if (stamped)
                    {
                        pA.Y = LevelSplineMath.EvaluateGradedHeight(spline, poly[i].SegmentIndex, poly[i].SegmentT);
                        pB.Y = LevelSplineMath.EvaluateGradedHeight(spline, poly[i + 1].SegmentIndex, poly[i + 1].SegmentT);
                    }
                    var tA = HorizontalRight(poly[i].Tangent);
                    var tB = HorizontalRight(poly[i + 1].Tangent);

                    debug.Line(
                        LiftAboveGround(world, pA + tA * halfW, 0.2f),
                        LiftAboveGround(world, pB + tB * halfW, 0.2f),
                        CorridorColor, width: 1.5f);
                    debug.Line(
                        LiftAboveGround(world, pA - tA * halfW, 0.2f),
                        LiftAboveGround(world, pB - tB * halfW, 0.2f),
                        CorridorColor, width: 1.5f);

                    if (spline.BlendWidth > 0.1f)
                    {
                        var outerA1 = pA + tA * outerW;
                        var outerB1 = pB + tB * outerW;
                        var outerA2 = pA - tA * outerW;
                        var outerB2 = pB - tB * outerW;
                        // Inside a bend tighter than the corridor is wide, the edge runs backwards.
                        var ahead = (pB - pA).Xz;
                        if (Vector2.Dot((outerB1 - outerA1).Xz, ahead) > 0f) debug.Line(
                            stamped ? OnGround(world, outerA1, 0.15f) : LiftAboveGround(world, outerA1, 0.15f),
                            stamped ? OnGround(world, outerB1, 0.15f) : LiftAboveGround(world, outerB1, 0.15f),
                            ShoulderColor, width: 1f);
                        if (Vector2.Dot((outerB2 - outerA2).Xz, ahead) > 0f) debug.Line(
                            stamped ? OnGround(world, outerA2, 0.15f) : LiftAboveGround(world, outerA2, 0.15f),
                            stamped ? OnGround(world, outerB2, 0.15f) : LiftAboveGround(world, outerB2, 0.15f),
                            ShoulderColor, width: 1f);
                    }
                }
            }

            // Control points and tangent handles
            for (var p = 0; p < spline.Points.Count; p++)
            {
                var pt = spline.Points[p];
                if (!active && !IsSeen(pt.Position, view)) continue;
                var isSelected = active && p == selectedPointIndex;
                var col = isSelected ? Vector4.One : mainCol;
                var pos = pt.Position;
                // Seen from high above, a handle keeps a size that can be aimed at.
                var r = MathF.Max(isSelected ? 0.55f : 0.38f, view.WorldPerPixel(pos) * (isSelected ? 6f : 4.5f));
                debug.WireBox(Matrix4.CreateTranslation(pos), new Vector3(-r), new Vector3(r), col, DebugDepth.OnTop, isSelected ? 2.5f : 1.5f);

                if (!isSelected || spline.Points.Count < 2) continue;
                var tangents = LevelSplineMath.Tangents(spline, p);
                foreach (var tangent in (ReadOnlySpan<Vector3>)[tangents.In, tangents.Out])
                {
                    if (tangent.LengthSquared < 1e-4f) continue;
                    var handle = pos + tangent;
                    debug.Line(pos, handle, TangentColor, DebugDepth.OnTop, 1.5f);
                    var h = MathF.Max(0.25f, view.WorldPerPixel(handle) * 4f);
                    debug.WireBox(Matrix4.CreateTranslation(handle), new Vector3(-h), new Vector3(h), TangentColor, DebugDepth.OnTop, 1.5f);
                }
            }
        }
        if (stale.Count == 0 || isChanging || _refresh is not null) return;
        _refresh = Streaming.Run(() =>
        {
            var lines = new MiddleLine[stale.Count];
            Parallel.For(0, lines.Length, Streaming.Parallel, i => lines[i] = MiddleOf(world, stale[i], revision));
            return lines;
        });
    }

    // Over the ground, so that they stay as the camera climbs.
    private static bool IsSeen(Vector3 at, in GizmoView view) => (at.Xz - view.Position.Xz).LengthSquared < SeenFrom * SeenFrom;

    /// <summary>Picks the nearest control point or tangent handle along a camera ray.</summary>
    public static bool PickHandle(
        IReadOnlyList<LevelSpline> splines,
        Guid? activeSplineId,
        int selectedPointIndex,
        Vector3 rayOrigin,
        Vector3 rayDir,
        float hitRadius,
        out Guid splineId,
        out int pointIndex,
        out SplineHandleKind handleKind)
    {
        var bestSpline = Guid.Empty;
        var bestPoint = -1;
        var bestKind = SplineHandleKind.Point;
        var bestDist = float.MaxValue;

        foreach (var spline in splines)
        {
            for (var i = 0; i < spline.Points.Count; i++)
            {
                var pt = spline.Points[i];
                TestPoint(spline.Id, i, SplineHandleKind.Point, pt.Position, hitRadius);
                if (spline.Id == activeSplineId && i == selectedPointIndex)
                {
                    var (tangentIn, tangentOut) = LevelSplineMath.Tangents(spline, i);
                    if (tangentIn.LengthSquared > 1e-4f)
                        TestPoint(spline.Id, i, SplineHandleKind.TangentIn, pt.Position + tangentIn, hitRadius * 0.8f);
                    if (tangentOut.LengthSquared > 1e-4f)
                        TestPoint(spline.Id, i, SplineHandleKind.TangentOut, pt.Position + tangentOut, hitRadius * 0.8f);
                }
            }
        }

        splineId = bestSpline;
        pointIndex = bestPoint;
        handleKind = bestKind;
        return bestPoint >= 0;

        void TestPoint(Guid id, int idx, SplineHandleKind kind, Vector3 center, float radius)
        {
            var toCenter = center - rayOrigin;
            var proj = Vector3.Dot(toCenter, rayDir);
            if (proj <= 0f) return;
            var closest = rayOrigin + rayDir * proj;
            var dist = (closest - center).Length;
            var scaledRadius = MathF.Max(radius, proj * 0.025f);
            // The one nearest the cursor, not the nearest to the camera.
            var off = dist / scaledRadius;
            if (off <= 1f && off < bestDist)
            {
                bestDist = off;
                bestSpline = id;
                bestPoint = idx;
                bestKind = kind;
            }
        }
    }

    /// <summary>The spline whose road, trail or line runs through a place, the narrowest first, or null.</summary>
    public static LevelSpline? SplineAt(IReadOnlyList<LevelSpline> splines, Vector2 at)
    {
        LevelSpline? found = null;
        foreach (var spline in splines)
        {
            if (found is not null && found.Width <= spline.Width) continue;
            var line = LevelSplineMath.SamplePolyline(spline, stepsPerSegment: 16);
            if (LevelSplineMath.ClosestPointXZ(line, spline, at, out var distance, out _, out _, out _, out _) &&
                distance <= MathF.Max(1.5f, spline.Width * 0.5f)) found = spline;
        }
        return found;
    }

    /// <summary>The spline with another point at one of its ends, and which one that is.</summary>
    public static LevelSpline Extend(LevelSpline spline, bool atStart, Vector3 to, out int added)
    {
        var points = new List<LevelSplinePoint>(spline.Points);
        added = atStart ? 0 : points.Count;
        points.Insert(added, new LevelSplinePoint(to));
        return spline with { Points = points };
    }

    /// <summary>
    ///     Brings every point between the ends halfway to the even slope between its neighbours, so that a road laid over
    ///     bumps stops following each of them.
    /// </summary>
    public static LevelSpline SoftenSlopes(LevelSpline spline)
    {
        var points = spline.Points.ToArray();
        for (var i = 0; i < points.Length; i++)
        {
            if (!spline.Closed && (i == 0 || i == points.Length - 1)) continue;
            var before = spline.Points[(i + points.Length - 1) % points.Length].Position;
            var after = spline.Points[(i + 1) % points.Length].Position;
            var at = points[i].Position;
            var (from, to) = ((at - before).Xz.Length, (after - at).Xz.Length);
            var even = float.Lerp(before.Y, after.Y, from / MathF.Max(1e-3f, from + to));
            points[i] = points[i] with { Position = at with { Y = (at.Y + even) * 0.5f } };
        }
        return spline with { Points = points };
    }

    /// <summary>The spline curving evenly through its points, without the tangents that were set by hand.</summary>
    public static LevelSpline SmoothCurve(LevelSpline spline)
    {
        var points = spline.Points.ToArray();
        for (var i = 0; i < points.Length; i++) points[i] = new LevelSplinePoint(points[i].Position);
        return spline with { Points = points, Even = true };
    }

    /// <summary>The length and the steepest slope of the segment that starts at a point, for the readout while editing.</summary>
    public static (float Length, float Slope) MeasureSegment(LevelSpline spline, int segment)
    {
        const int steps = 16;
        var (length, steepest) = (0f, 0f);
        for (var i = 1; i <= steps; i++)
        {
            var run = (LevelSplineMath.EvaluatePosition(spline, segment, (float)i / steps) -
                       LevelSplineMath.EvaluatePosition(spline, segment, (float)(i - 1) / steps)).Xz.Length;
            var rise = LevelSplineMath.EvaluateGradedHeight(spline, segment, (float)i / steps) -
                       LevelSplineMath.EvaluateGradedHeight(spline, segment, (float)(i - 1) / steps);
            length += run;
            steepest = MathF.Max(steepest, MathF.Abs(rise) / MathF.Max(run, 0.01f));
        }
        return (length, steepest);
    }

    /// <summary>Draws the segment that a click would add.</summary>
    public static void DrawNext(DebugDraw3D debug, World world, LevelSpline extended, int segment)
    {
        const int steps = 24;
        var from = LevelSplineMath.EvaluatePosition(extended, segment, 0f);
        for (var i = 1; i <= steps; i++)
        {
            var to = LevelSplineMath.EvaluatePosition(extended, segment, (float)i / steps);
            to.Y = LevelSplineMath.EvaluateGradedHeight(extended, segment, (float)i / steps);
            debug.Line(LiftAboveGround(world, from, 0.25f), LiftAboveGround(world, to, 0.25f), Vector4.One, width: 2f);
            from = to;
        }
    }

    /// <summary>Inserts a new control point on the closest segment of <paramref name="spline" /> near <paramref name="worldPos" />.</summary>
    public static LevelSpline InsertPointOnClosestSegment(LevelSpline spline, Vector3 worldPos, out int insertedIndex)
    {
        var pts = new List<LevelSplinePoint>(spline.Points);
        if (pts.Count < 2)
        {
            pts.Add(new LevelSplinePoint(worldPos));
            insertedIndex = pts.Count - 1;
            return spline with { Points = pts };
        }

        var poly = LevelSplineMath.SamplePolyline(spline, 16, throughPoints: true);
        LevelSplineMath.ClosestPointXZ(poly, spline, worldPos.Xz, out _, out _, out var closest, out var seg, out _);
        insertedIndex = Math.Clamp(seg + 1, 1, pts.Count);
        pts.Insert(insertedIndex, new LevelSplinePoint(new Vector3(closest.X, worldPos.Y, closest.Z)));
        return spline with { Points = pts };
    }

    // The splines are drawn again every frame, mostly over ground that hasn't changed. Render thread only.
    private static readonly Dictionary<Vector2, float> GroundHeights = [];
    private static (World? World, long Generation, long Revision) _groundHeightsFor;

    private static float GroundHeight(World world, float x, float z)
    {
        var heightsFor = (world, world.LevelGeneration, world.Level?.Revision ?? 0L);
        if (_groundHeightsFor != heightsFor || GroundHeights.Count >= 16384)
        {
            GroundHeights.Clear();
            _groundHeightsFor = heightsFor;
        }
        if (!GroundHeights.TryGetValue(new Vector2(x, z), out var height))
            GroundHeights[new Vector2(x, z)] = height = world.HeightAt(x, z);
        return height;
    }

    private static Vector3 LiftAboveGround(World world, Vector3 p, float lift) =>
        new(p.X, MathF.Max(p.Y, GroundHeight(world, p.X, p.Z)) + lift, p.Z);

    private static Vector3 OnGround(World world, Vector3 p, float lift) =>
        new(p.X, GroundHeight(world, p.X, p.Z) + lift, p.Z);

    private static Vector3 HorizontalRight(Vector3 tangent)
    {
        var xz = new Vector2(tangent.X, tangent.Z);
        if (xz.LengthSquared < 1e-6f) return Vector3.UnitX;
        xz.Normalize();
        return new Vector3(-xz.Y, 0f, xz.X);
    }
}
