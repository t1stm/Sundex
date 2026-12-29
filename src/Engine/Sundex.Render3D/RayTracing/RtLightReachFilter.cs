using OpenTK.Mathematics;

namespace Sundex.Render3D;

/// <summary>
///     Fast 3D bounding-sphere and spotlight-cone reach test for active local lights. Because any shadow ray from a lit
///     surface or fog cell inside a light's sphere to the light stays strictly inside that sphere (and spotlight cone),
///     static instances that do not intersect any active light's volume can be omitted from <see cref="RtSceneManager.LightTlas" />.
/// </summary>
internal sealed class RtLightReachFilter
{
    private const int GridSide = 32;
    private const int GridCells = GridSide * GridSide;
    private const int DirectTestLimit = 8;
    // Covers maximum soft-shadow ray target jitter (SoftShadowLights caps at 0.10 m at softness=2) plus small margin.
    private const float SoftShadowMargin = 0.25f;

    private struct ActiveLight
    {
        public Vector3 Position;
        public float Radius;
        public Vector3 SpotDir;
        public float CosOuter;
        public float SinOuter;
        public bool IsSpot;
    }

    private ActiveLight[] _lights = [];
    private int _lightCount;
    private Vector3 _min;
    private Vector3 _max;

    private readonly int[] _cellCounts = new int[GridCells];
    private readonly int[] _cellStarts = new int[GridCells];
    private readonly int[] _cellOffsets = new int[GridCells];
    private int[] _cellIndices = [];
    private float _invCellX;
    private float _invCellZ;
    private bool _hasGrid;

    public int ActiveLightCount => _lightCount;

    public void Build(
        ReadOnlySpan<Vector4> bounds,
        ReadOnlySpan<LightShade> shades,
        Vector3 cameraPosition,
        float maxCameraDistance)
    {
        _lightCount = 0;
        _hasGrid = false;
        if (bounds.IsEmpty) return;

        var hasShades = shades.Length >= bounds.Length;
        var limitDistance = maxCameraDistance > 0f;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);

        for (var i = 0; i < bounds.Length; i++)
        {
            var b = bounds[i];
            if (b.W <= 0f) continue;

            if (hasShades)
            {
                var ci = shades[i].ColorIntensity;
                if (ci.W <= 0f || (ci.X <= 0f && ci.Y <= 0f && ci.Z <= 0f)) continue;
            }

            var reach = b.W + SoftShadowMargin;
            if (limitDistance)
            {
                var camLimit = maxCameraDistance + reach;
                if ((b.Xyz - cameraPosition).LengthSquared > camLimit * camLimit) continue;
            }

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

            if (_lightCount == _lights.Length)
                Array.Resize(ref _lights, Math.Max(16, _lights.Length * 2));

            _lights[_lightCount++] = new ActiveLight
            {
                Position = b.Xyz,
                Radius = reach,
                SpotDir = dir,
                CosOuter = cosOuter,
                SinOuter = sinOuter,
                IsSpot = isSpot
            };

            var rVec = new Vector3(reach);
            min = Vector3.ComponentMin(min, b.Xyz - rVec);
            max = Vector3.ComponentMax(max, b.Xyz + rVec);
        }

        if (_lightCount == 0) return;
        _min = min;
        _max = max;

        if (_lightCount <= DirectTestLimit) return;

        var spanX = _max.X - _min.X;
        var spanZ = _max.Z - _min.Z;
        if (spanX <= 1e-3f || spanZ <= 1e-3f) return;

        _hasGrid = true;
        _invCellX = GridSide / spanX;
        _invCellZ = GridSide / spanZ;
        Array.Clear(_cellCounts, 0, GridCells);

        var totalEntries = 0;
        for (var i = 0; i < _lightCount; i++)
        {
            ref readonly var light = ref _lights[i];
            var (x0, x1) = CellRangeX(light.Position.X - light.Radius, light.Position.X + light.Radius);
            var (z0, z1) = CellRangeZ(light.Position.Z - light.Radius, light.Position.Z + light.Radius);
            for (var z = z0; z <= z1; z++)
            {
                var row = z * GridSide;
                for (var x = x0; x <= x1; x++)
                    _cellCounts[row + x]++;
            }
            totalEntries += (x1 - x0 + 1) * (z1 - z0 + 1);
        }

