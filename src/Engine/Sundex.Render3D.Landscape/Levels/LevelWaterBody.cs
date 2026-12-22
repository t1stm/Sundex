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

    internal (Vector2 Min, Vector2 Max) WorldAabb() =>
        new VegetationExclusion(CenterX, CenterZ, HalfExtentX, HalfExtentZ, CosYaw, SinYaw).WorldAabb();
}
