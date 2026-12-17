using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

public enum SculptMode
{
    Raise,
    Lower,
    Smooth,
    Flatten,
    SetHeight,
    Ramp,
    Terrace,
    Noise,
    Erosion,
    Stamp,
    Reset
}

/// <summary>
///     Sculpts height deltas and paints surface materials on a <see cref="Level" />, publishing at most one
///     immutable <see cref="LevelChunk" /> copy per touched chunk per frame and recording undo snapshots per stroke.
/// </summary>
public sealed class TerrainBrush
{
    private readonly Dictionary<Vector2i, LevelChunk?> _strokeOriginals = [];
    private readonly Dictionary<Vector2i, (float[] Heights, uint[] Surfaces, bool HeightChanged, bool SurfaceChanged)> _frameEdits = [];
    private bool _strokeActive;
    private float _flattenTargetHeight;
    private string _strokeDescription = "Edit terrain";
    private bool _hasLastDab;
    private Vector2 _lastDabXZ;
    private uint _jitterState = 0x9E3779B9u;

    public bool HitChunkLimit { get; private set; }

    public void BeginStroke(string description, float flattenTargetHeight)
    {
        _strokeOriginals.Clear();
        _frameEdits.Clear();
        _strokeActive = true;
        _flattenTargetHeight = flattenTargetHeight;
        _strokeDescription = description;
        _hasLastDab = false;
        HitChunkLimit = false;
    }

    public ChunkEditCommand? EndStroke(Level level)
    {
        FlushFrame(level);
        if (!_strokeActive || _strokeOriginals.Count == 0)
        {
            _strokeActive = false;
            _strokeOriginals.Clear();
            return null;
        }

        var changes = new List<(Vector2i Coord, LevelChunk? Before, LevelChunk? After)>(_strokeOriginals.Count);
        foreach (var (coord, before) in _strokeOriginals)
        {
            var after = level.TryGetChunk(coord);
            if (!ReferenceEquals(before, after))
                changes.Add((coord, before, after));
        }

        _strokeActive = false;
        _strokeOriginals.Clear();
        return changes.Count > 0 ? new ChunkEditCommand(level, _strokeDescription, changes) : null;
    }

    /// <summary>
    ///     Spacing and jitter filter for drag strokes. Returns true when a dab should be stamped and outputs
    ///     the (possibly jittered) world XZ center.
    /// </summary>
    public bool TryAdvanceDab(Vector2 cursorXZ, float radius, float spacingFraction, float jitterFraction, out Vector2 dabCenter)
    {
        dabCenter = cursorXZ;
        var minDist = spacingFraction > 0.01f ? MathF.Max(0.25f, radius * spacingFraction) : 0f;
        if (_hasLastDab && minDist > 0f && (cursorXZ - _lastDabXZ).LengthSquared < minDist * minDist)
            return false;

        _hasLastDab = true;
        _lastDabXZ = cursorXZ;
        if (jitterFraction > 0.001f)
        {
            var angle = NextRandomFloat() * MathHelper.TwoPi;
            var r = MathF.Sqrt(NextRandomFloat()) * radius * Math.Clamp(jitterFraction, 0f, 1f);
            dabCenter += new Vector2(MathF.Cos(angle) * r, MathF.Sin(angle) * r);
        }
        return true;
    }

    public void ApplySculpt(World world, Level level, Vector2 centerXZ, float radius, float strength, SculptMode mode, float dt) =>
        ApplySculpt(world, level, centerXZ, radius, strength, mode, dt, new BrushOptions());

