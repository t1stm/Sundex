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
    public void Build(ReadOnlySpan<Vector4> lights, Vector2 center, float distance, float margin)
    {
        _side = distance > 0f && !lights.IsEmpty ? 2 * (int)MathF.Ceiling(distance / CellMeters) : 0;
        if (_side == 0) return;
        _origin = center - new Vector2(_side * CellMeters * 0.5f);
        if (_cells.Length < _side * _side) _cells = new bool[_side * _side];
        else Array.Clear(_cells, 0, _side * _side);

        foreach (ref readonly var light in lights)
        {
            var reach = light.W + margin;
            var (x0, x1) = (Cell(light.X - reach - _origin.X), Cell(light.X + reach - _origin.X));
            var (z0, z1) = (Cell(light.Z - reach - _origin.Y), Cell(light.Z + reach - _origin.Y));
            if (x1 < 0 || z1 < 0 || x0 >= _side || z0 >= _side) continue;
            (x0, x1) = (Math.Max(x0, 0), Math.Min(x1, _side - 1));
            for (var z = Math.Max(z0, 0); z <= Math.Min(z1, _side - 1); z++)
                _cells.AsSpan(z * _side + x0, x1 - x0 + 1).Fill(true);
        }
    }

    public bool Contains(float x, float z)
    {
        var (cx, cz) = (Cell(x - _origin.X), Cell(z - _origin.Y));
        return (uint)cx < (uint)_side && (uint)cz < (uint)_side && _cells[cz * _side + cx];
    }

    private static int Cell(float offset) => (int)MathF.Floor(offset / CellMeters);
}
