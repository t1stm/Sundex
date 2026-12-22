using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Category of a non-destructive 3D spline authored in a level.</summary>
public enum SplineKind : byte
{
    Road = 0,
    Trail = 1,
    River = 2,
    Fence = 3,
    Custom = 4
}

/// <summary>
///     One control point of a <see cref="LevelSpline" />. When <see cref="TangentIn" /> and <see cref="TangentOut" />
///     are zero, smooth Catmull-Rom tangents are derived from neighboring points automatically.
/// </summary>
public readonly record struct LevelSplinePoint(Vector3 Position, Vector3 TangentIn = default, Vector3 TangentOut = default);

/// <summary>
///     Where a <see cref="LevelSpline" /> meets another one and takes its height. <see cref="At" /> is the segment plus how far
///     along it that is, from 0 to 1.
/// </summary>
public readonly record struct SplineJoin(float At, float Height);

/// <summary>Non-destructive road, trail, river, or prop-scattering spline stored in <c>level.snx.json</c>.</summary>
public sealed record LevelSpline
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Spline";
    public SplineKind Kind { get; init; } = SplineKind.Road;
    public bool Closed { get; init; }
    public float Width { get; init; } = 3.5f;
    public float BlendWidth { get; init; } = 2.0f;
    public byte MaterialId { get; init; } = SurfaceMaterialTable.BuiltInDirt;
    public byte? BankMaterialId { get; init; }
    public bool ClearVegetation { get; init; } = true;

    /// <summary>How deep stamping a <see cref="SplineKind.River" /> carves its channel, in metres.</summary>
    public float ChannelDepth { get; init; } = 1.6f;

    /// <summary>What a road is paved with and what's beside and on it, or null when it's only painted on the ground.</summary>
    public RoadProfile? Road { get; init; }

    public string ScatterMesh { get; init; } = "";
    public float ScatterSpacing { get; init; } = 4.0f;

    /// <summary>Where scattered props stand from the spline: right of it, above the ground and forward along it, in metres.</summary>
    public Vector3 ScatterOffset { get; init; }

    public bool ScatterAlignTangent { get; init; } = true;
    public IReadOnlyList<LevelSplinePoint> Points { get; init; } = [];

    /// <summary>
    ///     Whether it curves and climbs evenly through its points. Splines saved before that was there keep their shape, which
    ///     the terrain was stamped to, until they're edited.
    /// </summary>
    public bool Even { get; init; } = true;

    /// <summary>The heights it takes from the splines it meets, in order along it. Stamping sets them.</summary>
    public IReadOnlyList<SplineJoin> Joins { get; init; } = [];

    /// <summary>What stamping this spline into the terrain changed, or null while it isn't stamped.</summary>
    public SplineStamp? Stamp { get; init; }
}

/// <summary>
///     Links a prop or a prefab instance to the spline it was scattered along, so it follows the spline. What was
///     scattered together shares a <see cref="SetId" />. <see cref="Offset" /> is as <see cref="LevelSpline.ScatterOffset" />.
/// </summary>
public sealed record SplinePropLink(Guid SplineId, Guid SetId, float Spacing, Vector3 Offset, bool AlignTangent);

/// <summary>One terrain sample under a spline's stamp: its stored height delta and surface before and after it.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct SplineStampSample(
    int X, int Z, float HeightBefore, float HeightAfter, uint SurfaceBefore, uint SurfaceAfter);

