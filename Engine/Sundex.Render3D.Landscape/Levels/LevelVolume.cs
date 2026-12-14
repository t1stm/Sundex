using System.Text.Json;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Role of a spatial zone in a <see cref="Level" />.</summary>
public enum LevelVolumeKind : byte
{
    Trigger = 0,
    Blocker = 1,
    Audio = 2,
    Fog = 3,
    VegetationExclusion = 4,
    PostProcess = 5
}

/// <summary>Geometric shape of a <see cref="LevelVolume" />.</summary>
public enum LevelVolumeShape : byte
{
    Box = 0,
    Sphere = 1,
    Polygon = 2
}

/// <summary>
///     A spatial zone (box, sphere, or extruded 2D polygon) stored in a <see cref="Level" /> and queryable at runtime via
///     <see cref="LevelRuntime.QueryVolumesContaining" />.
/// </summary>
public sealed record LevelVolume
{
    private static readonly Dictionary<string, JsonElement> EmptyProperties = [];

    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? ParentId { get; init; }
    public Guid? PrefabInstanceId { get; init; }
    public string? PrefabMemberId { get; init; }
    public string Name { get; init; } = "Volume";
    public LevelVolumeKind Kind { get; init; } = LevelVolumeKind.Trigger;
    public LevelVolumeShape Shape { get; init; } = LevelVolumeShape.Box;
    public Vector3 Position { get; init; }

    /// <summary>Euler degrees [X, Y, Z] applied Rx * Ry * Rz.</summary>
    public Vector3 Rotation { get; init; }

    /// <summary>
    ///     Half-extents in metres for <see cref="LevelVolumeShape.Box" />; <c>X</c> is radius for
    ///     <see cref="LevelVolumeShape.Sphere" />; <c>Y</c> is half-height for <see cref="LevelVolumeShape.Polygon" />.
    /// </summary>
    public Vector3 Extents { get; init; } = new(4f, 3f, 4f);

    /// <summary>Local XZ vertices when <see cref="Shape" /> is <see cref="LevelVolumeShape.Polygon" />.</summary>
    public IReadOnlyList<Vector2> Polygon { get; init; } = [];

    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement> Properties { get; init; } = EmptyProperties;

    public Matrix3 BuildRotationMatrix3()
    {
        var m = Matrix4.CreateRotationX(MathHelper.DegreesToRadians(Rotation.X))
                * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(Rotation.Y))
                * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(Rotation.Z));
        return new Matrix3(m);
    }

    public Matrix4 BuildWorldMatrix() =>
        Matrix4.CreateRotationX(MathHelper.DegreesToRadians(Rotation.X))
        * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(Rotation.Y))
        * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(Rotation.Z))
        * Matrix4.CreateTranslation(Position);

    /// <summary>True when <paramref name="worldPoint" /> lies inside or on the boundary of this volume.</summary>
    public bool Contains(Vector3 worldPoint)
    {
        var rel = worldPoint - Position;
        if (Shape == LevelVolumeShape.Sphere)
        {
            var r = MathF.Max(0f, Extents.X);
            return rel.LengthSquared <= r * r;
        }

        // OpenTK uses row vectors: local = rel * R^T.
        var r3 = BuildRotationMatrix3();
        var local = new Vector3(
            Vector3.Dot(rel, r3.Row0),
            Vector3.Dot(rel, r3.Row1),
            Vector3.Dot(rel, r3.Row2));

        if (Shape == LevelVolumeShape.Box)
        {
            return MathF.Abs(local.X) <= Extents.X
                   && MathF.Abs(local.Y) <= Extents.Y
                   && MathF.Abs(local.Z) <= Extents.Z;
        }

        if (Shape == LevelVolumeShape.Polygon)
        {
            if (MathF.Abs(local.Y) > Extents.Y || Polygon.Count < 3) return false;
            return PointInPolygon(local.X, local.Z, Polygon);
        }

        return false;
    }

    /// <summary>Converts this volume's XZ footprint into a GPU-compatible <see cref="VegetationExclusion" /> box.</summary>
    public VegetationExclusion ToVegetationExclusion()
    {
        var yaw = MathHelper.DegreesToRadians(Rotation.Y);
        if (Shape == LevelVolumeShape.Sphere)
        {
            var r = MathF.Max(0.05f, Extents.X);
            return VegetationExclusion.FromCenterHalfExtentsYaw(Position.Xz, new Vector2(r, r), 0f);
        }

        if (Shape == LevelVolumeShape.Polygon && Polygon.Count >= 3)
        {
            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);
            foreach (var p in Polygon)
            {
                min = Vector2.ComponentMin(min, p);
                max = Vector2.ComponentMax(max, p);
            }
            var mid = (min + max) * 0.5f;
            var half = (max - min) * 0.5f;
            var (sin, cos) = MathF.SinCos(yaw);
            var worldCenter = Position.Xz + new Vector2(mid.X * cos - mid.Y * sin, mid.X * sin + mid.Y * cos);
            return VegetationExclusion.FromCenterHalfExtentsYaw(worldCenter, half, yaw);
        }

        // Project all 8 rotated box corners into the volume's Y-yaw frame so tilted boxes remain tightly bounded in XZ.
        var world = BuildWorldMatrix();
        var (s, c) = MathF.SinCos(yaw);
        float minLx = float.MaxValue, maxLx = float.MinValue;
        float minLz = float.MaxValue, maxLz = float.MinValue;
        for (var i = 0; i < 8; i++)
        {
            var corner = new Vector3(
                (i & 1) == 0 ? -Extents.X : Extents.X,
                (i & 2) == 0 ? -Extents.Y : Extents.Y,
                (i & 4) == 0 ? -Extents.Z : Extents.Z);
            var w = Vector3.TransformPosition(corner, world);
            var dx = w.X - Position.X;
            var dz = w.Z - Position.Z;
            var lx = dx * c + dz * s;
            var lz = -dx * s + dz * c;
            if (lx < minLx) minLx = lx;
            if (lx > maxLx) maxLx = lx;
            if (lz < minLz) minLz = lz;
            if (lz > maxLz) maxLz = lz;
        }
        var midLx = (minLx + maxLx) * 0.5f;
        var midLz = (minLz + maxLz) * 0.5f;
        var halfX = MathF.Max(0.05f, (maxLx - minLx) * 0.5f);
        var halfZ = MathF.Max(0.05f, (maxLz - minLz) * 0.5f);
        var cx = Position.X + midLx * c - midLz * s;
        var cz = Position.Z + midLx * s + midLz * c;
        return new VegetationExclusion(cx, cz, halfX, halfZ, c, s);
    }

    public bool TryGetFloat(string key, out float value)
    {
        if (Properties.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out var v) && float.IsFinite(v))
        {
            value = v;
            return true;
        }
        value = 0f;
        return false;
    }

    public bool TryGetString(string key, out string value)
    {
        if (Properties.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { } s)
        {
            value = s;
            return true;
        }
        value = "";
        return false;
    }

    public bool TryGetBool(string key, out bool value)
    {
        if (Properties.TryGetValue(key, out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False))
        {
            value = el.GetBoolean();
            return true;
        }
        value = false;
        return false;
    }

    private static bool PointInPolygon(float px, float pz, IReadOnlyList<Vector2> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if ((a.Y > pz) != (b.Y > pz) && px < (b.X - a.X) * (pz - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }
}
