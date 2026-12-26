using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape;

/// <summary>
///     Marks the ground near a set of lights in square cells around a point, so asking whether a tree stands near one is
///     a single lookup. Cells the reach only touches count too.
/// </summary>
internal sealed class LightReachGrid
{
    private const float CellMeters = 8f;

    private bool[] _cells = [];
    private Vector2 _origin;
    private int _side;

    /// <param name="lights">Positions, with each light's radius in W.</param>
    /// <param name="center">The middle of the covered square, as (X, Z).</param>
    /// <param name="distance">Half the covered square's side, in meters; zero or less covers nothing.</param>
    /// <param name="margin">Added to each light's radius, in meters.</param>
    /// <param name="shades">Optional per-light shade data; when provided, spotlights cull cells outside their 3D cone.</param>
    public void Build(ReadOnlySpan<Vector4> lights, Vector2 center, float distance, float margin,
        ReadOnlySpan<LightShade> shades = default)
    {
        _side = distance > 0f && !lights.IsEmpty ? 2 * (int)MathF.Ceiling(distance / CellMeters) : 0;
        if (_side == 0) return;
        _origin = center - new Vector2(_side * CellMeters * 0.5f);
        if (_cells.Length < _side * _side) _cells = new bool[_side * _side];
        else Array.Clear(_cells, 0, _side * _side);

        const float cellHalfDiag = CellMeters * 0.70710678f;
        var hasShades = shades.Length >= lights.Length;
        for (var i = 0; i < lights.Length; i++)
        {
            var light = lights[i];
            var reach = light.W + margin;
            var circleLimitSq = (reach + cellHalfDiag) * (reach + cellHalfDiag);
            var (x0, x1) = (Cell(light.X - reach - _origin.X), Cell(light.X + reach - _origin.X));
            var (z0, z1) = (Cell(light.Z - reach - _origin.Y), Cell(light.Z + reach - _origin.Y));
            if (x1 < 0 || z1 < 0 || x0 >= _side || z0 >= _side) continue;
            (x0, x1) = (Math.Max(x0, 0), Math.Min(x1, _side - 1));
            (z0, z1) = (Math.Max(z0, 0), Math.Min(z1, _side - 1));

            var isSpot = false;
            var dir = Vector3.Zero;
            var cosOuter = -2f;
            var sinOuter = 0f;
            if (hasShades)
            {
                var spot = shades[i].SpotDirScale;
                var scale = spot.Xyz.Length;
                if (scale > 1e-6f)
                {
                    isSpot = true;
                    dir = spot.Xyz / scale;
                    cosOuter = Math.Clamp(-spot.W / scale, -1f, 1f);
                    sinOuter = MathF.Sqrt(MathF.Max(0f, 1f - cosOuter * cosOuter));
                }
            }

            var conePad = margin + cellHalfDiag;
            var conePadSq = conePad * conePad;
            for (var z = z0; z <= z1; z++)
            {
                var dz = _origin.Y + (z + 0.5f) * CellMeters - light.Z;
                var rowBase = z * _side;
                for (var x = x0; x <= x1; x++)
                {
                    if (_cells[rowBase + x]) continue;
                    var dx = _origin.X + (x + 0.5f) * CellMeters - light.X;
                    var h2 = dx * dx + dz * dz;
                    if (h2 > circleLimitSq) continue;
                    if (isSpot && h2 > conePadSq)
                    {
                        var h = MathF.Sqrt(h2);
                        var invH = 1f / h;
                        var projH = (dx * dir.X + dz * dir.Z) * invH;
                        // Maximum dot((dx, dy, dz)/|(dx, dy, dz)|, dir) across all tree heights dy.
                        var maxDot = projH > 0f ? MathF.Sqrt(projH * projH + dir.Y * dir.Y) : MathF.Abs(dir.Y);
                        var sinExpand = conePad * invH;
                        var cosExpand = MathF.Sqrt(MathF.Max(0f, 1f - sinExpand * sinExpand));
                        var minDot = cosOuter * cosExpand - sinOuter * sinExpand;
                        if (maxDot < minDot) continue;
                    }
                    _cells[rowBase + x] = true;
                }
            }
        }
    }

    public bool Contains(float x, float z)
    {
        var (cx, cz) = (Cell(x - _origin.X), Cell(z - _origin.Y));
        return (uint)cx < (uint)_side && (uint)cz < (uint)_side && _cells[cz * _side + cx];
    }

    private static int Cell(float offset) => (int)MathF.Floor(offset / CellMeters);
}
