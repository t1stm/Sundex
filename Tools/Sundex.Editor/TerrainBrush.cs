using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

public enum SculptMode
{
    Raise,
    Lower,
    Smooth,
    Flatten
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

    public bool HitChunkLimit { get; private set; }

    public void BeginStroke(string description, float flattenTargetHeight)
    {
        _strokeOriginals.Clear();
        _frameEdits.Clear();
        _strokeActive = true;
        _flattenTargetHeight = flattenTargetHeight;
        _strokeDescription = description;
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

    public void ApplySculpt(World world, Level level, Vector2 centerXZ, float radius, float strength, SculptMode mode, float dt)
    {
        if (radius <= 0.1f || strength <= 0f) return;
        var minX = (int)MathF.Floor(centerXZ.X - radius);
        var maxX = (int)MathF.Ceiling(centerXZ.X + radius);
        var minZ = (int)MathF.Floor(centerXZ.Y - radius);
        var maxZ = (int)MathF.Ceiling(centerXZ.Y + radius);
        var rSq = radius * radius;
        var rate = strength * 6f * Math.Clamp(dt, 0.004f, 0.05f);

        // Snapshot current world heights inside the brush when smoothing so samples don't bias toward sweep direction.
        float[,]? smoothRef = null;
        if (mode == SculptMode.Smooth)
        {
            var w = maxX - minX + 3;
            var h = maxZ - minZ + 3;
            smoothRef = new float[w, h];
            for (var gz = minZ - 1; gz <= maxZ + 1; gz++)
            for (var gx = minX - 1; gx <= maxX + 1; gx++)
                smoothRef[gx - (minX - 1), gz - (minZ - 1)] = world.EvalHeight(gx, gz);
        }

        for (var gz = minZ; gz <= maxZ; gz++)
        for (var gx = minX; gx <= maxX; gx++)
        {
            var dx = gx - centerXZ.X;
            var dz = gz - centerXZ.Y;
            var dSq = dx * dx + dz * dz;
            if (dSq >= rSq) continue;

            var falloff = SmoothFalloff(MathF.Sqrt(dSq) / radius);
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
                    targetH = float.Lerp(currentH, _flattenTargetHeight, Math.Clamp(strength * 6f * dt * falloff, 0f, 1f));
                    break;
                case SculptMode.Smooth:
                {
                    var sx = gx - (minX - 1);
                    var sz = gz - (minZ - 1);
                    var avg = (smoothRef![sx - 1, sz] + smoothRef[sx + 1, sz]
                             + smoothRef[sx, sz - 1] + smoothRef[sx, sz + 1]
                             + smoothRef[sx, sz] * 2f) / 6f;
                    targetH = float.Lerp(currentH, avg, Math.Clamp(strength * 8f * dt * falloff, 0f, 1f));
                    break;
                }
                default:
                    targetH = currentH;
                    break;
            }

            targetH = Math.Clamp(targetH, Level.MinSculptHeight, Level.MaxSculptHeight);
            heights[idx] = targetH - baseH;
        }
    }

    public void ApplyPaint(Level level, Vector2 centerXZ, float radius, float strength, byte materialId, float dt)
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

            var falloff = SmoothFalloff(MathF.Sqrt(dSq) / radius);
            var alpha = Math.Clamp(falloff * amount, 0f, 1f);
            if (alpha <= 0.002f) continue;

            var coord = new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz));
            if (!TryGetMutableChunk(level, coord, heightEdit: false, surfaceEdit: true, out _, out var surfaces))
                continue;

            var lx = LevelChunk.Mod32(gx);
            var lz = LevelChunk.Mod32(gz);
            var idx = (lz << 5) | lx;
            surfaces[idx] = BlendPaintedSurface(surfaces[idx], materialId, alpha);
        }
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
            var nextH = Math.Clamp(float.Lerp(curH, targetHeight, weight), Level.MinSculptHeight, Level.MaxSculptHeight);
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

        // Blend incoming paint weight into existing two-material slots.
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
}