/// <summary>
///     What stamping a <see cref="LevelSpline" /> changed: the samples it graded or painted and the vegetation
///     exclusions it needs. Stamps are layers over the ground, a higher <see cref="Order" /> over a lower one. What
///     differs from a layer's "after" was edited on top of it.
/// </summary>
public sealed record SplineStamp(
    IReadOnlyList<SplineStampSample> Samples,
    IReadOnlyList<VegetationExclusion> Exclusions,
    int Order)
{
    private const int Version = -2;
    private const int HeaderBytes = 16;

    // The first format started with its sample count, which is never negative, and kept only the height a stamp added.
    private const int FirstHeaderBytes = 12;
    private const int FirstSampleBytes = 20;
    private const int FirstFormatOrder = -1;

    /// <summary>The stamp as one base64 string, for <c>level.snx.json</c>.</summary>
    public string Encode()
    {
        var samples = MemoryMarshal.AsBytes((Samples as SplineStampSample[] ?? [.. Samples]).AsSpan());
        var exclusions = MemoryMarshal.AsBytes((Exclusions as VegetationExclusion[] ?? [.. Exclusions]).AsSpan());
        var bytes = new byte[HeaderBytes + samples.Length + exclusions.Length];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), Version);
        BitConverter.TryWriteBytes(bytes.AsSpan(4, 4), Samples.Count);
        BitConverter.TryWriteBytes(bytes.AsSpan(8, 4), Exclusions.Count);
        BitConverter.TryWriteBytes(bytes.AsSpan(12, 4), Order);
        samples.CopyTo(bytes.AsSpan(HeaderBytes));
        exclusions.CopyTo(bytes.AsSpan(HeaderBytes + samples.Length));
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Reads what <see cref="Encode" /> wrote; throws <see cref="InvalidDataException" /> on anything else.</summary>
    public static SplineStamp Decode(string text) => Decode(text, out _);

    /// <summary>
    ///     <see cref="Decode(string)" />, also giving the channel depth that the first format kept here.
    ///     <see cref="UpgradeFirstFormat" /> has to complete such a stamp once the level has its chunks.
    /// </summary>
    internal static SplineStamp Decode(string text, out float? channelDepth)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("A spline's stamp isn't valid base64.", ex);
        }

        channelDepth = null;
        if (bytes.Length < FirstHeaderBytes) throw new InvalidDataException("A spline's stamp is truncated.");
        var first = BitConverter.ToInt32(bytes, 0) >= 0;
        if (!first && (BitConverter.ToInt32(bytes, 0) != Version || bytes.Length < HeaderBytes))
            throw new InvalidDataException("A spline's stamp has an unknown version.");
        var header = first ? FirstHeaderBytes : HeaderBytes;
        var sampleSize = first ? FirstSampleBytes : Unsafe.SizeOf<SplineStampSample>();
        var exclusionSize = Unsafe.SizeOf<VegetationExclusion>();
        var sampleCount = BitConverter.ToInt32(bytes, first ? 0 : 4);
        var exclusionCount = BitConverter.ToInt32(bytes, first ? 4 : 8);
        if (sampleCount < 0 || exclusionCount < 0 ||
            bytes.Length != header + (long)sampleCount * sampleSize + (long)exclusionCount * exclusionSize)
            throw new InvalidDataException("A spline's stamp has the wrong length.");

        SplineStampSample[] samples;
        if (first)
        {
            var depth = BitConverter.ToSingle(bytes, 8);
            channelDepth = float.IsFinite(depth) && depth > 0f ? depth : null;
            samples = new SplineStampSample[sampleCount];
            for (var i = 0; i < sampleCount; i++)
            {
                var at = header + i * sampleSize;
                samples[i] = new SplineStampSample(BitConverter.ToInt32(bytes, at), BitConverter.ToInt32(bytes, at + 4),
                    0f, BitConverter.ToSingle(bytes, at + 8),
                    BitConverter.ToUInt32(bytes, at + 12), BitConverter.ToUInt32(bytes, at + 16));
            }
        }
        else
        {
            samples = MemoryMarshal.Cast<byte, SplineStampSample>(bytes.AsSpan(header, sampleCount * sampleSize)).ToArray();
        }
        foreach (var sample in samples)
            if (!float.IsFinite(sample.HeightBefore) || !float.IsFinite(sample.HeightAfter))
                throw new InvalidDataException("A spline's stamp has a non-finite height.");
        var exclusions = MemoryMarshal.Cast<byte, VegetationExclusion>(
            bytes.AsSpan(header + sampleCount * sampleSize, exclusionCount * exclusionSize)).ToArray();
        return new SplineStamp(samples, exclusions, first ? FirstFormatOrder : BitConverter.ToInt32(bytes, 12));
    }

    /// <summary>
    ///     Completes stamps saved in the first format by reading the heights under them off the terrain. Sculpting
    ///     already done on top of one counts as ground.
    /// </summary>
    internal static void UpgradeFirstFormat(Level level)
    {
        Dictionary<(int X, int Z), float>? addedAbove = null;
        for (var i = level.Splines.Count - 1; i >= 0; i--)
        {
            if (level.Splines[i].Stamp is not { Order: FirstFormatOrder } stamp) continue;
            addedAbove ??= [];
            var samples = new SplineStampSample[stamp.Samples.Count];
            for (var n = 0; n < samples.Length; n++)
            {
                var sample = stamp.Samples[n];
                addedAbove.TryGetValue((sample.X, sample.Z), out var above);
                var after = level.SampleHeightDeltaGrid(sample.X, sample.Z) - above;
                addedAbove[(sample.X, sample.Z)] = above + sample.HeightAfter;
                samples[n] = sample with { HeightBefore = after - sample.HeightAfter, HeightAfter = after };
            }
            level.Splines[i] = level.Splines[i] with { Stamp = stamp with { Samples = samples, Order = i } };
        }
    }
}