        if (_cellIndices.Length < totalEntries)
            _cellIndices = new int[Math.Max(totalEntries, _cellIndices.Length * 2)];

        var cursor = 0;
        for (var c = 0; c < GridCells; c++)
        {
            _cellStarts[c] = cursor;
            _cellOffsets[c] = cursor;
            cursor += _cellCounts[c];
        }

        for (var i = 0; i < _lightCount; i++)
        {
            ref readonly var light = ref _lights[i];
            var (x0, x1) = CellRangeX(light.Position.X - light.Radius, light.Position.X + light.Radius);
            var (z0, z1) = CellRangeZ(light.Position.Z - light.Radius, light.Position.Z + light.Radius);
            for (var z = z0; z <= z1; z++)
            {
                var row = z * GridSide;
                for (var x = x0; x <= x1; x++)
                    _cellIndices[_cellOffsets[row + x]++] = i;
            }
        }
    }

    public bool Intersects(in Vector4 sphere)
    {
        if (_lightCount == 0) return false;
        var radius = MathF.Max(sphere.W, 0f);
        if (sphere.X + radius < _min.X || sphere.X - radius > _max.X
            || sphere.Y + radius < _min.Y || sphere.Y - radius > _max.Y
            || sphere.Z + radius < _min.Z || sphere.Z - radius > _max.Z)
            return false;

        if (!_hasGrid)
            return IntersectsAnyDirect(sphere.Xyz, radius);

        var (x0, x1) = CellRangeX(sphere.X - radius, sphere.X + radius);
        var (z0, z1) = CellRangeZ(sphere.Z - radius, sphere.Z + radius);
        if ((x1 - x0 + 1) * (z1 - z0 + 1) > _lightCount)
            return IntersectsAnyDirect(sphere.Xyz, radius);

        var center = sphere.Xyz;
        for (var z = z0; z <= z1; z++)
        {
            var row = z * GridSide;
            for (var x = x0; x <= x1; x++)
            {
                var cell = row + x;
                var count = _cellCounts[cell];
                if (count == 0) continue;
                var start = _cellStarts[cell];
                var end = start + count;
                for (var k = start; k < end; k++)
                {
                    if (IntersectsLight(in _lights[_cellIndices[k]], center, radius))
                        return true;
                }
            }
        }
        return false;
    }

    private bool IntersectsAnyDirect(Vector3 center, float radius)
    {
        for (var i = 0; i < _lightCount; i++)
        {
            if (IntersectsLight(in _lights[i], center, radius))
                return true;
        }
        return false;
    }

    private static bool IntersectsLight(in ActiveLight light, Vector3 center, float radius)
    {
        var v = center - light.Position;
        var distSq = v.LengthSquared;
        var sumR = light.Radius + radius;
        if (distSq > sumR * sumR) return false;
        if (!light.IsSpot) return true;

        var coneRadius = radius + SoftShadowMargin;
        if (distSq <= coneRadius * coneRadius) return true;

        var dist = MathF.Sqrt(distSq);
        var cosTheta = Vector3.Dot(v, light.SpotDir) / dist;
        if (cosTheta >= light.CosOuter) return true;

        var sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
        var cosDiff = cosTheta * light.CosOuter + sinTheta * light.SinOuter;
        if (cosDiff < 0f) return false;
        var sinDiff = sinTheta * light.CosOuter - cosTheta * light.SinOuter;
        return sinDiff * dist <= coneRadius;
    }

    private (int Min, int Max) CellRangeX(float minX, float maxX) => (
        Math.Clamp((int)((minX - _min.X) * _invCellX), 0, GridSide - 1),
        Math.Clamp((int)((maxX - _min.X) * _invCellX), 0, GridSide - 1));

    private (int Min, int Max) CellRangeZ(float minZ, float maxZ) => (
        Math.Clamp((int)((minZ - _min.Z) * _invCellZ), 0, GridSide - 1),
        Math.Clamp((int)((maxZ - _min.Z) * _invCellZ), 0, GridSide - 1));
}