    public void ApplySculpt(
        World world,
        Level level,
        Vector2 centerXZ,
        float radius,
        float strength,
        SculptMode mode,
        float dt,
        in BrushOptions options)
    {
        if (radius <= 0.1f || strength <= 0f) return;

        if (mode == SculptMode.Reset)
        {
            ApplyReset(level, centerXZ, radius, strength, dt, options);
            return;
        }
        if (mode == SculptMode.Erosion)
        {
            ApplyErosion(world, level, centerXZ, radius, strength, dt, options);
            return;
        }

        var minX = (int)MathF.Floor(centerXZ.X - radius);
        var maxX = (int)MathF.Ceiling(centerXZ.X + radius);
        var minZ = (int)MathF.Floor(centerXZ.Y - radius);
        var maxZ = (int)MathF.Ceiling(centerXZ.Y + radius);
        var rSq = radius * radius;
        var clampedDt = Math.Clamp(dt, 0.004f, 0.05f);
        var rate = strength * 6f * clampedDt;
        var range = level.HeightRange;
        var stamp = mode == SculptMode.Stamp ? (options.Stamp ?? DefaultStamp) : null;

        // Snapshot current world heights inside the brush when smoothing so samples don't bias toward sweep direction.
        float[,]? smoothRef = null;
        if (mode == SculptMode.Smooth)
        {
            var w = maxX - minX + 3;
            var h = maxZ - minZ + 3;
            smoothRef = new float[w, h];
            for (var gz = minZ - 1; gz <= maxZ + 1; gz++)
            for (var gx = minX - 1; gx <= maxX + 1; gx++)
                smoothRef[gx - (minX - 1), gz - (minZ - 1)] = ReadWorldHeight(world, level, gx, gz);
        }

        var flattenH = options.LockFlattenHeight ? options.TargetHeight : _flattenTargetHeight;
        var terraceStep = MathF.Max(0.25f, options.TerraceStep);
        var terraceSoft = Math.Clamp(options.TerraceSoftness, 0.02f, 1f);
        var noiseScale = MathF.Max(0.005f, options.NoiseScale);

        for (var gz = minZ; gz <= maxZ; gz++)
        for (var gx = minX; gx <= maxX; gx++)
        {
            var dx = gx - centerXZ.X;
            var dz = gz - centerXZ.Y;
            var dSq = dx * dx + dz * dz;
            if (dSq >= rSq) continue;

            var falloff = BrushOptions.EvaluateFalloff(MathF.Sqrt(dSq), radius, options.Hardness, options.Falloff);
            if (falloff <= 0f) continue;

            var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
            if (!TryGetMutableChunk(level, coord, heightEdit: true, surfaceEdit: false, out var heights, out _))
                continue;

            var lx = LevelChunk.Mod32(gx);
            var lz = LevelChunk.Mod32(gz);
            var idx = (lz << 5) | lx;
            var baseH = world.EvalBaseHeight(gx, gz);
            var currentH = baseH + heights[idx];
            float targetH;

            switch (mode)
            {
                case SculptMode.Raise:
                    targetH = currentH + rate * falloff;
                    break;
                case SculptMode.Lower:
                    targetH = currentH - rate * falloff;
                    break;
                case SculptMode.Flatten:
                    targetH = float.Lerp(currentH, flattenH, Math.Clamp(strength * 6f * clampedDt * falloff, 0f, 1f));
                    break;
                case SculptMode.SetHeight:
                    targetH = float.Lerp(currentH, options.TargetHeight, Math.Clamp(strength * 8f * clampedDt * falloff, 0f, 1f));
                    break;
                case SculptMode.Smooth:
                {
                    var sx = gx - (minX - 1);
                    var sz = gz - (minZ - 1);
                    var avg = (smoothRef![sx - 1, sz] + smoothRef[sx + 1, sz]
                             + smoothRef[sx, sz - 1] + smoothRef[sx, sz + 1]
                             + smoothRef[sx, sz] * 2f) / 6f;
                    targetH = float.Lerp(currentH, avg, Math.Clamp(strength * 8f * clampedDt * falloff, 0f, 1f));
                    break;
                }
                case SculptMode.Terrace:
                {
                    var scaled = currentH / terraceStep;
                    var fl = MathF.Floor(scaled);
                    var frac = scaled - fl;
                    // Smooth step around 0.5 controlled by TerraceSoftness so steps stay crisp or gently sloped.
                    var halfW = terraceSoft * 0.5f;
                    var steppedFrac = SmoothStep(0.5f - halfW, 0.5f + halfW, frac);
                    var terracedH = (fl + steppedFrac) * terraceStep;
                    targetH = float.Lerp(currentH, terracedH, Math.Clamp(strength * 6f * clampedDt * falloff, 0f, 1f));
                    break;
                }
                case SculptMode.Noise:
                {
                    var n = FbmNoise(gx * noiseScale, gz * noiseScale, level.Seed, options.NoiseRidged);
                    var signed = options.NoiseRidged ? (n - 0.35f) : (n * 2f - 1f);
                    targetH = currentH + signed * rate * falloff * 1.4f;
                    break;
                }
                case SculptMode.Stamp:
                {
                    var sv = stamp!.Sample(dx / radius, dz / radius, options.StampRotationDeg);
                    var sign = options.StampInvert ? -1f : 1f;
                    targetH = currentH + sign * sv * rate * falloff * 2.0f;
                    break;
                }
                default:
                    targetH = currentH;
                    break;
            }

            targetH = Math.Clamp(targetH, range.Min, range.Max);
            heights[idx] = targetH - baseH;
        }
    }