/// <summary>
///     Oriented 2D exclusion rectangle in world XZ that clears grass and trees without changing terrain surface paint.
///     Layout matches <c>level_data.slang</c> (32 bytes, 8 uint words).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct VegetationExclusion(
    float CenterX,
    float CenterZ,
    float HalfExtentX,
    float HalfExtentZ,
    float CosYaw,
    float SinYaw,
    float Pad0 = 0f,
    float Pad1 = 0f)
{
    public static VegetationExclusion FromCenterHalfExtentsYaw(Vector2 centerXZ, Vector2 halfExtentsXZ, float yawRadians)
    {
        var c = MathF.Cos(yawRadians);
        var s = MathF.Sin(yawRadians);
        return new VegetationExclusion(
            centerXZ.X,
            centerXZ.Y,
            MathF.Max(0f, halfExtentsXZ.X),
            MathF.Max(0f, halfExtentsXZ.Y),
            c,
            s);
    }

    public static VegetationExclusion FromWorldAabb(Vector2 minXZ, Vector2 maxXZ) => new(
        (minXZ.X + maxXZ.X) * 0.5f,
        (minXZ.Y + maxXZ.Y) * 0.5f,
        MathF.Max(0f, (maxXZ.X - minXZ.X) * 0.5f),
        MathF.Max(0f, (maxXZ.Y - minXZ.Y) * 0.5f),
        1f,
        0f);

    /// <summary>Axis-aligned XZ bounds enclosing this oriented rectangle.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (Vector2 MinXZ, Vector2 MaxXZ) WorldAabb()
    {
        var ac = MathF.Abs(CosYaw);
        var as_ = MathF.Abs(SinYaw);
        var rx = HalfExtentX * ac + HalfExtentZ * as_;
        var rz = HalfExtentX * as_ + HalfExtentZ * ac;
        return (new Vector2(CenterX - rx, CenterZ - rz), new Vector2(CenterX + rx, CenterZ + rz));
    }

    /// <summary>Exact oriented-box containment test in XZ, matching <c>levelIsVegetationExcluded</c> in Slang.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsXZ(float x, float z)
    {
        var dx = x - CenterX;
        var dz = z - CenterZ;
        var lx = dx * CosYaw + dz * SinYaw;
        var lz = -dx * SinYaw + dz * CosYaw;
        return MathF.Abs(lx) <= HalfExtentX && MathF.Abs(lz) <= HalfExtentZ;
    }
}

/// <summary>Sampled point along a <see cref="LevelSpline" />.</summary>
public readonly record struct SplineSample(Vector3 Position, Vector3 Tangent, float Distance, int SegmentIndex, float SegmentT);

/// <summary>Cubic Bezier / Catmull-Rom math shared by the editor and runtime consumers of <see cref="LevelSpline" />.</summary>
public static class LevelSplineMath
{
    public static int SegmentCount(LevelSpline spline) =>
        spline.Points.Count < 2 ? 0 : spline.Closed ? spline.Points.Count : spline.Points.Count - 1;

    /// <summary>Returns the cubic Bezier control points (P0, C1, C2, P3) for segment <paramref name="segment" />.</summary>
    public static void GetSegmentControls(
        LevelSpline spline,
        int segment,
        out Vector3 p0,
        out Vector3 c1,
        out Vector3 c2,
        out Vector3 p3)
    {
        var pts = spline.Points;
        var n = pts.Count;
        var i0 = ((segment % n) + n) % n;
        var i1 = (i0 + 1) % n;
        var a = pts[i0];
        var b = pts[i1];

        p0 = a.Position;
        p3 = b.Position;
        if (spline.Even)
        {
            c1 = p0 + Tangents(spline, i0).Out;
            c2 = p3 + Tangents(spline, i1).In;
            return;
        }

        var tanOut = a.TangentOut;
        if (tanOut.LengthSquared < 1e-8f)
        {
            var prev = i0 > 0 ? pts[i0 - 1].Position : spline.Closed ? pts[n - 1].Position : p0 - (p3 - p0);
            tanOut = (p3 - prev) * (1f / 6f);
        }

        var tanIn = b.TangentIn;
        if (tanIn.LengthSquared < 1e-8f)
        {
            var next = i1 + 1 < n ? pts[i1 + 1].Position : spline.Closed ? pts[0].Position : p3 + (p3 - p0);
            tanIn = (p0 - next) * (1f / 6f);
        }

        c1 = p0 + tanOut;
        c2 = p3 + tanIn;
    }

