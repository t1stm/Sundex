using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Terrain;

/// <summary>One weighted prop mesh in a <see cref="PropScatterBrush" /> palette.</summary>
public sealed record ScatterPaletteEntry
{
    public string Mesh { get; init; } = "";
    public float Weight { get; init; } = 1f;
    public float MinScale { get; init; } = 0.85f;
    public float MaxScale { get; init; } = 1.25f;
    public bool RandomYaw { get; init; } = true;
    public float MaxTiltDeg { get; init; } = 6f;
    public bool AlignToNormal { get; init; } = true;
    public float ClearVegetationPadding { get; init; }
    public ColliderMode Collider { get; init; } = ColliderMode.None;
}

/// <summary>Settings controlling Poisson-disk spacing, slope/material filters, and paint vs. erase mode.</summary>
public sealed record ScatterBrushSettings
{
    public IReadOnlyList<ScatterPaletteEntry> Entries { get; init; } = [];
    public float MinSpacing { get; init; } = 3.0f;
    public float Density { get; init; } = 1.0f;
    public float MinSlopeDeg { get; init; }
    public float MaxSlopeDeg { get; init; } = 45f;
    public byte? MaterialFilter { get; init; }
    public bool EraseMode { get; init; }
    public string Layer { get; init; } = "scattered";
}

/// <summary>
///     Paints or erases instanced prop meshes across terrain using Poisson-disk minimum-spacing rejection,
///     weighted palette selection, random scale/rotation, and slope/material filters. Produces one undoable
///     <see cref="ObjectsEditCommand" /> per brush stroke.
/// </summary>
public sealed class PropScatterBrush
{
    private readonly List<ObjectChange> _strokeChanges = [];
    private bool _strokeActive;
    private bool _eraseStroke;
    private float _accumulator;
    private uint _rngState = 0x517CC1B7u;

    public void BeginStroke(bool erase, int seed = 0)
    {
        _strokeChanges.Clear();
        _strokeActive = true;
        _eraseStroke = erase;
        _accumulator = 1f; // Emit immediately on initial press.
        if (seed != 0) _rngState = unchecked((uint)seed * 747796405u + 2891336453u);
    }

    public ObjectsEditCommand? EndStroke(LevelRuntime runtime)
    {
        _strokeActive = false;
        if (_strokeChanges.Count == 0) return null;
        var verb = _eraseStroke ? "Erase props" : "Scatter props";
        var cmd = new ObjectsEditCommand(runtime, $"{verb} ({_strokeChanges.Count})", [.. _strokeChanges]);
        _strokeChanges.Clear();
        return cmd;
    }

