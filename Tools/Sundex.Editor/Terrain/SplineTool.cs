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
///     Non-destructive spline authoring helpers: 3D overlay drawing, node/tangent/segment picking,
///     terrain corridor stamping (height grading + material painting + vegetation exclusion), and mesh scattering.
/// </summary>
public static class SplineTool
{
    private static readonly Vector4 SplineColor = new(0.25f, 0.85f, 1.0f, 0.95f);
    private static readonly Vector4 ActiveSplineColor = new(1.0f, 0.85f, 0.25f, 1.0f);
    private static readonly Vector4 CorridorColor = new(0.35f, 0.92f, 0.65f, 0.70f);
    private static readonly Vector4 ShoulderColor = new(0.95f, 0.65f, 0.25f, 0.45f);
    private static readonly Vector4 TangentColor = new(0.95f, 0.45f, 0.85f, 0.90f);

    /// <summary>
    ///     Stamps <paramref name="spline" /> into terrain height and painted surface chunks: grades elevation
    ///     smoothly (monotonically between node heights), paints <see cref="LevelSpline.MaterialId" /> across the
    ///     road width and optional <see cref="LevelSpline.BankMaterialId" /> on shoulders, and optionally adds
    ///     vegetation exclusion boxes if the material itself grows vegetation.
    /// </summary>
    public static IUndoCommand? StampToTerrain(World world, Level level, LevelSpline spline)
    {
        if (spline.Points.Count < 2) return null;

        var polyline = LevelSplineMath.SamplePolyline(spline, stepsPerSegment: 28);
        if (polyline.Count < 2) return null;

        var halfRoad = MathF.Max(0.25f, spline.Width * 0.5f);
        var outer = halfRoad + MathF.Max(0f, spline.BlendWidth);

        float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
        foreach (var s in polyline)
        {
            if (s.Position.X < minX) minX = s.Position.X;
            if (s.Position.X > maxX) maxX = s.Position.X;
            if (s.Position.Z < minZ) minZ = s.Position.Z;
            if (s.Position.Z > maxZ) maxZ = s.Position.Z;
        }

        var gx0 = (int)MathF.Floor(minX - outer - 1f);
        var gx1 = (int)MathF.Ceiling(maxX + outer + 1f);
        var gz0 = (int)MathF.Floor(minZ - outer - 1f);
        var gz1 = (int)MathF.Ceiling(maxZ + outer + 1f);

        var brush = new TerrainBrush();
        brush.BeginStroke($"Stamp spline '{spline.Name}'", 0f);
        var range = level.HeightRange;
        var hasRoadMat = level.Materials[spline.MaterialId] is { Paintable: true };
        var hasBankMat = spline.BankMaterialId is { } bm && level.Materials[bm] is { Paintable: true };

        for (var gz = gz0; gz <= gz1; gz++)
        for (var gx = gx0; gx <= gx1; gx++)
        {
            if (!LevelSplineMath.ClosestPointXZ(polyline, spline, new Vector2(gx, gz),
                    out var dist, out var gradedH, out _, out _, out _))
                continue;
            if (dist >= outer) continue;

            // 1. Height grading: flat across road half-width, smooth shoulder blend out to outer.
            float hWeight;
            if (dist <= halfRoad)
                hWeight = 1f;
            else
            {
                var t = Math.Clamp((dist - halfRoad) / MathF.Max(outer - halfRoad, 1e-4f), 0f, 1f);
                var inv = 1f - t;
                hWeight = inv * inv * (3f - 2f * inv);
            }

            var curH = world.EvalHeight(gx, gz);
            var targetH = Math.Clamp(float.Lerp(curH, gradedH, hWeight), range.Min, range.Max);
            brush.SetHeightSample(world, level, gx, gz, targetH);

            // 2. Material painting: road material inside halfRoad, optional bank material across shoulder.
            if (dist <= halfRoad && hasRoadMat)
            {
                brush.PaintSample(level, gx, gz, spline.MaterialId, 1f);
            }
            else if (dist > halfRoad)
            {
                var shoulderT = Math.Clamp((dist - halfRoad) / MathF.Max(outer - halfRoad, 1e-4f), 0f, 1f);
                var shoulderW = (1f - shoulderT) * (1f - shoulderT) * (3f - 2f * (1f - shoulderT));
                if (hasBankMat)
                    brush.PaintSample(level, gx, gz, spline.BankMaterialId!.Value, shoulderW);
                else if (hasRoadMat)
                    brush.PaintSample(level, gx, gz, spline.MaterialId, shoulderW * 0.85f);
            }
        }

        // Optionally add oriented exclusion rectangles along the corridor when ClearVegetation is requested.
        ExclusionsEditCommand? exclCmd = null;
        if (spline.ClearVegetation)
        {
            var beforeExcl = level.VegetationExclusions.ToArray();
            var exclSamples = LevelSplineMath.SampleBySpacing(spline, MathF.Max(2f, halfRoad * 1.5f));
            for (var i = 0; i < exclSamples.Count - 1; i++)
            {
                var a = exclSamples[i].Position.Xz;
                var b = exclSamples[i + 1].Position.Xz;
                var seg = b - a;
                var len = seg.Length;
                if (len < 0.1f) continue;
                var center = (a + b) * 0.5f;
                var yaw = MathF.Atan2(seg.Y, seg.X);
                var cand = VegetationExclusion.FromCenterHalfExtentsYaw(
                    center, new Vector2(len * 0.5f + 0.5f, halfRoad + 0.5f), yaw);
                if (!ContainsSimilarExclusion(level.VegetationExclusions, cand))
                    level.VegetationExclusions.Add(cand);
            }
            if (level.VegetationExclusions.Count != beforeExcl.Length)
            {
                level.NotifyExclusionsChanged();
                exclCmd = new ExclusionsEditCommand(level, $"Clear vegetation along {spline.Name}",
                    beforeExcl, level.VegetationExclusions.ToArray());
            }
        }

        var chunkCmd = brush.EndStroke(level);
        if (chunkCmd is not null && exclCmd is not null)
            return new CompositeUndoCommand($"Stamp spline {spline.Name}", [chunkCmd, exclCmd]);
        return (IUndoCommand?)chunkCmd ?? exclCmd;
    }

