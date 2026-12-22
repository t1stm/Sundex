using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Geometric category of a <see cref="LevelWaterBody" />.</summary>
public enum WaterBodyKind : byte
{
    Lake = 0,
    River = 1,
    Ocean = 2
}

/// <summary>
///     Result of querying water at a world XZ coordinate via <see cref="World.QueryWater" /> or
///     <see cref="LevelRuntime.QueryWater" />.
/// </summary>
public readonly record struct WaterSample(
    bool InWater,
    float SurfaceY,
    float Depth,
    Vector2 FlowVelocity,
    Guid WaterBodyId);

/// <summary>
///     Water body authored in a <see cref="Level" /> (<c>waterBodies[]</c> in <c>level.snx.json</c>).
///     Supports flat lakes/ponds (axis-aligned rectangle or closed 2D polygon), spline-linked flowing rivers,
///     and infinite/global ocean planes.
/// </summary>
public sealed record LevelWaterBody
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Water Body";
    public WaterBodyKind Kind { get; init; } = WaterBodyKind.Lake;

    /// <summary>
    ///     World surface elevation (Y, metres) for <see cref="WaterBodyKind.Lake" /> and <see cref="WaterBodyKind.Ocean" />,
    ///     or vertical offset added to the spline's graded height for <see cref="WaterBodyKind.River" /> (typically 0).
    /// </summary>
    public float Elevation { get; init; } = 10f;

    /// <summary>World XZ center for <see cref="WaterBodyKind.Lake" />.</summary>
    public Vector2 Center { get; init; }

    /// <summary>World XZ half-extents in metres for rectangular <see cref="WaterBodyKind.Lake" />.</summary>
    public Vector2 HalfExtents { get; init; } = new(25f, 25f);

    /// <summary>
    ///     Optional closed 2D polygon vertices in local XZ relative to <see cref="Center" />.
    ///     When 3 or more vertices are present, defines the <see cref="WaterBodyKind.Lake" /> footprint instead of
    ///     <see cref="HalfExtents" />.
    /// </summary>
    public IReadOnlyList<Vector2> Polygon { get; init; } = [];

    /// <summary>Linked <see cref="LevelSpline.Id" /> when <see cref="Kind" /> is <see cref="WaterBodyKind.River" />.</summary>
    public Guid? SplineId { get; init; }

    public float WaveScale { get; init; } = 1.0f;
    public float Clarity { get; init; } = 6.0f;
    public Vector3 ShallowColor { get; init; } = new(0.15f, 0.17f, 0.11f);
    public Vector3 DeepColor { get; init; } = new(0.010f, 0.032f, 0.022f);
    public float FoamThreshold { get; init; } = 0.45f;
    public float FlowSpeed { get; init; } = 0.0f;
    public float RefractionStrength { get; init; } = 0.035f;
    public float Roughness { get; init; } = 0.04f;
    public IReadOnlyList<string> Tags { get; init; } = ["swimmable"];
    public bool Enabled { get; init; } = true;

    /// <summary>Returns the world-space XZ bounding box of a lake, or null for infinite oceans.</summary>
    public (Vector2 MinXZ, Vector2 MaxXZ)? ComputeLakeBoundsXZ()
    {
        if (Kind != WaterBodyKind.Lake) return null;
        if (Polygon.Count >= 3)
        {
            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);
            for (var i = 0; i < Polygon.Count; i++)
            {
                var p = Center + Polygon[i];
                min = Vector2.ComponentMin(min, p);
                max = Vector2.ComponentMax(max, p);
            }
            return (min, max);
        }
        var hx = MathF.Max(0f, HalfExtents.X);
        var hz = MathF.Max(0f, HalfExtents.Y);
        return (new Vector2(Center.X - hx, Center.Y - hz), new Vector2(Center.X + hx, Center.Y + hz));
    }
}

/// <summary>
///     Compact 32-byte GPU water surface primitive uploaded inside <see cref="LevelGpu" /> (binding 21) so terrain
///     clipmaps, wet-shore shading, and distant tree scatter can suppress underwater vegetation and darken wet banks.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct WaterGpuBox(
    float CenterX,
    float CenterZ,
    float HalfExtentX,
    float HalfExtentZ,
    float CosYaw,
    float SinYaw,
    float Elevation,
    uint Flags)
{
    public const uint FlagGlobalOcean = 1u << 0;

    /// <summary>Not water, but the bounds of the next boxes. How many there are is in the bits from <see cref="CountShift" /> up.</summary>
    public const uint FlagBounds = 1u << 1;
    public const int CountShift = 8;
}

