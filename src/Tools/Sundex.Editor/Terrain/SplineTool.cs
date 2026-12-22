using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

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
            places.Add((new Vector3(at.X, world.HeightAt(at.X, at.Y) + link.Offset.Y, at.Y),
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

    /// <summary>Draws all splines, corridor edges, control points, and tangent handles into <paramref name="debug" />.</summary>
    public static void DrawSplines(
        DebugDraw3D debug,
        World world,
        IReadOnlyList<LevelSpline> splines,
        Guid? activeSplineId,
        int selectedPointIndex)
    {
        foreach (var spline in splines)
        {
            var active = spline.Id == activeSplineId;
            var mainCol = active ? ActiveSplineColor : SplineColor;

            if (spline.Points.Count >= 2)
            {
                var poly = LevelSplineMath.SamplePolyline(spline, stepsPerSegment: 16);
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
                    var a = LiftAboveGround(world, pA, 0.25f);
                    var b = LiftAboveGround(world, pB, 0.25f);
                    debug.Line(a, b, mainCol, width: active ? 3f : 2f);

                    if (!active) continue;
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
                        debug.Line(
                            stamped ? OnGround(world, outerA1, 0.15f) : LiftAboveGround(world, outerA1, 0.15f),
                            stamped ? OnGround(world, outerB1, 0.15f) : LiftAboveGround(world, outerB1, 0.15f),
                            ShoulderColor, width: 1f);
                        debug.Line(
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
                var isSelected = active && p == selectedPointIndex;
                var col = isSelected ? Vector4.One : mainCol;
                var pos = pt.Position;
                var r = isSelected ? 0.55f : 0.38f;
                debug.WireBox(Matrix4.CreateTranslation(pos), new Vector3(-r), new Vector3(r), col, DebugDepth.OnTop, isSelected ? 2.5f : 1.5f);

                if (isSelected)
                {
                    if (pt.TangentIn.LengthSquared > 1e-4f)
                    {
                        var handle = pos + pt.TangentIn;
                        debug.Line(pos, handle, TangentColor, DebugDepth.OnTop, 1.5f);
                        debug.WireBox(Matrix4.CreateTranslation(handle), new Vector3(-0.25f), new Vector3(0.25f), TangentColor, DebugDepth.OnTop, 1.5f);
                    }
                    if (pt.TangentOut.LengthSquared > 1e-4f)
                    {
                        var handle = pos + pt.TangentOut;
                        debug.Line(pos, handle, TangentColor, DebugDepth.OnTop, 1.5f);
                        debug.WireBox(Matrix4.CreateTranslation(handle), new Vector3(-0.25f), new Vector3(0.25f), TangentColor, DebugDepth.OnTop, 1.5f);
                    }
                }
            }
        }
    }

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
                    if (pt.TangentIn.LengthSquared > 1e-4f)
                        TestPoint(spline.Id, i, SplineHandleKind.TangentIn, pt.Position + pt.TangentIn, hitRadius * 0.8f);
                    if (pt.TangentOut.LengthSquared > 1e-4f)
                        TestPoint(spline.Id, i, SplineHandleKind.TangentOut, pt.Position + pt.TangentOut, hitRadius * 0.8f);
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
            if (dist <= scaledRadius && proj < bestDist)
            {
                bestDist = proj;
                bestSpline = id;
                bestPoint = idx;
                bestKind = kind;
            }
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

        var poly = LevelSplineMath.SamplePolyline(spline, stepsPerSegment: 16);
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