    /// <summary>Applies one frame of painting or erasing inside the circular brush disk.</summary>
    public int Apply(
        LevelRuntime runtime,
        Vector2 centerXZ,
        float radius,
        float dt,
        ScatterBrushSettings settings)
    {
        if (!_strokeActive || radius <= 0.1f || settings.Entries.Count == 0)
            return 0;

        if (settings.EraseMode)
            return ApplyErase(runtime, centerXZ, radius, settings);

        var totalWeight = 0f;
        foreach (var e in settings.Entries)
            if (!string.IsNullOrWhiteSpace(e.Mesh) && e.Weight > 0f)
                totalWeight += e.Weight;
        if (totalWeight <= 0f) return 0;

        var rate = MathF.Max(1f, settings.Density * MathF.Max(1f, radius * 0.8f)) * Math.Clamp(dt, 0.008f, 0.08f) * 12f;
        _accumulator += rate;
        var attempts = Math.Min(32, (int)_accumulator);
        if (attempts <= 0) return 0;
        _accumulator -= attempts;

        var minSpacingSq = MathF.Max(0.25f, settings.MinSpacing) * MathF.Max(0.25f, settings.MinSpacing);
        var placed = 0;

        for (var a = 0; a < attempts; a++)
        {
            var angle = NextFloat() * MathHelper.TwoPi;
            var dist = MathF.Sqrt(NextFloat()) * radius;
            var px = centerXZ.X + MathF.Cos(angle) * dist;
            var pz = centerXZ.Y + MathF.Sin(angle) * dist;

            if (runtime.Level.IsOutsideVoid(px, pz)) continue;

            // Slope & material filters
            var surf = runtime.QuerySurface(px, pz);
            var slopeDeg = MathHelper.RadiansToDegrees(MathF.Acos(Math.Clamp(surf.Normal.Y, -1f, 1f)));
            if (slopeDeg < settings.MinSlopeDeg || slopeDeg > settings.MaxSlopeDeg) continue;
            if (settings.MaterialFilter is { } filterId && surf.MaterialId != filterId) continue;

            // Poisson-disk rejection against existing level objects
            var tooClose = false;
            var objs = runtime.Level.Objects;
            for (var i = 0; i < objs.Count; i++)
            {
                var dXZ = objs[i].Position.Xz - new Vector2(px, pz);
                if (dXZ.LengthSquared < minSpacingSq)
                {
                    tooClose = true;
                    break;
                }
            }
            if (tooClose) continue;

            var entry = PickWeighted(settings.Entries, totalWeight);
            var scaleVal = float.Lerp(MathF.Max(0.05f, entry.MinScale), MathF.Max(entry.MinScale, entry.MaxScale), NextFloat());
            var yaw = entry.RandomYaw ? NextFloat() * 360f : 0f;
            var pitch = entry.MaxTiltDeg > 0f ? (NextFloat() * 2f - 1f) * entry.MaxTiltDeg : 0f;
            var roll = entry.MaxTiltDeg > 0f ? (NextFloat() * 2f - 1f) * entry.MaxTiltDeg : 0f;
            var rot = new Vector3(pitch, yaw, roll);
            if (entry.AlignToNormal)
                rot = TransformMath.AlignUp(rot, surf.Normal);

            var groundY = runtime.World.HeightAt(px, pz);
            var meshStem = Path.GetFileNameWithoutExtension(entry.Mesh).Split('.')[0];
            var obj = new LevelObject
            {
                Name = meshStem,
                Mesh = entry.Mesh,
                Position = new Vector3(px, groundY, pz),
                Rotation = rot,
                Scale = new Vector3(scaleVal),
                Layer = settings.Layer,
                Tags = ["scatter"],
                Collider = entry.Collider,
                ClearVegetationPadding = entry.ClearVegetationPadding
            };

            runtime.AddObject(obj);
            _strokeChanges.Add(new ObjectChange(obj.Id, null, obj, runtime.IndexOf(obj.Id)));
            placed++;
        }

        return placed;
    }

    private int ApplyErase(LevelRuntime runtime, Vector2 centerXZ, float radius, ScatterBrushSettings settings)
    {
        var rSq = radius * radius;
        var paletteMeshes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in settings.Entries)
            if (!string.IsNullOrWhiteSpace(e.Mesh))
                paletteMeshes.Add(e.Mesh);

        var toRemove = new List<Guid>();
        foreach (var obj in runtime.Level.Objects)
        {
            if (!paletteMeshes.Contains(obj.Mesh)) continue;
            if ((obj.Position.Xz - centerXZ).LengthSquared <= rSq)
                toRemove.Add(obj.Id);
        }

        // Remove highest index first so Undo restores in exact index order.
        toRemove.Sort((a, b) => runtime.IndexOf(b).CompareTo(runtime.IndexOf(a)));
        var removedCount = 0;
        foreach (var id in toRemove)
        {
            if (runtime.RemoveObject(id, out var index) is { } removed)
            {
                _strokeChanges.Add(new ObjectChange(id, removed, null, index));
                removedCount++;
            }
        }
        return removedCount;
    }

    private ScatterPaletteEntry PickWeighted(IReadOnlyList<ScatterPaletteEntry> entries, float totalWeight)
    {
        var r = NextFloat() * totalWeight;
        var acc = 0f;
        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Mesh) || e.Weight <= 0f) continue;
            acc += e.Weight;
            if (r <= acc) return e;
        }
        return entries[^1];
    }

    private float NextFloat()
    {
        unchecked
        {
            var x = _rngState;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _rngState = x == 0 ? 0x517CC1B7u : x;
            return (x & 0x00FFFFFFu) * (1f / 16777216f);
        }
    }
}