/// <summary>
///     Zero-allocation spatial query index over a <see cref="Level" />'s <see cref="Level.WaterBodies" /> and linked
///     river splines. Used by <see cref="World.QueryWater" />, buoyancy physics, footsteps, and underwater camera checks.
/// </summary>
internal sealed class WaterSpatialIndex
{
    private readonly struct LakeEntry
    {
        public readonly LevelWaterBody Body;
        public readonly Vector2 MinXZ;
        public readonly Vector2 MaxXZ;
        public readonly Vector2[]? WorldPolygon;

        public LakeEntry(LevelWaterBody body)
        {
            Body = body;
            if (body.Polygon.Count >= 3)
            {
                var poly = new Vector2[body.Polygon.Count];
                var min = new Vector2(float.MaxValue);
                var max = new Vector2(float.MinValue);
                for (var i = 0; i < poly.Length; i++)
                {
                    var p = body.Center + body.Polygon[i];
                    poly[i] = p;
                    min = Vector2.ComponentMin(min, p);
                    max = Vector2.ComponentMax(max, p);
                }
                WorldPolygon = poly;
                MinXZ = min;
                MaxXZ = max;
            }
            else
            {
                WorldPolygon = null;
                var hx = MathF.Max(0f, body.HalfExtents.X);
                var hz = MathF.Max(0f, body.HalfExtents.Y);
                MinXZ = new Vector2(body.Center.X - hx, body.Center.Y - hz);
                MaxXZ = new Vector2(body.Center.X + hx, body.Center.Y + hz);
            }
        }
    }

    private readonly struct RiverSeg
    {
        public readonly Vector2 A;
        public readonly Vector2 B;
        public readonly Vector2 MinXZ;
        public readonly Vector2 MaxXZ;
        public readonly float HeightA;
        public readonly float HeightB;
        public readonly Vector2 TangentXZ;
        public readonly float LenSq;

        public RiverSeg(Vector2 a, Vector2 b, float ha, float hb, float halfWidth)
        {
            A = a;
            B = b;
            HeightA = ha;
            HeightB = hb;
            var ab = b - a;
            LenSq = ab.LengthSquared;
            TangentXZ = LenSq > 1e-10f ? ab / MathF.Sqrt(LenSq) : Vector2.UnitY;
            MinXZ = Vector2.ComponentMin(a, b) - new Vector2(halfWidth);
            MaxXZ = Vector2.ComponentMax(a, b) + new Vector2(halfWidth);
        }
    }