    /// <summary>Grades a linear ramp from <paramref name="start" /> to <paramref name="end" /> with width <paramref name="halfWidth" />.</summary>
    public static ChunkEditCommand? ApplyRamp(
        World world,
        Level level,
        Vector3 start,
        Vector3 end,
        float halfWidth,
        float strength = 1f,
        BrushFalloff falloff = BrushFalloff.Smooth,
        float hardness = 0.5f)
    {
        var ab = end.Xz - start.Xz;
        if (ab.LengthSquared < 0.04f || halfWidth <= 0.1f) return null;
        var brush = new TerrainBrush();
        brush.BeginStroke("Sculpt ramp", start.Y);
        brush.ApplyRampInStroke(world, level, start, end, halfWidth, strength, falloff, hardness);
        return brush.EndStroke(level);
    }

    /// <summary>Grades a linear ramp inside an already-open stroke.</summary>
    public void ApplyRampInStroke(
        World world,
        Level level,
        Vector3 start,
        Vector3 end,
        float halfWidth,
        float strength = 1f,
        BrushFalloff falloff = BrushFalloff.Smooth,
        float hardness = 0.5f)
    {
        var ab = end.Xz - start.Xz;
        var lenSq = ab.LengthSquared;
        if (lenSq < 0.04f || halfWidth <= 0.1f) return;

        var pad = halfWidth + 1f;
        var minX = (int)MathF.Floor(MathF.Min(start.X, end.X) - pad);
        var maxX = (int)MathF.Ceiling(MathF.Max(start.X, end.X) + pad);
        var minZ = (int)MathF.Floor(MathF.Min(start.Z, end.Z) - pad);
        var maxZ = (int)MathF.Ceiling(MathF.Max(start.Z, end.Z) + pad);
        var range = level.HeightRange;

        for (var gz = minZ; gz <= maxZ; gz++)
        for (var gx = minX; gx <= maxX; gx++)
        {
            var p = new Vector2(gx, gz);
            var t = Vector2.Dot(p - start.Xz, ab) / lenSq;
            if (t < -0.05f || t > 1.05f) continue;
            var tc = Math.Clamp(t, 0f, 1f);
            var closest = start.Xz + ab * tc;
            var dist = (p - closest).Length;
            if (dist >= halfWidth) continue;

            var w = BrushOptions.EvaluateFalloff(dist, halfWidth, hardness, falloff) * Math.Clamp(strength, 0f, 1f);
            // Taper end caps smoothly if slightly past endpoints.
            if (t < 0f) w *= Math.Clamp(1f + t / 0.05f, 0f, 1f);
            else if (t > 1f) w *= Math.Clamp(1f - (t - 1f) / 0.05f, 0f, 1f);
            if (w <= 0.001f) continue;

            var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
            if (!TryGetMutableChunk(level, coord, heightEdit: true, surfaceEdit: false, out var heights, out _))
                continue;

            var idx = (LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx);
            var baseH = world.EvalBaseHeight(gx, gz);
            var curH = baseH + heights[idx];
            var rampH = float.Lerp(start.Y, end.Y, tc);
            var nextH = Math.Clamp(float.Lerp(curH, rampH, w), range.Min, range.Max);
            heights[idx] = nextH - baseH;
        }
    }

    public void ApplyPaint(Level level, Vector2 centerXZ, float radius, float strength, byte materialId, float dt) =>
        ApplyPaint(level, centerXZ, radius, strength, materialId, dt, new BrushOptions());

