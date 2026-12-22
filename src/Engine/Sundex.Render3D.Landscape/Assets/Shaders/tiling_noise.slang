// Noise and scattered cells that repeat with a tile, for the textures that compute shaders bake.
module tiling_noise;

public uint hashCell(int2 cell, int2 period, uint salt)
{
    cell = ((cell % period) + period) % period;
    uint h = uint(cell.x) * 0x9E3779B1u + uint(cell.y) * 0x85EBCA77u + salt * 0xC2B2AE3Du;
    h = (h ^ (h >> 16u)) * 0x7FEB352Du;
    h = (h ^ (h >> 15u)) * 0x846CA68Bu;
    return h ^ (h >> 16u);
}

public float2 randomPair(uint h) { return float2(h & 0xFFFFu, h >> 16u) * (1.0 / 65535.0); }
public float randomOf(uint h) { return float((h * 0x2545F491u) >> 16u) * (1.0 / 65535.0); }

// Gradient noise of about -0.7 to 0.7 with `cells` cells per metre, repeating every `tile` metres.
public float tilingNoise(float2 metres, int2 cells, int2 tile, uint salt)
{
    float2 p = metres * float2(cells);
    int2 period = cells * tile;
    int2 cell = int2(floor(p));
    float2 f = p - float2(cell);
    float2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    float corner[4];
    for (int i = 0; i < 4; i++)
    {
        int2 o = int2(i & 1, i >> 1);
        float angle = randomOf(hashCell(cell + o, period, salt)) * 6.2831853;
        corner[i] = dot(float2(cos(angle), sin(angle)), f - float2(o));
    }
    return lerp(lerp(corner[0], corner[1], u.x), lerp(corner[2], corner[3], u.x), u.y);
}

public float tilingFbm(float2 metres, int2 cells, int2 tile, uint octaves, uint salt)
{
    float sum = 0.0, amplitude = 1.0;
    for (uint i = 0u; i < octaves; i++)
    {
        sum += tilingNoise(metres, cells, tile, salt + i) * amplitude;
        cells *= 2;
        amplitude *= 0.5;
    }
    return sum;
}

// The cells of a jittered grid around a point: the nearest one, and what lies between it and its neighbours.
public struct Plate
{
    public int2 Cell;
    public float2 Offset; // from its middle, in cells
    public uint Hash;
};

public struct Border
{
    public float Distance;  // metres
    public float Upright;   // 1 where it runs along y, 0 across it
    public uint Hash;       // the same from both sides
};

static const float PlateJitter = 0.82;

public float2 plateCentre(int2 cell, int2 period, uint salt)
{
    return float2(cell) + 0.5 + PlateJitter * (randomPair(hashCell(cell, period, salt)) - 0.5);
}

public Plate nearestPlate(float2 p, int2 period, uint salt)
{
    Plate plate = (Plate)0;
    int2 home = int2(floor(p));
    float best = 1e9;
    for (int i = 0; i < 25; i++)
    {
        int2 cell = home + int2(i % 5, i / 5) - 2;
        float2 offset = p - plateCentre(cell, period, salt);
        float d = dot(offset, offset);
        if (d >= best) continue;
        best = d;
        plate.Cell = cell;
        plate.Offset = offset;
    }
    plate.Hash = hashCell(plate.Cell, period, salt + 101u);
    return plate;
}

// The border with the i-th of the 24 cells around a plate. Distances are in metres, as the cells are longer than wide.
public Border plateBorder(Plate plate, uint i, int2 cells, int2 period, uint salt)
{
    int2 step = int2(i % 5u, i / 5u) - 2;
    int2 other = plate.Cell + step;
    float2 between = plateCentre(other, period, salt) - plateCentre(plate.Cell, period, salt);
    float2 n = normalize(between);
    float2 slope = n * float2(cells);
    Border border;
    border.Distance = (0.5 * length(between) - dot(plate.Offset, n)) / length(slope);
    border.Upright = abs(slope.x) / length(slope);
    border.Hash = plate.Hash ^ hashCell(other, period, salt + 101u);
    return border;
}