    /// <summary>
    ///     The tangents of a control point: its own, or where it has none, ones that pass it evenly however far away its
    ///     neighbours are.
    /// </summary>
    public static (Vector3 In, Vector3 Out) Tangents(LevelSpline spline, int point)
    {
        var pts = spline.Points;
        var n = pts.Count;
        var at = pts[point];
        Vector3? before = point > 0 ? pts[point - 1].Position : spline.Closed && n > 2 ? pts[n - 1].Position : null;
        Vector3? after = point + 1 < n ? pts[point + 1].Position : spline.Closed && n > 2 ? pts[0].Position : null;
        var into = at.Position - (before ?? at.Position);
        var outOf = (after ?? at.Position) - at.Position;
        var (lengthIn, lengthOut) = (into.Xz.Length, outOf.Xz.Length);
        var direction = lengthIn < 1e-3f ? outOf / MathF.Max(lengthOut, 1e-3f)
            : lengthOut < 1e-3f ? into / lengthIn
            : (into / lengthIn * lengthOut + outOf / lengthOut * lengthIn) / (lengthIn + lengthOut);
        return (at.TangentIn.LengthSquared < 1e-8f ? direction * (-lengthIn / 3f) : at.TangentIn,
            at.TangentOut.LengthSquared < 1e-8f ? direction * (lengthOut / 3f) : at.TangentOut);
    }

    public static Vector3 EvaluatePosition(LevelSpline spline, int segment, float t)
    {
        GetSegmentControls(spline, segment, out var p0, out var c1, out var c2, out var p3);
        return Position(p0, c1, c2, p3, Math.Clamp(t, 0f, 1f));
    }

    private static Vector3 Position(in Vector3 p0, in Vector3 c1, in Vector3 c2, in Vector3 p3, float t)
    {
        var u = 1f - t;
        var uu = u * u;
        var tt = t * t;
        return uu * u * p0 + 3f * uu * t * c1 + 3f * u * tt * c2 + tt * t * p3;
    }

    public static Vector3 EvaluateTangent(LevelSpline spline, int segment, float t)
    {
        GetSegmentControls(spline, segment, out var p0, out var c1, out var c2, out var p3);
        return Direction(p0, c1, c2, p3, Math.Clamp(t, 0f, 1f));
    }

    private static Vector3 Direction(in Vector3 p0, in Vector3 c1, in Vector3 c2, in Vector3 p3, float t)
    {
        var u = 1f - t;
        var d = 3f * u * u * (c1 - p0) + 6f * u * t * (c2 - c1) + 3f * t * t * (p3 - c2);
        return d.LengthSquared > 1e-10f ? Vector3.Normalize(d) : Vector3.UnitZ;
    }

    /// <summary>
    ///     Monotonic longitudinal height along segment <paramref name="segment" /> at parameter <paramref name="t" />, so
    ///     grading a road between two elevations never overshoots or dips.
    /// </summary>
    public static float EvaluateGradedHeight(LevelSpline spline, int segment, float t)
    {
        if (spline.Even) return SplineGrade.Of(spline).HeightAt(segment + Math.Clamp(t, 0f, 1f));
        t = Math.Clamp(t, 0f, 1f);
        var pts = spline.Points;
        var n = pts.Count;
        var i0 = ((segment % n) + n) % n;
        var i1 = (i0 + 1) % n;
        var h0 = pts[i0].Position.Y;
        var h1 = pts[i1].Position.Y;
        // Smoothstep is strictly monotonic on [0, 1] and gives gentle vertical transitions at nodes.
        var s = t * t * (3f - 2f * t);
        return h0 + (h1 - h0) * s;
    }

