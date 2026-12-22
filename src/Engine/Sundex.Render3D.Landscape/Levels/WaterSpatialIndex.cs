using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     Where the water of a <see cref="Level" /> is: a grid over its <see cref="Level.WaterBodies" /> and linked river splines.
///     Used by <see cref="World.QueryWater" />, buoyancy physics, footsteps, and underwater camera checks. The shape of a
///     river is worked out when something first comes near it.
/// </summary>
internal sealed class WaterSpatialIndex
{
    private const float CellSize = 64f;

    // Levels with more bodies than this are compared with the index once a frame and not in every query.
    private const int FewBodies = 64;

    internal sealed class Lake
    {
        public readonly LevelWaterBody Body;
        public readonly Vector2 MinXZ;
        public readonly Vector2 MaxXZ;
        public readonly Vector2[]? WorldPolygon;
        private WaterGpuBox[]? _boxes;

        public Lake(LevelWaterBody body)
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
                var half = new Vector2(MathF.Max(0f, body.HalfExtents.X), MathF.Max(0f, body.HalfExtents.Y));
                MinXZ = body.Center - half;
                MaxXZ = body.Center + half;
            }
        }

        public bool Contains(float x, float z) =>
            x >= MinXZ.X && x <= MaxXZ.X && z >= MinXZ.Y && z <= MaxXZ.Y && (WorldPolygon is null || PointInPolygon(x, z, WorldPolygon));

        // Rows of 2 m, or up to 4 m in a lake longer than the 64 of them are.
        private int Rows
        {
            get
            {
                var length = MaxXZ.Y - MinXZ.Y;
                return Math.Max(1, (int)MathF.Ceiling(length / Math.Clamp(length / 64f, 2f, 4f)));
            }
        }

        public int BoxCount => WorldPolygon is null ? 1 : Rows;

        public WaterGpuBox[] Boxes => Volatile.Read(ref _boxes) ?? (_boxes = BuildBoxes());

        private WaterGpuBox[] BuildBoxes()
        {
            var half = (MaxXZ - MinXZ) * 0.5f;
            if (WorldPolygon is not { } polygon)
            {
                var center = (MinXZ + MaxXZ) * 0.5f;
                return half.X > 1e-3f && half.Y > 1e-3f ? [new WaterGpuBox(center.X, center.Y, half.X, half.Y, 1f, 0f, Body.Elevation, 0u)] : [];
            }
            var boxes = new List<WaterGpuBox>();
            var rows = Rows;
            var height = half.Y * 2f / rows;
            var crossings = new List<float>();
            for (var row = 0; row < rows; row++)
            {
                var z = MinXZ.Y + (row + 0.5f) * height;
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
                        (crossings[i + 1] - crossings[i]) * 0.5f, height * 0.5f, 1f, 0f, Body.Elevation, 0u));
            }
            return [.. boxes];
        }
    }

    private readonly struct Reach
    {
        public readonly Vector2 A;
        public readonly Vector2 B;
        public readonly float HeightA;
        public readonly float HeightB;
        public readonly Vector2 TangentXZ;
        public readonly float LenSq;

        public Reach(Vector2 a, Vector2 b, float ha, float hb)
        {
            A = a;
            B = b;
            HeightA = ha;
            HeightB = hb;
            var ab = b - a;
            LenSq = ab.LengthSquared;
            TangentXZ = LenSq > 1e-10f ? ab / MathF.Sqrt(LenSq) : Vector2.UnitY;
        }
    }

    internal sealed class River
    {
        private const int StepsPerSegment = 24;

        public readonly LevelWaterBody Body;
        public readonly LevelSpline Spline;
        public readonly float HalfWidth;
        public readonly Vector2 MinXZ = new(float.MaxValue);
        public readonly Vector2 MaxXZ = new(float.MinValue);
        private Reach[]? _reaches;
        private WaterGpuBox[]? _boxes;

        public River(LevelWaterBody body, LevelSpline spline)
        {
            Body = body;
            Spline = spline;
            HalfWidth = MathF.Max(0.25f, spline.Width * 0.5f);
            for (var i = 0; i < LevelSplineMath.SegmentCount(spline); i++)
            {
                var (min, max) = BoundsOf(i);
                MinXZ = Vector2.ComponentMin(MinXZ, min);
                MaxXZ = Vector2.ComponentMax(MaxXZ, max);
            }
        }

        // A curve stays within the hull of its points and their tangents.
        public (Vector2 Min, Vector2 Max) BoundsOf(int segment)
        {
            LevelSplineMath.GetSegmentControls(Spline, segment, out var a, out var b, out var c, out var d);
            return (Vector2.ComponentMin(Vector2.ComponentMin(a.Xz, b.Xz), Vector2.ComponentMin(c.Xz, d.Xz)) - new Vector2(HalfWidth),
                Vector2.ComponentMax(Vector2.ComponentMax(a.Xz, b.Xz), Vector2.ComponentMax(c.Xz, d.Xz)) + new Vector2(HalfWidth));
        }

        /// <summary>Finds the closest place in one segment, if that's closer than <paramref name="bestSq" />.</summary>
        public void Sample(int segment, Vector2 at, ref float bestSq, ref float height, ref Vector2 tangent)
        {
            var reaches = Volatile.Read(ref _reaches) ?? (_reaches = BuildReaches());
            for (var i = segment * StepsPerSegment; i < (segment + 1) * StepsPerSegment; i++)
            {
                ref readonly var reach = ref reaches[i];
                var ab = reach.B - reach.A;
                var alpha = reach.LenSq > 1e-10f ? Math.Clamp(Vector2.Dot(at - reach.A, ab) / reach.LenSq, 0f, 1f) : 0f;
                var dSq = (at - (reach.A + ab * alpha)).LengthSquared;
                if (dSq > HalfWidth * HalfWidth || dSq >= bestSq) continue;
                bestSq = dSq;
                height = float.Lerp(reach.HeightA, reach.HeightB, alpha);
                tangent = reach.TangentXZ;
            }
        }

        private Reach[] BuildReaches()
        {
            var poly = LevelSplineMath.SamplePolyline(Spline, StepsPerSegment);
            var reaches = new Reach[poly.Count - 1];
            for (var i = 0; i < reaches.Length; i++)
            {
                var (a, b) = (poly[i], poly[i + 1]);
                var ta = a.SegmentIndex == b.SegmentIndex ? a.SegmentT : 0f;
                reaches[i] = new Reach(a.Position.Xz, b.Position.Xz, LevelSplineMath.EvaluateGradedHeight(Spline, b.SegmentIndex, ta),
                    LevelSplineMath.EvaluateGradedHeight(Spline, b.SegmentIndex, b.SegmentT));
            }
            return reaches;
        }

        private float BoxSpacing => MathF.Max(2.5f, HalfWidth * 1.5f);

        public int BoxCount
        {
            get
            {
                var length = 0f;
                for (var i = 1; i < Spline.Points.Count; i++) length += (Spline.Points[i].Position.Xz - Spline.Points[i - 1].Position.Xz).Length;
                return (int)(length / BoxSpacing) + 1;
            }
        }

        public WaterGpuBox[] Boxes => Volatile.Read(ref _boxes) ?? (_boxes = BuildBoxes());

        private WaterGpuBox[] BuildBoxes()
        {
            var boxes = new List<WaterGpuBox>();
            var samples = LevelSplineMath.SampleBySpacing(Spline, BoxSpacing);
            for (var s = 0; s < samples.Count - 1; s++)
            {
                var a = samples[s].Position.Xz;
                var b = samples[s + 1].Position.Xz;
                var seg = b - a;
                var len = seg.Length;
                if (len < 0.05f) continue;
                var mid = (a + b) * 0.5f;
                var (sin, cos) = MathF.SinCos(MathF.Atan2(seg.Y, seg.X));
                var elev = (samples[s].Position.Y + samples[s + 1].Position.Y) * 0.5f + Body.Elevation;
                boxes.Add(new WaterGpuBox(mid.X, mid.Y, len * 0.5f + 0.5f, HalfWidth, cos, sin, elev, 0u));
            }
            return [.. boxes];
        }
    }

    // What a cell holds: lakes, and segments of rivers with those of the same river one after another.
    private sealed class Cell
    {
        public readonly List<Lake> Lakes = [];
        public readonly List<(River River, int Segment)> Segments = [];
    }

    public static readonly WaterSpatialIndex Empty = new([], [], []);

    /// <summary>What a body is: a <see cref="Lake" />, a <see cref="River" />, or null for oceans and those that show nothing.</summary>
    public readonly object?[] Shapes;
    public readonly LevelWaterBody[] SourceBodies;
    public readonly long Revision;
    public readonly bool HasAny;

    private readonly LevelSpline?[] _splines;
    private readonly int[] _splineAt;
    private readonly List<LevelWaterBody> _oceans = [];
    private readonly Dictionary<(int X, int Z), Cell> _cells = [];

    private WaterSpatialIndex(LevelWaterBody[] bodies, LevelSpline?[] splines, int[] splineAt, WaterSpatialIndex? before = null,
        long revision = 0)
    {
        (SourceBodies, _splines, _splineAt, Revision) = (bodies, splines, splineAt, revision);
        Shapes = new object?[bodies.Length];
        Dictionary<LevelWaterBody, int>? had = null;
        if (before is { SourceBodies.Length: > 0 })
        {
            had = new Dictionary<LevelWaterBody, int>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < before.SourceBodies.Length; i++) had.TryAdd(before.SourceBodies[i], i);
        }
        for (var i = 0; i < bodies.Length; i++)
        {
            var body = bodies[i];
            if (!body.Enabled) continue;
            if (body.Kind == WaterBodyKind.Ocean)
            {
                _oceans.Add(body);
                HasAny = true;
                continue;
            }
            var shape = had is not null && had.TryGetValue(body, out var at) && ReferenceEquals(before!._splines[at], splines[i]) ? before.Shapes[at] : null;
            if (body.Kind == WaterBodyKind.Lake) shape ??= new Lake(body);
            else if (splines[i] is { Points.Count: >= 2 } spline) shape ??= new River(body, spline);
            Shapes[i] = shape;
            HasAny |= shape is not null;
            if (shape is Lake lake)
                foreach (var cell in CellsIn(lake.MinXZ, lake.MaxXZ))
                    CellAt(cell).Lakes.Add(lake);
            else if (shape is River river)
                for (var segment = 0; segment < LevelSplineMath.SegmentCount(river.Spline); segment++)
                {
                    var (min, max) = river.BoundsOf(segment);
                    foreach (var cell in CellsIn(min, max)) CellAt(cell).Segments.Add((river, segment));
                }
        }

        Cell CellAt((int X, int Z) at) =>
            CollectionsMarshal.GetValueRefOrAddDefault(_cells, at, out _) ??= new Cell();
    }

    private static IEnumerable<(int X, int Z)> CellsIn(Vector2 min, Vector2 max)
    {
        var (from, to) = (CellOf(min.X, min.Y), CellOf(max.X, max.Y));
        for (var z = from.Z; z <= to.Z; z++)
        for (var x = from.X; x <= to.X; x++)
            yield return (x, z);
    }

    private static (int X, int Z) CellOf(float x, float z) => ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(z / CellSize));

    /// <param name="before">Gives the bodies that are still the same what was worked out about them.</param>
    // ponytail: every change makes the whole grid again, 66 ms with 2,600 bodies. Share the cells that stay the same between
    // the old and new index if dragging a river gets slow.
    public static WaterSpatialIndex Build(Level level, long revision, WaterSpatialIndex? before)
    {
        var count = level.WaterBodies.Count;
        if (count == 0) return Empty;
        var bodies = level.WaterBodies.ToArray();
        var splines = new LevelSpline?[count];
        var splineAt = new int[count];
        Dictionary<Guid, int>? byId = null;
        for (var i = 0; i < count; i++)
        {
            if (bodies[i].Kind != WaterBodyKind.River || bodies[i].SplineId is not { } id) continue;
            if (byId is null)
            {
                byId = new Dictionary<Guid, int>(level.Splines.Count);
                for (var s = 0; s < level.Splines.Count; s++) byId.TryAdd(level.Splines[s].Id, s);
            }
            splineAt[i] = byId.GetValueOrDefault(id, -1);
            if (splineAt[i] >= 0) splines[i] = level.Splines[splineAt[i]];
        }
        return new WaterSpatialIndex(bodies, splines, splineAt, before, revision);
    }

    /// <summary>Whether the level still has the water this was built from.</summary>
    /// <param name="everyBody">Looks at each one however many there are.</param>
    public bool MatchesLevel(Level level, bool everyBody)
    {
        var list = level.WaterBodies;
        if (SourceBodies.Length != list.Count) return false;
        if (!everyBody && SourceBodies.Length > FewBodies) return true;
        for (var i = 0; i < SourceBodies.Length; i++)
        {
            var body = list[i];
            if (!ReferenceEquals(SourceBodies[i], body)) return false;
            if (body.Kind != WaterBodyKind.River || body.SplineId is not { } id) continue;
            var at = _splineAt[i];
            if (at >= 0 && at < level.Splines.Count && ReferenceEquals(level.Splines[at], _splines[i])) continue;
            if (!ReferenceEquals(_splines[i], level.FindSpline(id))) return false;
            // It moved in the list.
            _splineAt[i] = _splines[i] is { } spline ? level.Splines.IndexOf(spline) : -1;
        }
        return true;
    }

    /// <summary>Finds the highest water at a place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool TrySampleSurface(float x, float z, out float surfaceY, out Vector2 flowVelocity, out Guid bodyId, out LevelWaterBody? body)
    {
        surfaceY = float.NegativeInfinity;
        flowVelocity = Vector2.Zero;
        body = null;
        if (_cells.TryGetValue(CellOf(x, z), out var cell))
        {
            foreach (var lake in cell.Lakes)
                if (lake.Body.Elevation > surfaceY && lake.Contains(x, z))
                    (surfaceY, body) = (lake.Body.Elevation, lake.Body);

            var segments = CollectionsMarshal.AsSpan(cell.Segments);
            for (var i = 0; i < segments.Length;)
            {
                var river = segments[i].River;
                var (bestSq, height, tangent) = (float.MaxValue, 0f, Vector2.Zero);
                for (; i < segments.Length && segments[i].River == river; i++)
                    river.Sample(segments[i].Segment, new Vector2(x, z), ref bestSq, ref height, ref tangent);
                if (bestSq == float.MaxValue || height + river.Body.Elevation <= surfaceY) continue;
                (surfaceY, body, flowVelocity) = (height + river.Body.Elevation, river.Body, tangent * river.Body.FlowSpeed);
            }
        }
        foreach (var ocean in _oceans)
            if (ocean.Elevation > surfaceY)
                (surfaceY, body, flowVelocity) = (ocean.Elevation, ocean, Vector2.Zero);
        bodyId = body?.Id ?? Guid.Empty;
        return body is not null;
    }

    /// <summary>Whether a lake with its surface close to <paramref name="surfaceY" /> covers a place.</summary>
    public bool LakeCovers(Vector2 at, float surfaceY)
    {
        if (!_cells.TryGetValue(CellOf(at.X, at.Y), out var cell)) return false;
        foreach (var lake in cell.Lakes)
            if (MathF.Abs(lake.Body.Elevation - surfaceY) <= 0.3f && lake.Contains(at.X, at.Y))
                return true;
        return false;
    }

    /// <summary>
    ///     Finds the ground that came to be under water, or no longer is, since <paramref name="before" />. False when only the
    ///     look of the water changed.
    /// </summary>
    public bool GroundChanged(WaterSpatialIndex? before, List<WaterGpuBox> was, List<WaterGpuBox> now)
    {
        var had = new Dictionary<Guid, int>();
        for (var i = 0; i < (before?.SourceBodies.Length ?? 0); i++) had.TryAdd(before!.SourceBodies[i].Id, i);
        for (var i = 0; i < SourceBodies.Length; i++)
        {
            if (!had.Remove(SourceBodies[i].Id, out var at))
            {
                now.AddRange(BoxesOf(i));
                continue;
            }
            if (Shapes[i] is { } shape && ReferenceEquals(shape, before!.Shapes[at])) continue;
            var (boxes, boxesBefore) = (BoxesOf(i), before!.BoxesOf(at));
            if (!boxes.AsSpan().SequenceEqual(boxesBefore)) was.AddRange(boxesBefore);
            // The outline between two rows of boxes counts too.
            else if (((Shapes[i] as Lake)?.WorldPolygon).AsSpan().SequenceEqual((before.Shapes[at] as Lake)?.WorldPolygon)) continue;
            now.AddRange(boxes);
        }
        foreach (var at in had.Values) was.AddRange(before!.BoxesOf(at));
        return was.Count + now.Count > 0;
    }

    private WaterGpuBox[] BoxesOf(int i) =>
        Shapes[i] switch
        {
            Lake lake => lake.Boxes,
            River river => river.Boxes,
            _ => SourceBodies[i] is { Enabled: true, Kind: WaterBodyKind.Ocean } ocean ? [OceanBox(ocean)] : []
        };

    private static WaterGpuBox OceanBox(LevelWaterBody ocean) => new(0f, 0f, 1e9f, 1e9f, 1f, 0f, ocean.Elevation, WaterGpuBox.FlagGlobalOcean);

    // More boxes than this are only given to the GPU around the camera.
    private const int MaxFarBoxes = 4096;
    private const float GpuRange = 1200f;

    /// <summary>The water around a place for the GPU, or all of it when there isn't much.</summary>
    public WaterGpuGrid GridAround(Vector2 at)
    {
        var oceans = _oceans.ConvertAll(OceanBox);
        var total = 0;
        foreach (var shape in Shapes) total += shape is Lake lake ? lake.BoxCount : shape is River river ? river.BoxCount : 0;
        var boxes = new List<WaterGpuBox>();
        if (total <= MaxFarBoxes)
        {
            for (var i = 0; i < Shapes.Length; i++)
                if (Shapes[i] is not null) boxes.AddRange(BoxesOf(i));
            return new WaterGpuGrid(this, null, oceans, boxes);
        }
        var (min, max) = (at - new Vector2(GpuRange), at + new Vector2(GpuRange));
        for (var i = 0; i < Shapes.Length; i++)
        {
            var (shapeMin, shapeMax) = Shapes[i] switch { Lake l => (l.MinXZ, l.MaxXZ), River r => (r.MinXZ, r.MaxXZ), _ => (max, min) };
            if (shapeMin.X >= max.X || shapeMin.Y >= max.Y || shapeMax.X <= min.X || shapeMax.Y <= min.Y) continue;
            foreach (var box in BoxesOf(i))
            {
                var (boxMin, boxMax) = box.WorldAabb();
                if (boxMin.X < max.X && boxMin.Y < max.Y && boxMax.X > min.X && boxMax.Y > min.Y) boxes.Add(box);
            }
        }
        return new WaterGpuGrid(this, at, oceans, boxes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool PointInPolygon(float px, float pz, ReadOnlySpan<Vector2> poly)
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

/// <summary>
///     Water as <c>level_data.slang</c> reads it: a grid of cells, each with the numbers of the boxes that reach into it, and
///     the boxes, those of oceans first.
/// </summary>
internal sealed class WaterGpuGrid
{
    private const int BoxWords = 8;

    // As far as levelSampleWaterNear may be asked to look.
    private const float Margin = 3f;

    public readonly WaterSpatialIndex Index;

    /// <summary>The place it was made around, or null when it holds all water.</summary>
    public readonly Vector2? Around;
    public readonly List<WaterGpuBox> Boxes;
    public readonly int OceanCount;
    public readonly Vector2 Origin;
    public readonly float CellSize = 1f;
    public readonly int Side;

    /// <summary>Where each cell's list starts, and the end of the last; the lists; the boxes.</summary>
    public readonly uint[] Words;

    /// <summary>Where the boxes start in <see cref="Words" />.</summary>
    public readonly int BoxesAt;

    public WaterGpuGrid(WaterSpatialIndex index, Vector2? around, List<WaterGpuBox> oceans, List<WaterGpuBox> boxes)
    {
        (Index, Around, Boxes, OceanCount) = (index, around, boxes, oceans.Count);
        var bounds = boxes.ConvertAll(box => box.WorldAabb());
        var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        foreach (var (from, to) in bounds)
        {
            min = Vector2.ComponentMin(min, from - new Vector2(Margin));
            max = Vector2.ComponentMax(max, to + new Vector2(Margin));
        }
        if (boxes.Count > 0)
        {
            var extent = MathF.Max(max.X - min.X, max.Y - min.Y);
            Side = Math.Clamp((int)MathF.Ceiling(extent / 32f), 1, 64);
            (Origin, CellSize) = (min, extent / Side * 1.0001f);
        }

        var starts = new int[Side * Side + 1];
        for (var i = 0; i < bounds.Count; i++)
            foreach (var cell in CellsOf(i)) starts[cell + 1]++;
        for (var i = 1; i < starts.Length; i++) starts[i] += starts[i - 1];
        var listsAt = starts.Length;
        BoxesAt = listsAt + starts[^1];
        Words = new uint[BoxesAt + (oceans.Count + boxes.Count) * BoxWords];
        for (var i = 0; i < starts.Length; i++) Words[i] = (uint)starts[i];
        for (var i = 0; i < bounds.Count; i++)
            foreach (var cell in CellsOf(i)) Words[listsAt + starts[cell]++] = (uint)(oceans.Count + i);
        MemoryMarshal.Cast<WaterGpuBox, uint>(CollectionsMarshal.AsSpan(oceans)).CopyTo(Words.AsSpan(BoxesAt));
        MemoryMarshal.Cast<WaterGpuBox, uint>(CollectionsMarshal.AsSpan(boxes)).CopyTo(Words.AsSpan(BoxesAt + oceans.Count * BoxWords));

        IEnumerable<int> CellsOf(int box)
        {
            var from = (bounds[box].Min - new Vector2(Margin) - Origin) / CellSize;
            var to = (bounds[box].Max + new Vector2(Margin) - Origin) / CellSize;
            for (var z = Math.Max(0, (int)from.Y); z <= Math.Min(Side - 1, (int)to.Y); z++)
            for (var x = Math.Max(0, (int)from.X); x <= Math.Min(Side - 1, (int)to.X); x++)
                yield return z * Side + x;
        }
    }

    private WaterGpuGrid(WaterGpuGrid same, WaterSpatialIndex index)
    {
        (Index, Around, Boxes, OceanCount, Origin) = (index, same.Around, same.Boxes, same.OceanCount, same.Origin);
        (CellSize, Side, Words, BoxesAt) = (same.CellSize, same.Side, same.Words, same.BoxesAt);
    }

    /// <summary>The same water in an index where only its look changed.</summary>
    public WaterGpuGrid For(WaterSpatialIndex index) => new(this, index);

    /// <summary>Whether it still does for the camera at a place.</summary>
    public bool Suits(WaterSpatialIndex index, Vector2 at) =>
        ReferenceEquals(Index, index) && (Around is not { } around || (at - around).LengthSquared < 128f * 128f);
}
