// Lays out a tiling piece of bare soil or rock: how high it stands, from 0 to 1, how its colour differs from the
// material's, and its roughness. ground_bake_surface turns the height into normals and occlusion.
import tiling_noise;

[[vk::binding(2, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> HeightOut;
[[vk::binding(3, 0)]] [[vk::image_format("rgba8")]] RWTexture2D<float4> ColorOut; // see EncodeGroundTint

struct GroundBakePush
{
    uint Rock;
    float Tile;  // metres
    float Depth; // metres from the lowest point to the highest
};
[[vk::push_constant]] ConstantBuffer<GroundBakePush> Push;

static const int2 TileMetres = int2(3);

float noise(float2 metres, int2 cells, uint salt) { return tilingNoise(metres, cells, TileMetres, salt); }
float fbm(float2 metres, int2 cells, uint octaves, uint salt) { return tilingFbm(metres, cells, TileMetres, octaves, salt); }

struct Ground
{
    float Height;    // metres
    float3 Tint;     // of the material's colour
    float Roughness; // added to the material's
};

float2 turned(float2 p, float angle)
{
    float s, c;
    sincos(angle, s, c);
    return float2(p.x * c + p.y * s, p.y * c - p.x * s);
}

// Stones lying in the soil. `share` of the cells hold one, `sunk` of its height is below the ground.
void addStones(float2 p, int cells, float share, float sunk, uint salt, inout Ground ground)
{
    float2 q = p * float(cells);
    int2 home = int2(floor(q));
    int period = cells * TileMetres.x;
    float ground0 = ground.Height;
    for (int i = 0; i < 9; i++)
    {
        int2 cell = home + int2(i % 3, i / 3) - 1;
        uint hash = hashCell(cell, period, salt);
        if (randomOf(hash * 3u + 1u) >= share) continue;
        float2 random = randomPair(hash);
        float2 centre = float2(cell) + 0.5 + 0.5 * (random - 0.5);
        float size = lerp(0.16, 0.42, pow(randomOf(hash * 5u + 3u), 2.2));
        float2 offset = turned(q - centre, random.x * 6.2831853) / float2(1.0, lerp(0.58, 0.95, random.y));
        // The inside of a few rounded sides, so that each stone has its own corners.
        float side = 0.0, power = 0.0;
        for (int k = 0; k < 6; k++)
        {
            float angle = (float(k) + 0.75 * (randomOf(hash * (7u + uint(k) * 2u)) - 0.5)) * 1.0471976;
            float d = dot(offset, float2(cos(angle), sin(angle))) / lerp(0.80, 1.0, randomOf(hash * (31u + uint(k) * 2u)));
            side = max(side, d);
        }
        power = side / size;
        if (power >= 1.0) continue;
        float dome = pow(1.0 - power * power * power, 0.55);
        float lean = dot(offset / size, random - 0.5) * 0.7;
        float metres = size / float(cells);
        float grain = noise(p, int2(150), salt + 9u) * 0.05;
        float height = ground0 + metres * ((dome + lean * dome) * 0.85 - sunk + grain);
        if (height <= ground.Height) continue;
        // Soil sticks to the stone's foot.
        float clean = smoothstep(0.0, 0.0035, height - ground.Height);
        float kind = randomOf(hash * 11u);
        float3 tint = kind < 0.55 ? float3(1.42, 1.66, 2.10) : kind < 0.82 ? float3(1.75, 1.80, 1.85) : float3(1.02, 1.08, 1.32);
        tint *= lerp(0.70, 1.15, randomOf(hash * 13u)) * (1.0 + 0.35 * noise(p, int2(190), salt + 5u));
        ground.Tint = lerp(ground.Tint, tint, clean * 0.88);
        ground.Roughness = lerp(ground.Roughness, -0.16, clean);
        ground.Height = height;
    }
}

// Rounded lumps of soil of about 1 / cells metres.
float crumbs(float2 p, int cells, uint salt, out uint hash)
{
    int period = cells * TileMetres.x;
    Plate plate = nearestPlate(p * float(cells), period, salt);
    float edge = 1.0;
    for (uint i = 0u; i < 25u; i++)
    {
        if (i == 12u) continue;
        edge = min(edge, plateBorder(plate, i, int2(cells), period, salt).Distance * float(cells));
    }
    hash = plate.Hash;
    float round = saturate(edge / 0.34);
    return sqrt(round * (2.0 - round)) * lerp(0.35, 1.0, randomOf(plate.Hash));
}

// Dead grass and thin twigs lying on top.
void addStraw(float2 p, int cells, float share, uint salt, inout Ground ground)
{
    float2 q = p * float(cells);
    int2 home = int2(floor(q));
    int period = cells * TileMetres.x;
    for (int i = 0; i < 9; i++)
    {
        int2 cell = home + int2(i % 3, i / 3) - 1;
        uint hash = hashCell(cell, period, salt);
        if (randomOf(hash * 3u + 1u) >= share) continue;
        float2 random = randomPair(hash);
        float2 offset = turned(q - (float2(cell) + 0.5 + 0.4 * (random - 0.5)), randomOf(hash * 5u) * 6.2831853);
        float half = lerp(0.25, 0.75, random.x);
        offset.y += (offset.x * offset.x - 0.1) * (random.y - 0.5) * 0.9;
        float width = lerp(0.0007, 0.0016, randomOf(hash * 7u)) * float(cells);
        float across = abs(offset.y) / (width * (1.0 - 0.6 * saturate(abs(offset.x) / half)));
        if (across >= 1.0 || abs(offset.x) >= half) continue;
        float height = ground.Height + 0.0016 * sqrt(1.0 - across * across);
        bool twig = random.y > 0.72;
        ground.Tint = (twig ? float3(0.62, 0.66, 0.78) : float3(1.95, 2.10, 2.05)) * lerp(0.7, 1.1, random.x);
        ground.Roughness = -0.10;
        ground.Height = height;
    }
}

Ground soil(float2 p)
{
    Ground ground;
    float2 bent = p + 0.012 * float2(fbm(p, int2(9), 3u, 1u), fbm(p, int2(9), 3u, 7u));
    float broad = fbm(p, int2(1), 3u, 11u);
    float loose = smoothstep(-0.22, 0.30, fbm(p, int2(2), 3u, 17u)); // crumbled, or trodden down
    uint big, middle, small;
    float a = crumbs(bent, 15, 23u, big);
    float b = crumbs(bent + 0.4, 37, 29u, middle);
    float c = crumbs(bent + 0.7, 90, 31u, small);
    float lumps = a * step(randomOf(big * 3u), 0.60);
    float grain = fbm(p, int2(70), 4u, 37u);
    float fine = noise(p, int2(330), 43u);
    ground.Height = 0.011 * broad
        + loose * (0.0135 * lumps + 0.0066 * b + 0.0026 * c)
        + (1.0 - loose) * (0.0022 * b + 0.0014 * c)
        + 0.0042 * grain + 0.0008 * fine;

    // Loose tops dry out pale, and hollows stay damp and dark.
    float dry = saturate(0.42 + 0.34 * lumps * loose + 0.22 * b + 0.55 * grain + 0.35 * broad);
    ground.Tint = lerp(float3(0.62, 0.58, 0.52), float3(1.30, 1.34, 1.42), dry);
    ground.Tint *= 1.0 + 0.16 * (randomOf(middle * 5u) - 0.5) + 0.22 * (randomOf(small * 5u) - 0.5) + 0.34 * fine;
    ground.Roughness = 0.03 * dry;

    addStraw(p, 7, 0.30, 47u, ground);
    float stony = smoothstep(-0.30, 0.35, fbm(p + 0.37, int2(2), 2u, 53u));
    addStones(p, 34, 0.07 + 0.42 * stony, 0.22, 59u, ground);
    addStones(p, 14, 0.04 + 0.22 * stony, 0.28, 61u, ground);
    addStones(p, 5, 0.12, 0.34, 67u, ground);
    addStraw(p + 0.21, 9, 0.26, 71u, ground);
    return ground;
}

// Blocks broken along joints: each has settled and tilted its own way. Returns the height in metres. `slump` is how far
// from a joint the step between two blocks has worn down.
float blocks(float2 p, int2 cells, float settle, float tilt, float gap, float open, float slump, float wander, uint salt,
    out uint hash, out float crack)
{
    int2 period = cells * TileMetres;
    Plate plate = nearestPlate(p * float2(cells), period, salt);
    float2 lean = randomPair(plate.Hash) - 0.5;
    float height = settle * (randomOf(plate.Hash * 5u) - 0.5) + tilt * dot(plate.Offset, lean);
    float shared = 0.0, sum = 0.0;
    crack = 0.0;
    float chamfer = 0.0;
    for (uint i = 0u; i < 25u; i++)
    {
        if (i == 12u) continue;
        Border border = plateBorder(plate, i, cells, period, salt);
        // Joints open and close along their length.
        float width = gap * lerp(0.35, 1.6, randomOf(border.Hash)) * wander;
        if (width > 0.0002 && randomOf(border.Hash * 3u) < open)
            crack = max(crack, (1.0 - smoothstep(0.10 * width, width, border.Distance)) * saturate(wander * 2.0));
        chamfer = max(chamfer, 1.0 - smoothstep(0.0, 5.0 * gap, border.Distance));
        float near = 1.0 - smoothstep(0.0, slump, border.Distance);
        if (near <= 0.0) continue;
        int2 step = int2(i % 5u, i / 5u) - 2;
        int2 cell = plate.Cell + step;
        uint other = hashCell(cell, period, salt + 101u);
        float2 offset = p * float2(cells) - plateCentre(cell, period, salt);
        sum += near * (settle * (randomOf(other * 5u) - 0.5) + tilt * dot(offset, randomPair(other) - 0.5));
        shared += near;
    }
    hash = plate.Hash;
    return (height + sum) / (1.0 + shared) - 0.45 * gap * chamfer * chamfer;
}

Ground rock(float2 p)
{
    Ground ground;
    float2 bent = p + 0.055 * float2(fbm(p, int2(2), 3u, 1u), fbm(p, int2(2), 3u, 7u))
        + 0.006 * float2(fbm(p, int2(22), 3u, 13u), fbm(p, int2(22), 3u, 17u));
    uint big, middle, small;
    float bigCrack, middleCrack, smallCrack;
    float wander = saturate(0.55 + 1.5 * fbm(p, int2(4), 3u, 19u));
    float height = blocks(bent, int2(1, 2), 0.060, 0.090, 0.009, 0.60, 0.050, 0.2 + 0.9 * wander, 23u, big, bigCrack);
    height += blocks(bent, int2(3, 6), 0.024, 0.060, 0.0050, 0.40, 0.022, wander, 29u, middle, middleCrack);
    height += blocks(bent + 0.4, int2(11, 17), 0.0070, 0.0230, 0.0016, 0.14, 0.006, 1.0 - 0.7 * wander, 31u, small, smallCrack);

    // Beds that weather back unevenly leave ledges.
    float bend = 0.045 * fbm(p, int2(2, 1), 4u, 37u) + 0.45 * height;
    float bed = (p.y + bend) * 9.0;
    float ledge = randomOf(hashCell(int2(int(floor(bed)), 0), int2(27, 1), 41u));
    float next = randomOf(hashCell(int2(int(floor(bed)) + 1, 0), int2(27, 1), 41u));
    float layered = smoothstep(-0.10, 0.35, fbm(p, int2(1), 2u, 43u));
    height += 0.020 * layered * lerp(ledge, next, smoothstep(0.55, 1.0, frac(bed)));

    float broad = fbm(p, int2(1), 4u, 47u);
    float rough = fbm(p, int2(24), 5u, 53u);
    float grain = noise(p, int2(300), 61u);
    float pits = smoothstep(0.24, 0.55, fbm(p, int2(60), 2u, 67u));
    float crack = max(bigCrack, max(0.75 * middleCrack, 0.45 * smallCrack));
    height += 0.030 * broad + 0.0062 * rough + 0.0008 * grain - 0.0022 * pits;
    height -= 0.024 * bigCrack + 0.011 * middleCrack + 0.0024 * smallCrack;
    ground.Height = height;

    float tone = 1.0 + 0.22 * (randomOf(big * 7u) - 0.5) + 0.26 * (randomOf(middle * 7u) - 0.5)
        + 0.14 * (randomOf(small * 7u) - 0.5) + 0.40 * rough + 0.30 * grain - 0.28 * pits;
    ground.Tint = tone;
    // Rust along some of the joints, dark weathering where water stands, and lichen on what sticks out.
    float rust = smoothstep(0.10, 0.55, fbm(p, int2(3), 4u, 71u)) * 0.60;
    ground.Tint *= lerp(float3(1.0), float3(1.14, 0.96, 0.76), rust);
    float weathered = smoothstep(0.02, 0.50, fbm(p, int2(2, 1), 5u, 79u));
    ground.Tint *= lerp(1.0, 0.62, weathered * 0.75);
    float spots = fbm(p, int2(11), 4u, 83u) + 0.55 * fbm(p, int2(1), 2u, 89u);
    float lichen = smoothstep(0.34, 0.44, spots) * smoothstep(-0.35, 0.10, rough) * (1.0 - crack);
    ground.Tint = lerp(ground.Tint, float3(1.42, 1.52, 1.30) * (0.85 + 0.6 * rough), lichen * 0.70);
    // Soil gathers in the cracks.
    ground.Tint = lerp(ground.Tint, float3(0.46, 0.38, 0.28), saturate(crack * 0.92));
    ground.Roughness = 0.06 * lichen + 0.05 * crack - 0.05 * weathered + 0.10 * rough;
    return ground;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint w, h;
    HeightOut.GetDimensions(w, h);
    float2 p = (float2(tid.xy) + 0.5) / float2(w, h) * Push.Tile;
    Ground ground = Push.Rock != 0u ? rock(p) : soil(p);
    HeightOut[tid.xy] = saturate(0.5 + ground.Height / Push.Depth);
    ColorOut[tid.xy] = float4(sqrt(saturate(ground.Tint * 0.25)), saturate(0.5 + ground.Roughness));
}