    /// <summary>Subdivides the spline into a dense polyline with cumulative arc lengths.</summary>
    public static List<SplineSample> SamplePolyline(LevelSpline spline, int stepsPerSegment = 24)
    {
        var segs = SegmentCount(spline);
        if (segs == 0) return [];
        stepsPerSegment = Math.Max(2, stepsPerSegment);
        var samples = new List<SplineSample>(segs * stepsPerSegment + 1);
        var dist = 0f;
        var prev = EvaluatePosition(spline, 0, 0f);
        samples.Add(new SplineSample(prev, EvaluateTangent(spline, 0, 0f), 0f, 0, 0f));

        for (var seg = 0; seg < segs; seg++)
        {
            GetSegmentControls(spline, seg, out var p0, out var c1, out var c2, out var p3);
            for (var s = 1; s <= stepsPerSegment; s++)
            {
                var t = (float)s / stepsPerSegment;
                var pos = Position(p0, c1, c2, p3, t);
                dist += (pos - prev).Length;
                samples.Add(new SplineSample(pos, Direction(p0, c1, c2, p3, t), dist, seg, t));
                prev = pos;
            }
        }
        return samples;
    }

    /// <summary>Samples points at uniform arc-length <paramref name="spacing" /> along the spline.</summary>
    public static List<SplineSample> SampleBySpacing(LevelSpline spline, float spacing, int stepsPerSegment = 24)
    {
        spacing = MathF.Max(0.25f, spacing);
        var poly = SamplePolyline(spline, stepsPerSegment);
        if (poly.Count < 2) return poly;

        var total = poly[^1].Distance;
        var result = new List<SplineSample> { poly[0] };
        var cursor = 1;
        for (var target = spacing; target <= total + 1e-4f; target += spacing)
        {
            while (cursor < poly.Count - 1 && poly[cursor].Distance < target)
                cursor++;
            var a = poly[cursor - 1];
            var b = poly[cursor];
            var span = MathF.Max(1e-5f, b.Distance - a.Distance);
            var alpha = Math.Clamp((target - a.Distance) / span, 0f, 1f);
            var pos = Vector3.Lerp(a.Position, b.Position, alpha);
            var tan = Vector3.Lerp(a.Tangent, b.Tangent, alpha);
            tan = tan.LengthSquared > 1e-10f ? Vector3.Normalize(tan) : a.Tangent;
            result.Add(new SplineSample(pos, tan, target, b.SegmentIndex, float.Lerp(a.SegmentT, b.SegmentT, alpha)));
        }
        return result;
    }

    /// <summary>Finds the closest point in XZ on a pre-sampled polyline and returns distance, graded height, and tangent.</summary>
    public static bool ClosestPointXZ(
        IReadOnlyList<SplineSample> polyline,
        LevelSpline spline,
        Vector2 pointXZ,
        out float distanceXZ,
        out float gradedHeight,
        out Vector3 closestPos,
        out int bestSegment,
        out float bestSegmentT)
    {
        distanceXZ = float.MaxValue;
        gradedHeight = 0f;
        closestPos = Vector3.Zero;
        bestSegment = 0;
        bestSegmentT = 0f;
        if (polyline.Count < 2) return false;

        var bestSq = float.MaxValue;
        var bestIdx = 0;
        var bestAlpha = 0f;

        for (var i = 0; i < polyline.Count - 1; i++)
        {
            var a = polyline[i].Position.Xz;
            var b = polyline[i + 1].Position.Xz;
            var ab = b - a;
            var lenSq = ab.LengthSquared;
            var alpha = lenSq > 1e-10f ? Math.Clamp(Vector2.Dot(pointXZ - a, ab) / lenSq, 0f, 1f) : 0f;
            var proj = a + ab * alpha;
            var dSq = (pointXZ - proj).LengthSquared;
            if (dSq < bestSq)
            {
                bestSq = dSq;
                bestIdx = i;
                bestAlpha = alpha;
            }
        }

        var sa = polyline[bestIdx];
        var sb = polyline[bestIdx + 1];
        distanceXZ = MathF.Sqrt(bestSq);
        closestPos = Vector3.Lerp(sa.Position, sb.Position, bestAlpha);
        bestSegment = sb.SegmentIndex;
        var ta = sa.SegmentIndex == sb.SegmentIndex ? sa.SegmentT : 0f;
        bestSegmentT = float.Lerp(ta, sb.SegmentT, bestAlpha);
        gradedHeight = EvaluateGradedHeight(spline, bestSegment, bestSegmentT);
        return true;
    }
}