    private readonly struct RiverEntry
    {
        public readonly LevelWaterBody Body;
        public readonly LevelSpline Spline;
        public readonly float HalfWidth;
        public readonly Vector2 MinXZ;
        public readonly Vector2 MaxXZ;
        public readonly RiverSeg[] Segments;

        public RiverEntry(LevelWaterBody body, LevelSpline spline)
        {
            Body = body;
            Spline = spline;
            HalfWidth = MathF.Max(0.25f, spline.Width * 0.5f);
            var poly = LevelSplineMath.SamplePolyline(spline, stepsPerSegment: 24);
            if (poly.Count < 2)
            {
                Segments = [];
                MinXZ = new Vector2(float.MaxValue);
                MaxXZ = new Vector2(float.MinValue);
                return;
            }

            var segs = new RiverSeg[poly.Count - 1];
            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);
            for (var i = 0; i < segs.Length; i++)
            {
                var sa = poly[i];
                var sb = poly[i + 1];
                var ta = sa.SegmentIndex == sb.SegmentIndex ? sa.SegmentT : 0f;
                var ha = LevelSplineMath.EvaluateGradedHeight(spline, sb.SegmentIndex, ta);
                var hb = LevelSplineMath.EvaluateGradedHeight(spline, sb.SegmentIndex, sb.SegmentT);
                var seg = new RiverSeg(sa.Position.Xz, sb.Position.Xz, ha, hb, HalfWidth);
                segs[i] = seg;
                min = Vector2.ComponentMin(min, seg.MinXZ);
                max = Vector2.ComponentMax(max, seg.MaxXZ);
            }
            Segments = segs;
            MinXZ = min;
            MaxXZ = max;
        }
    }

    public static readonly WaterSpatialIndex Empty = new([], [], [], [], [], [], 0);

    public readonly LevelWaterBody[] SourceBodies;
    public readonly LevelSpline?[] SourceSplines;
    public readonly WaterGpuBox[] GpuBoxes;
    public readonly long Revision;

    private readonly LakeEntry[] _lakes;
    private readonly RiverEntry[] _rivers;
    private readonly LevelWaterBody[] _oceans;

    private WaterSpatialIndex(
        LevelWaterBody[] sourceBodies,
        LevelSpline?[] sourceSplines,
        LakeEntry[] lakes,
        RiverEntry[] rivers,
        LevelWaterBody[] oceans,
        WaterGpuBox[] gpuBoxes,
        long revision)
    {
        SourceBodies = sourceBodies;
        SourceSplines = sourceSplines;
        _lakes = lakes;
        _rivers = rivers;
        _oceans = oceans;
        GpuBoxes = gpuBoxes;
        Revision = revision;
    }

    public bool HasAny => _lakes.Length > 0 || _rivers.Length > 0 || _oceans.Length > 0;

    public static WaterSpatialIndex Build(Level level, long revision)
    {
        var count = level.WaterBodies.Count;
        if (count == 0) return Empty;

        var srcBodies = new LevelWaterBody[count];
        var srcSplines = new LevelSpline?[count];
        var lakes = new List<LakeEntry>();
        var rivers = new List<RiverEntry>();
        var oceans = new List<LevelWaterBody>();
        var gpuBoxes = new List<WaterGpuBox>();

        for (var i = 0; i < count; i++)
        {
            var body = level.WaterBodies[i];
            srcBodies[i] = body;
            LevelSpline? spline = body.Kind == WaterBodyKind.River && body.SplineId is { } sid
                ? level.FindSpline(sid)
                : null;
            srcSplines[i] = spline;

            if (!body.Enabled) continue;

            switch (body.Kind)
            {
                case WaterBodyKind.Lake:
                {
                    var entry = new LakeEntry(body);
                    lakes.Add(entry);
                    var center = (entry.MinXZ + entry.MaxXZ) * 0.5f;
                    var half = (entry.MaxXZ - entry.MinXZ) * 0.5f;
                    if (entry.WorldPolygon is { } outline)
                    {
                        AddPolygonBoxes(outline, entry.MinXZ, entry.MaxXZ, body.Elevation, gpuBoxes);
                    }
                    else if (half.X > 1e-3f && half.Y > 1e-3f)
                    {
                        gpuBoxes.Add(new WaterGpuBox(center.X, center.Y, half.X, half.Y, 1f, 0f, body.Elevation, 0u));
                    }
                    break;
                }
                case WaterBodyKind.River when spline is not null && spline.Points.Count >= 2:
                {
                    var entry = new RiverEntry(body, spline);
                    if (entry.Segments.Length > 0)
                    {
                        rivers.Add(entry);
                        var samples = LevelSplineMath.SampleBySpacing(spline, MathF.Max(2.5f, entry.HalfWidth * 1.5f));
                        var bounds = gpuBoxes.Count;
                        gpuBoxes.Add(default);
                        for (var s = 0; s < samples.Count - 1; s++)
                        {
                            var a = samples[s].Position.Xz;
                            var b = samples[s + 1].Position.Xz;
                            var seg = b - a;
                            var len = seg.Length;
                            if (len < 0.05f) continue;
                            var mid = (a + b) * 0.5f;
                            var yaw = MathF.Atan2(seg.Y, seg.X);
                            var c = MathF.Cos(yaw);
                            var sn = MathF.Sin(yaw);
                            var elev = (samples[s].Position.Y + samples[s + 1].Position.Y) * 0.5f + body.Elevation;
                            gpuBoxes.Add(new WaterGpuBox(mid.X, mid.Y, len * 0.5f + 0.5f, entry.HalfWidth, c, sn, elev, 0u));
                        }
                        SetBounds(gpuBoxes, bounds, entry.MinXZ - new Vector2(1f), entry.MaxXZ + new Vector2(1f));
                    }
                    break;
                }
                case WaterBodyKind.Ocean:
                {
                    oceans.Add(body);
                    gpuBoxes.Add(new WaterGpuBox(0f, 0f, 1e9f, 1e9f, 1f, 0f, body.Elevation, WaterGpuBox.FlagGlobalOcean));
                    break;
                }
            }
        }

        return new WaterSpatialIndex(
            srcBodies,
            srcSplines,
            [.. lakes],
            [.. rivers],
            [.. oceans],
            [.. gpuBoxes],
            revision);
    }

    // Rows of boxes that cover a polygon.
    private static void AddPolygonBoxes(Vector2[] polygon, Vector2 min, Vector2 max, float elevation, List<WaterGpuBox> boxes)
    {
        var bounds = boxes.Count;
        boxes.Add(default);
        var rows = Math.Clamp((int)MathF.Ceiling((max.Y - min.Y) / 2f), 1, 64);
        var height = (max.Y - min.Y) / rows;
        var crossings = new List<float>();
        for (var row = 0; row < rows; row++)
        {
            var z = min.Y + (row + 0.5f) * height;
            crossings.Clear();
            for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
            {
                var a = polygon[i];
                var b = polygon[j];
                if (a.Y > z != b.Y > z) crossings.Add((b.X - a.X) * (z - a.Y) / (b.Y - a.Y) + a.X);
            }
            crossings.Sort();
            for (var i = 0; i + 1 < crossings.Count; i += 2)
                boxes.Add(new WaterGpuBox((crossings[i] + crossings[i + 1]) * 0.5f, z,
                    (crossings[i + 1] - crossings[i]) * 0.5f, height * 0.5f, 1f, 0f, elevation, 0u));
        }
        SetBounds(boxes, bounds, min, max);
    }

    private static void SetBounds(List<WaterGpuBox> boxes, int at, Vector2 min, Vector2 max)
    {
        var center = (min + max) * 0.5f;
        var half = (max - min) * 0.5f;
        var count = (uint)(boxes.Count - at - 1);
        boxes[at] = new WaterGpuBox(center.X, center.Y, half.X, half.Y, 1f, 0f, 0f,
            WaterGpuBox.FlagBounds | count << WaterGpuBox.CountShift);
    }

    public bool MatchesLevel(Level level)
    {
        var list = level.WaterBodies;
        if (SourceBodies.Length != list.Count) return false;
        for (var i = 0; i < SourceBodies.Length; i++)
        {
            var body = list[i];
            if (!ReferenceEquals(SourceBodies[i], body)) return false;
            if (body.Kind == WaterBodyKind.River && body.SplineId is { } sid)
            {
                if (!ReferenceEquals(SourceSplines[i], level.FindSpline(sid))) return false;
            }
        }
        return true;
    }

    /// <summary>Zero-allocation water surface lookup at world (x, z).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool TrySampleSurface(float x, float z, out float surfaceY, out Vector2 flowVelocity, out Guid bodyId, out LevelWaterBody? body)
    {
        surfaceY = float.NegativeInfinity;
        flowVelocity = Vector2.Zero;
        bodyId = Guid.Empty;
        body = null;
        var found = false;

        // 1. Lakes (axis-aligned rect or polygon)
        for (var i = 0; i < _lakes.Length; i++)
        {
            ref readonly var lake = ref _lakes[i];
            if (x < lake.MinXZ.X || x > lake.MaxXZ.X || z < lake.MinXZ.Y || z > lake.MaxXZ.Y)
                continue;
            if (lake.WorldPolygon is not null && !PointInPolygon(x, z, lake.WorldPolygon))
                continue;
            var elev = lake.Body.Elevation;
            if (!found || elev > surfaceY)
            {
                found = true;
                surfaceY = elev;
                flowVelocity = Vector2.Zero;
                bodyId = lake.Body.Id;
                body = lake.Body;
            }
        }

        // 2. Rivers (spline corridor)
        var pt = new Vector2(x, z);
        for (var i = 0; i < _rivers.Length; i++)
        {
            ref readonly var river = ref _rivers[i];
            if (x < river.MinXZ.X || x > river.MaxXZ.X || z < river.MinXZ.Y || z > river.MaxXZ.Y)
                continue;

            var hwSq = river.HalfWidth * river.HalfWidth;
            var bestSq = float.MaxValue;
            var bestElev = 0f;
            var bestTan = Vector2.Zero;
            var segs = river.Segments;
            for (var s = 0; s < segs.Length; s++)
            {
                ref readonly var seg = ref segs[s];
                if (x < seg.MinXZ.X || x > seg.MaxXZ.X || z < seg.MinXZ.Y || z > seg.MaxXZ.Y)
                    continue;
                var ab = seg.B - seg.A;
                var alpha = seg.LenSq > 1e-10f ? Math.Clamp(Vector2.Dot(pt - seg.A, ab) / seg.LenSq, 0f, 1f) : 0f;
                var proj = seg.A + ab * alpha;
                var dSq = (pt - proj).LengthSquared;
                if (dSq <= hwSq && dSq < bestSq)
                {
                    bestSq = dSq;
                    bestElev = float.Lerp(seg.HeightA, seg.HeightB, alpha) + river.Body.Elevation;
                    bestTan = seg.TangentXZ;
                }
            }

            if (bestSq <= hwSq && (!found || bestElev > surfaceY))
            {
                found = true;
                surfaceY = bestElev;
                flowVelocity = bestTan * river.Body.FlowSpeed;
                bodyId = river.Body.Id;
                body = river.Body;
            }
        }

        // 3. Oceans (global elevation plane)
        for (var i = 0; i < _oceans.Length; i++)
        {
            var ocean = _oceans[i];
            if (!found || ocean.Elevation > surfaceY)
            {
                found = true;
                surfaceY = ocean.Elevation;
                flowVelocity = Vector2.Zero;
                bodyId = ocean.Id;
                body = ocean;
            }
        }

        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PointInPolygon(float px, float pz, Vector2[] poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if ((a.Y > pz) != (b.Y > pz) && px < (b.X - a.X) * (pz - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }
}
