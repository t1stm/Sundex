using System.ComponentModel;
using OpenTK.Mathematics;
using Sundex.Editor.Terrain;

namespace Sundex.Editor.Mcp;

/// <summary>A part of the ground: along a line, around points, or inside a polygon or a rectangle, fading out at its edge.</summary>
internal class Region
{
    [Description("[[x,z],...] A brush stroke along these points. One point is a round spot.")]
    public float[][]? Points { get; set; }

    [Description("Metres from the line to the edge of the stroke")]
    public float Radius { get; set; } = 5f;

    [Description("0..1: how much of the radius is at full strength before it fades out")]
    public float Hardness { get; set; } = 0.3f;

    [Description("Smooth, Linear, Sharp or Plateau")]
    public BrushFalloff Falloff { get; set; } = BrushFalloff.Smooth;

    [Description("[[x,z],...] The corners of an area, instead of 'points'")]
    public float[][]? Polygon { get; set; }

    [Description("A turned rectangle, instead of 'points': [x, z, width, depth, yaw], with its middle and the yaw an object there has, such as a building's")]
    public float[]? Rectangle { get; set; }

    [Description("Metres over which it fades out outside the polygon or the rectangle")]
    public float Feather { get; set; } = 2f;

    private float[][]? _rectangle;
    private float[][]? Area => Polygon ?? (Rectangle is null ? null : _rectangle ??= CornersOf(Rectangle));

    private Vector2[]? _corners;
    private Vector2[] Corners => _corners ??= (Area ?? Points) is { Length: > 0 } corners
        ? Array.ConvertAll(corners, c => c.Length == 2 ? new Vector2(c[0], c[1]) : throw new ArgumentException("Points of a region are [x, z]."))
        : throw new ArgumentException("A region needs 'points', a 'polygon' or a 'rectangle'.");

    public Vector2 First => Corners[0];
    public IReadOnlyList<Vector2> Line => Corners;

    public (Vector2 Min, Vector2 Max) Bounds()
    {
        var pad = new Vector2(Area is null ? Math.Clamp(Radius, 0.2f, 1000f) : Math.Clamp(Feather, 0f, 1000f));
        var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        foreach (var corner in Corners) (min, max) = (Vector2.ComponentMin(min, corner), Vector2.ComponentMax(max, corner));
        return (min - pad, max + pad);
    }

    /// <summary>How much of an edit a place gets, 0 to 1.</summary>
    public float WeightAt(Vector2 at)
    {
        if (Area is null)
        {
            var nearest = Corners.Length == 1 ? (at - Corners[0]).Length : float.MaxValue;
            for (var i = 0; i + 1 < Corners.Length; i++) nearest = MathF.Min(nearest, DistanceTo(Corners[i], Corners[i + 1], at));
            return BrushOptions.EvaluateFalloff(nearest, Radius, Hardness, Falloff);
        }
        if (Corners.Length < 3) throw new ArgumentException("A polygon needs at least 3 corners.");
        if (Contains(Corners, at)) return 1f;
        var edge = float.MaxValue;
        for (var i = 0; i < Corners.Length; i++) edge = MathF.Min(edge, DistanceTo(Corners[i], Corners[(i + 1) % Corners.Length], at));
        return Feather <= 0f ? 0f : BrushOptions.EvaluateFalloff(edge, Feather, 0f, Falloff);
    }

    internal static float[][] CornersOf(float[] r)
    {
        if (r.Length is not (4 or 5) || r[2] <= 0f || r[3] <= 0f) throw new ArgumentException("A rectangle is [x, z, width, depth, yaw].");
        var (sin, cos) = MathF.SinCos(MathHelper.DegreesToRadians(r.Length == 5 ? r[4] : 0f));
        return [At(-1f, -1f), At(1f, -1f), At(1f, 1f), At(-1f, 1f)];

        float[] At(float x, float z)
        {
            (x, z) = (x * r[2] / 2f, z * r[3] / 2f);
            return [r[0] + x * cos + z * sin, r[1] - x * sin + z * cos];
        }
    }

    public static bool Contains(IReadOnlyList<Vector2> polygon, Vector2 at)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            if (polygon[i].Y > at.Y != polygon[j].Y > at.Y &&
                at.X < (polygon[j].X - polygon[i].X) * (at.Y - polygon[i].Y) / (polygon[j].Y - polygon[i].Y) + polygon[i].X) inside = !inside;
        return inside;
    }

    private static float DistanceTo(Vector2 a, Vector2 b, Vector2 at)
    {
        var along = b - a;
        var t = along.LengthSquared < 1e-8f ? 0f : Math.Clamp(Vector2.Dot(at - a, along) / along.LengthSquared, 0f, 1f);
        return (at - a - along * t).Length;
    }
}

internal enum SculptAction
{
    Raise,
    Lower,
    SetHeight,
    Smooth,
    Noise,
    Terrace,
    Erosion,
    Stamp,
    Reset
}

internal sealed class SculptEdit : Region
{
    [Description("Raise or Lower by 'amount' metres; SetHeight levels to 'height'; Smooth; Noise adds bumps up to 'amount' metres high; Terrace; Erosion; Stamp presses a shape in; Reset goes back to the generated ground")]
    public SculptAction Action { get; set; } = SculptAction.Raise;

    [Description("Metres for Raise, Lower, Noise and Stamp. For the others how much of it to do, 0..1.")]
    public float Amount { get; set; } = 1f;

    [Description("The height SetHeight levels to. The ground at the first point if left out.")]
    public float? Height { get; set; }

    [Description("Smooth, Terrace and Erosion: how many times over")]
    public int Passes { get; set; } = 4;

    [Description("Noise: metres between bumps")]
    public float NoiseSize { get; set; } = 12f;

    public bool NoiseRidged { get; set; }

    [Description("Terrace: metres between steps")]
    public float TerraceStep { get; set; } = 3f;

    [Description("Stamp: cone, crater, mesa, ridge or the path of a grayscale image")]
    public string Stamp { get; set; } = "cone";

    [Description("Stamp: degrees")]
    public float StampRotation { get; set; }
}

internal sealed class PaintEdit : Region
{
    [Description("The name or id of a ground material, see list_materials")]
    public string Material { get; set; } = "";

    [Description("0..1: how much the material replaces what's there")]
    public float Strength { get; set; } = 1f;

    [Description("Ground materials to paint over; others stay")]
    public string[]? OnlyOn { get; set; }

    [Description("Ground materials that stay, such as those of the square and the paths")]
    public string[]? Except { get; set; }

    [Description("Metres of the patches to break the paint up into. 0 paints evenly.")]
    public float PatchSize { get; set; }

    [Description("0..1: how much of the area patches cover")]
    public float PatchCoverage { get; set; } = 0.5f;
}