    public void ApplyPaint(
        Level level,
        Vector2 centerXZ,
        float radius,
        float strength,
        byte materialId,
        float dt,
        in BrushOptions options)
    {
        if (radius <= 0.1f || strength <= 0f) return;
        if (level.Materials[materialId] is not { Paintable: true }) return;

        var minX = (int)MathF.Floor(centerXZ.X - radius);
        var maxX = (int)MathF.Ceiling(centerXZ.X + radius);
        var minZ = (int)MathF.Floor(centerXZ.Y - radius);
        var maxZ = (int)MathF.Ceiling(centerXZ.Y + radius);
        var rSq = radius * radius;
        var amount = Math.Clamp(strength * 4.5f * Math.Clamp(dt, 0.008f, 0.05f), 0.05f, 1f);

        for (var gz = minZ; gz <= maxZ; gz++)
        for (var gx = minX; gx <= maxX; gx++)
        {
            var dx = gx - centerXZ.X;
            var dz = gz - centerXZ.Y;
            var dSq = dx * dx + dz * dz;
            if (dSq >= rSq) continue;

            var falloff = BrushOptions.EvaluateFalloff(MathF.Sqrt(dSq), radius, options.Hardness, options.Falloff);
            var alpha = Math.Clamp(falloff * amount, 0f, 1f);
            if (alpha <= 0.002f) continue;

            PaintSample(level, gx, gz, materialId, alpha);
        }
    }

    /// <summary>Paints a single integer metre sample inside an active stroke.</summary>
    public bool PaintSample(Level level, int gx, int gz, byte materialId, float alpha)
    {
        if (alpha <= 0.002f || level.Materials[materialId] is not { Paintable: true }) return false;
        var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
        if (!TryGetMutableChunk(level, coord, heightEdit: false, surfaceEdit: true, out _, out var surfaces))
            return false;
        var idx = (LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx);
        surfaces[idx] = BlendPaintedSurface(surfaces[idx], materialId, Math.Clamp(alpha, 0f, 1f));
        return true;
    }

    /// <summary>Sets a single integer metre world height delta inside an active stroke (clamped to <see cref="Level.HeightRange" />).</summary>
    public bool SetHeightSample(World world, Level level, int gx, int gz, float worldHeight)
    {
        var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
        if (!TryGetMutableChunk(level, coord, heightEdit: true, surfaceEdit: false, out var heights, out _))
            return false;
        var range = level.HeightRange;
        var baseH = world.EvalBaseHeight(gx, gz);
        var clamped = Math.Clamp(worldHeight, range.Min, range.Max);
        heights[(LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx)] = clamped - baseH;
        return true;
    }

    /// <summary>Sets one integer metre sample's stored height delta and packed surface inside an active stroke.</summary>
    public bool SetSample(Level level, int gx, int gz, float heightDelta, uint surface)
    {
        var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
        if (!TryGetMutableChunk(level, coord, heightEdit: true, surfaceEdit: true, out var heights, out var surfaces))
            return false;
        var idx = (LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx);
        heights[idx] = heightDelta;
        surfaces[idx] = surface;
        return true;
    }

    /// <summary>One sample's stored height delta and packed surface, with what this stroke hasn't published yet.</summary>
    public (float HeightDelta, uint Surface) Read(Level level, int gx, int gz)
    {
        var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
        if (!_frameEdits.TryGetValue(coord, out var edit)) return ReadSample(level, gx, gz);
        var idx = (LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx);
        return (edit.Heights[idx], edit.Surfaces[idx]);
    }

    /// <summary>World height at an integer grid sample, including unpublished edits in this stroke.</summary>
    public float ReadWorldHeight(World world, Level level, int gx, int gz) =>
        world.EvalBaseHeight(gx, gz) + Read(level, gx, gz).HeightDelta;

    /// <summary>Exact triangle-interpolated terrain height at world (<paramref name="x" />, <paramref name="z" />), including unpublished edits.</summary>
    public float ReadWorldHeight(World world, Level level, float x, float z)
    {
        var gx = MathF.Floor(x);
        var gz = MathF.Floor(z);
        int ix = (int)gx, iz = (int)gz;
        float fx = x - gx, fz = z - gz;

        var ha = ReadWorldHeight(world, level, ix, iz);
        var hb = ReadWorldHeight(world, level, ix + 1, iz);
        var hc = ReadWorldHeight(world, level, ix, iz + 1);
        var hd = ReadWorldHeight(world, level, ix + 1, iz + 1);
        return fx + fz < 1f
            ? ha + (hb - ha) * fx + (hc - ha) * fz
            : hd + (hc - hd) * (1f - fx) + (hb - hd) * (1f - fz);
    }