    private static bool ContainsSimilarExclusion(IReadOnlyList<VegetationExclusion> list, in VegetationExclusion cand)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var e = list[i];
            if (MathF.Abs(e.CenterX - cand.CenterX) < 1e-2f &&
                MathF.Abs(e.CenterZ - cand.CenterZ) < 1e-2f &&
                MathF.Abs(e.HalfExtentX - cand.HalfExtentX) < 1e-2f &&
                MathF.Abs(e.HalfExtentZ - cand.HalfExtentZ) < 1e-2f &&
                MathF.Abs(e.CosYaw - cand.CosYaw) < 1e-3f &&
                MathF.Abs(e.SinYaw - cand.SinYaw) < 1e-3f)
                return true;
        }
        return false;
    }

    /// <summary>
    ///     Scatters instances of <see cref="LevelSpline.ScatterMesh" /> along <paramref name="spline" /> at
    ///     <see cref="LevelSpline.ScatterSpacing" /> metres, grounded on terrain and aligned to the spline tangent.
    /// </summary>
    public static List<LevelObject> BuildScatteredObjects(World world, LevelSpline spline)
    {
        if (string.IsNullOrWhiteSpace(spline.ScatterMesh) || spline.Points.Count < 2)
            return [];

        var samples = LevelSplineMath.SampleBySpacing(spline, MathF.Max(0.5f, spline.ScatterSpacing));
        var meshName = Path.GetFileNameWithoutExtension(spline.ScatterMesh).Split('.')[0];
        var objects = new List<LevelObject>(samples.Count);

        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            var tanXZ = new Vector2(s.Tangent.X, s.Tangent.Z);
            if (tanXZ.LengthSquared < 1e-6f) tanXZ = Vector2.UnitY;
            else tanXZ.Normalize();
            var rightXZ = new Vector2(-tanXZ.Y, tanXZ.X);

            var posXZ = s.Position.Xz + rightXZ * spline.ScatterOffset;
            var groundY = world.HeightAt(posXZ.X, posXZ.Y);
            var rot = Vector3.Zero;
            if (spline.ScatterAlignTangent)
            {
                var yawDeg = MathHelper.RadiansToDegrees(MathF.Atan2(tanXZ.X, tanXZ.Y));
                rot = new Vector3(0f, yawDeg, 0f);
            }

            objects.Add(new LevelObject
            {
                Name = $"{meshName}_{i + 1}",
                Mesh = spline.ScatterMesh,
                Position = new Vector3(posXZ.X, groundY, posXZ.Y),
                Rotation = rot,
                Layer = spline.Name,
                Tags = ["spline"]
            });
        }

        return objects;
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

                for (var i = 0; i < poly.Count - 1; i++)
                {
                    var a = LiftAboveGround(world, poly[i].Position, 0.25f);
                    var b = LiftAboveGround(world, poly[i + 1].Position, 0.25f);
                    debug.Line(a, b, mainCol, width: active ? 3f : 2f);

                    if (!active) continue;
                    var tA = HorizontalRight(poly[i].Tangent);
                    var tB = HorizontalRight(poly[i + 1].Tangent);

                    debug.Line(
                        LiftAboveGround(world, poly[i].Position + tA * halfW, 0.2f),
                        LiftAboveGround(world, poly[i + 1].Position + tB * halfW, 0.2f),
                        CorridorColor, width: 1.5f);
                    debug.Line(
                        LiftAboveGround(world, poly[i].Position - tA * halfW, 0.2f),
                        LiftAboveGround(world, poly[i + 1].Position - tB * halfW, 0.2f),
                        CorridorColor, width: 1.5f);

                    if (spline.BlendWidth > 0.1f)
                    {
                        debug.Line(
                            LiftAboveGround(world, poly[i].Position + tA * outerW, 0.15f),
                            LiftAboveGround(world, poly[i + 1].Position + tB * outerW, 0.15f),
                            ShoulderColor, width: 1f);
                        debug.Line(
                            LiftAboveGround(world, poly[i].Position - tA * outerW, 0.15f),
                            LiftAboveGround(world, poly[i + 1].Position - tB * outerW, 0.15f),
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

    private static Vector3 LiftAboveGround(World world, Vector3 p, float lift) =>
        new(p.X, MathF.Max(p.Y, world.HeightAt(p.X, p.Z)) + lift, p.Z);

    private static Vector3 HorizontalRight(Vector3 tangent)
    {
        var xz = new Vector2(tangent.X, tangent.Z);
        if (xz.LengthSquared < 1e-6f) return Vector3.UnitX;
        xz.Normalize();
        return new Vector3(-xz.Y, 0f, xz.X);
    }
}