    /// <summary>Adds <paramref name="delta" /> metres to one integer metre sample inside an active stroke.</summary>
    public bool AddHeightSample(Level level, int gx, int gz, float delta)
    {
        var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
        if (!TryGetMutableChunk(level, coord, heightEdit: true, surfaceEdit: false, out var heights, out _))
            return false;
        heights[(LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx)] += delta;
        return true;
    }

    /// <summary>Sets one integer metre sample's packed surface inside an active stroke.</summary>
    public bool SetSurfaceSample(Level level, int gx, int gz, uint surface)
    {
        var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
        if (!TryGetMutableChunk(level, coord, heightEdit: false, surfaceEdit: true, out _, out var surfaces))
            return false;
        surfaces[(LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx)] = surface;
        return true;
    }

    /// <summary>One sample's stored height delta and packed surface: zero for a sample with no chunk yet.</summary>
    public static (float HeightDelta, uint Surface) ReadSample(Level level, int gx, int gz)
    {
        if (level.TryGetChunk(new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz))) is not { } chunk)
            return (0f, 0u);
        var idx = (LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx);
        return (chunk.HeightDelta[idx], chunk.Surface[idx]);
    }

    /// <summary>Flattens a circular area and paints a material in one deterministic step (with a soft outer blend rim).</summary>
    public static void FlattenAndPaintCircle(World world, Level level, Vector2 centerXZ, float radius, float targetHeight, byte materialId)
    {
        var brush = new TerrainBrush();
        brush.BeginStroke("Flatten & paint", targetHeight);

        var innerRadius = radius * 0.72f;
        var minX = (int)MathF.Floor(centerXZ.X - radius);
        var maxX = (int)MathF.Ceiling(centerXZ.X + radius);
        var minZ = (int)MathF.Floor(centerXZ.Y - radius);
        var maxZ = (int)MathF.Ceiling(centerXZ.Y + radius);
        var range = level.HeightRange;

        for (var gz = minZ; gz <= maxZ; gz++)
        for (var gx = minX; gx <= maxX; gx++)
        {
            var d = MathF.Sqrt((gx - centerXZ.X) * (gx - centerXZ.X) + (gz - centerXZ.Y) * (gz - centerXZ.Y));
            if (d >= radius) continue;

            var weight = d <= innerRadius ? 1f : SmoothFalloff((d - innerRadius) / MathF.Max(radius - innerRadius, 0.01f));
            if (weight <= 0f) continue;

            var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
            if (!brush.TryGetMutableChunk(level, coord, heightEdit: true, surfaceEdit: true, out var heights, out var surfaces))
                continue;

            var idx = (LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx);
            var baseH = world.EvalBaseHeight(gx, gz);
            var curH = baseH + heights[idx];
            var nextH = Math.Clamp(float.Lerp(curH, targetHeight, weight), range.Min, range.Max);
            heights[idx] = nextH - baseH;
            surfaces[idx] = BlendPaintedSurface(surfaces[idx], materialId, weight);
        }

        brush.EndStroke(level);
    }

    /// <summary>Publishes all chunks touched during this frame as immutable snapshots (at most once per chunk per frame).</summary>
    public void FlushFrame(Level level)
    {
        if (_frameEdits.Count == 0) return;
        foreach (var (coord, edit) in _frameEdits)
        {
            var published = new LevelChunk(coord, edit.Heights, edit.Surfaces, 0);
            if (!level.TrySetChunk(coord, published, edit.HeightChanged, edit.SurfaceChanged))
                HitChunkLimit = true;
        }
        _frameEdits.Clear();
    }

    private void ApplyReset(Level level, Vector2 centerXZ, float radius, float strength, float dt, in BrushOptions options)
    {
        var minX = (int)MathF.Floor(centerXZ.X - radius);
        var maxX = (int)MathF.Ceiling(centerXZ.X + radius);
        var minZ = (int)MathF.Floor(centerXZ.Y - radius);
        var maxZ = (int)MathF.Ceiling(centerXZ.Y + radius);
        var rSq = radius * radius;
        var clearH = options.ResetTarget is ResetTarget.Both or ResetTarget.HeightOnly;
        var clearS = options.ResetTarget is ResetTarget.Both or ResetTarget.SurfaceOnly;
        var rate = Math.Clamp(strength * 20f * Math.Clamp(dt, 0.008f, 0.05f), 0.1f, 1f);

        for (var gz = minZ; gz <= maxZ; gz++)
        for (var gx = minX; gx <= maxX; gx++)
        {
            var dx = gx - centerXZ.X;
            var dz = gz - centerXZ.Y;
            var dSq = dx * dx + dz * dz;
            if (dSq >= rSq) continue;

            var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
            // Don't allocate untouched chunks when erasing back to base.
            if (!_frameEdits.ContainsKey(coord) && level.TryGetChunk(coord) is null)
                continue;

            var falloff = BrushOptions.EvaluateFalloff(MathF.Sqrt(dSq), radius, options.Hardness, options.Falloff);
            if (falloff <= 0f) continue;

            if (!TryGetMutableChunk(level, coord, heightEdit: clearH, surfaceEdit: clearS, out var heights, out var surfaces))
                continue;

            var idx = (LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx);
            var w = Math.Clamp(falloff * rate, 0f, 1f);
            if (clearH && heights[idx] != 0f)
            {
                var next = heights[idx] * (1f - w);
                heights[idx] = MathF.Abs(next) < 0.005f || w >= 0.99f ? 0f : next;
            }
            if (clearS && surfaces[idx] != 0u)
            {
                var (matA, matB, blendB, cover) = LevelChunk.UnpackSurface(surfaces[idx]);
                var nextCover = w >= 0.99f ? (byte)0 : (byte)Math.Clamp(MathF.Floor(cover * (1f - w)), 0f, 255f);
                surfaces[idx] = nextCover == 0 ? 0u : LevelChunk.PackSurface(matA, matB, blendB, nextCover);
            }
        }
    }

    /// <summary>Combined local thermal talus relaxation and hydraulic droplet gully erosion inside the brush disk.</summary>
    private void ApplyErosion(World world, Level level, Vector2 centerXZ, float radius, float strength, float dt, in BrushOptions options)
    {
        var minX = (int)MathF.Floor(centerXZ.X - radius) - 1;
        var maxX = (int)MathF.Ceiling(centerXZ.X + radius) + 1;
        var minZ = (int)MathF.Floor(centerXZ.Y - radius) - 1;
        var maxZ = (int)MathF.Ceiling(centerXZ.Y + radius) + 1;
        var w = maxX - minX + 1;
        var h = maxZ - minZ + 1;
        var grid = new float[w * h];
        var next = new float[w * h];

        for (var z = 0; z < h; z++)
        for (var x = 0; x < w; x++)
        {
            var val = ReadWorldHeight(world, level, minX + x, minZ + z);
            grid[z * w + x] = val;
            next[z * w + x] = val;
        }

        var hydraulicMix = Math.Clamp(options.ErosionHydraulic, 0f, 1f);
        var thermalMix = 1f - hydraulicMix * 0.6f;
        var talus = 0.65f; // ~33 deg angle of repose on 1 m grid
        var thermalRate = Math.Clamp(strength * 0.35f * Math.Clamp(dt * 30f, 0.25f, 1.5f), 0.02f, 0.45f) * thermalMix;

        // 1. Thermal talus transfer: moves material downhill where slope exceeds angle of repose.
        Span<int> nOff = stackalloc int[4];
        Span<float> excess = stackalloc float[4];
        for (var z = 1; z < h - 1; z++)
        for (var x = 1; x < w - 1; x++)
        {
            var gx = minX + x;
            var gz = minZ + z;
            var d = MathF.Sqrt((gx - centerXZ.X) * (gx - centerXZ.X) + (gz - centerXZ.Y) * (gz - centerXZ.Y));
            if (d >= radius) continue;
            var falloff = BrushOptions.EvaluateFalloff(d, radius, options.Hardness, options.Falloff);
            if (falloff <= 0f) continue;

            var cIdx = z * w + x;
            var hc = grid[cIdx];
            var maxDiff = 0f;
            var totalExcess = 0f;
            nOff[0] = cIdx - 1; nOff[1] = cIdx + 1; nOff[2] = cIdx - w; nOff[3] = cIdx + w;
            excess.Clear();
            for (var k = 0; k < 4; k++)
            {
                var diff = hc - grid[nOff[k]];
                if (diff > talus)
                {
                    excess[k] = diff - talus;
                    totalExcess += excess[k];
                    if (diff > maxDiff) maxDiff = diff;
                }
            }
            if (totalExcess <= 1e-5f) continue;

            var move = MathF.Min(maxDiff - talus, hc) * 0.5f * thermalRate * falloff;
            next[cIdx] -= move;
            for (var k = 0; k < 4; k++)
                if (excess[k] > 0f)
                    next[nOff[k]] += move * (excess[k] / totalExcess);
        }

        // 2. Local hydraulic droplets: carve gullies downhill and deposit sediment in flats.
        if (hydraulicMix > 0.05f)
        {
            var droplets = Math.Clamp((int)(radius * 3f * hydraulicMix), 8, 96);
            var erodeRate = 0.22f * strength * hydraulicMix;
            var depositRate = 0.18f * strength * hydraulicMix;
            for (var drop = 0; drop < droplets; drop++)
            {
                var angle = NextRandomFloat() * MathHelper.TwoPi;
                var rr = MathF.Sqrt(NextRandomFloat()) * radius * 0.85f;
                var px = centerXZ.X + MathF.Cos(angle) * rr - minX;
                var pz = centerXZ.Y + MathF.Sin(angle) * rr - minZ;
                var sediment = 0f;
                var water = 1f;
                var speed = 1f;

                for (var step = 0; step < 18; step++)
                {
                    var ix = (int)MathF.Floor(px);
                    var iz = (int)MathF.Floor(pz);
                    if (ix < 1 || iz < 1 || ix >= w - 2 || iz >= h - 2) break;

                    var idx = iz * w + ix;
                    var gradX = (next[idx + 1] - next[idx - 1]) * 0.5f;
                    var gradZ = (next[idx + w] - next[idx - w]) * 0.5f;
                    var gLen = MathF.Sqrt(gradX * gradX + gradZ * gradZ);
                    if (gLen < 1e-4f) break;

                    var nx = px - gradX / gLen;
                    var nz = pz - gradZ / gLen;
                    var nix = Math.Clamp((int)MathF.Floor(nx), 1, w - 2);
                    var niz = Math.Clamp((int)MathF.Floor(nz), 1, h - 2);
                    var deltaH = next[niz * w + nix] - next[idx];

                    var capacity = MathF.Max(-deltaH * speed * water * 2.5f, 0.01f);
                    if (sediment > capacity || deltaH > 0f)
                    {
                        var amount = deltaH > 0f ? MathF.Min(deltaH, sediment) : (sediment - capacity) * depositRate;
                        sediment -= amount;
                        next[idx] += amount;
                    }
                    else
                    {
                        var amount = MathF.Min((capacity - sediment) * erodeRate, -deltaH * 0.75f);
                        next[idx] -= amount;
                        sediment += amount;
                    }

                    speed = MathF.Sqrt(MathF.Max(0.1f, speed * speed - deltaH * 2f));
                    water *= 0.94f;
                    px = nx;
                    pz = nz;
                }
            }
        }

        // Write back eroded heights masked by brush falloff.
        var range = level.HeightRange;
        for (var z = 1; z < h - 1; z++)
        for (var x = 1; x < w - 1; x++)
        {
            var gx = minX + x;
            var gz = minZ + z;
            var d = MathF.Sqrt((gx - centerXZ.X) * (gx - centerXZ.X) + (gz - centerXZ.Y) * (gz - centerXZ.Y));
            if (d >= radius) continue;
            var falloff = BrushOptions.EvaluateFalloff(d, radius, options.Hardness, options.Falloff);
            if (falloff <= 0f) continue;

            var delta = next[z * w + x] - grid[z * w + x];
            if (MathF.Abs(delta) < 1e-5f) continue;

            var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
            if (!TryGetMutableChunk(level, coord, heightEdit: true, surfaceEdit: false, out var heights, out _))
                continue;
            var idx = (LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx);
            var baseH = world.EvalBaseHeight(gx, gz);
            var targetH = Math.Clamp(grid[z * w + x] + delta * falloff, range.Min, range.Max);
            heights[idx] = targetH - baseH;
        }
    }

    private bool TryGetMutableChunk(
        Level level,
        Vector2i coord,
        bool heightEdit,
        bool surfaceEdit,
        out float[] heights,
        out uint[] surfaces)
    {
        if (_frameEdits.TryGetValue(coord, out var existing))
        {
            if (heightEdit && !existing.HeightChanged || surfaceEdit && !existing.SurfaceChanged)
                _frameEdits[coord] = (existing.Heights, existing.Surfaces,
                    existing.HeightChanged || heightEdit, existing.SurfaceChanged || surfaceEdit);
            heights = existing.Heights;
            surfaces = existing.Surfaces;
            return true;
        }

        if (!level.CanEditChunk(coord))
        {
            heights = null!;
            surfaces = null!;
            return false;
        }

        var current = level.TryGetChunk(coord);
        if (current is null && level.ChunkCount + _frameEdits.Count >= Level.MaxChunks)
        {
            HitChunkLimit = true;
            heights = null!;
            surfaces = null!;
            return false;
        }

        if (_strokeActive && !_strokeOriginals.ContainsKey(coord))
            _strokeOriginals[coord] = current;

        (heights, surfaces) = current is not null ? current.CloneBuffers() : LevelChunk.CreateEmptyBuffers();
        _frameEdits[coord] = (heights, surfaces, heightEdit, surfaceEdit);
        return true;
    }

    private static uint BlendPaintedSurface(uint current, byte paintId, float alpha)
    {
        var (matA, matB, blendB, cover) = LevelChunk.UnpackSurface(current);
        if (cover == 0)
        {
            var newCover = (byte)Math.Clamp(MathF.Round(alpha * 255f), 1f, 255f);
            return LevelChunk.PackSurface(paintId, paintId, 0, newCover);
        }

        var cF = cover / 255f;
        var bF = blendB / 255f;
        var wA = cF * (1f - bF);
        var wB = cF * bF;

        var retain = 1f - alpha;
        wA *= retain;
        wB *= retain;
        var newC = Math.Clamp(cF * retain + alpha, 0f, 1f);

        if (matA == paintId)
        {
            wA += alpha;
        }
        else if (matB == paintId)
        {
            wB += alpha;
        }
        else if (wA >= wB)
        {
            matB = paintId;
            wB = alpha;
        }
        else
        {
            matA = paintId;
            wA = alpha;
        }

        var total = wA + wB;
        var outBlend = total > 1e-5f ? (byte)Math.Clamp(MathF.Round(wB / total * 255f), 0f, 255f) : (byte)0;
        var outCover = (byte)Math.Clamp(MathF.Round(newC * 255f), 0f, 255f);
        if (outBlend == 0) matB = matA;
        else if (outBlend == 255) { matA = matB; outBlend = 0; }
        return LevelChunk.PackSurface(matA, matB, outBlend, outCover);
    }

    private static float SmoothFalloff(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        var inv = 1f - t;
        return inv * inv * (3f - 2f * inv);
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        if (e1 <= e0) return x >= e1 ? 1f : 0f;
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float FbmNoise(float x, float z, int seed, bool ridged)
    {
        float sum = 0f, total = 0f, amp = 0.5f;
        for (var o = 0; o < 4; o++)
        {
            var n = AutoPaint.ValueNoise(x, z, seed + o * 31);
            if (ridged) n = 1f - MathF.Abs(n * 2f - 1f);
            sum += n * amp;
            total += amp;
            x *= 2.02f;
            z *= 2.02f;
            amp *= 0.5f;
        }
        return sum / total;
    }

    private float NextRandomFloat()
    {
        unchecked
        {
            var x = _jitterState;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _jitterState = x == 0 ? 0x9E3779B9u : x;
            return (x & 0x00FFFFFFu) * (1f / 16777216f);
        }
    }

    private static readonly AlphaStamp DefaultStamp = AlphaStamp.CreatePreset("cone");
}
