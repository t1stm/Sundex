// Lays out a tiling piece of bark: how high it stands, from 0 in a furrow to 1 on a plate, and each plate's tone.
// Plates are scattered first, and the furrows and cracks between them, their ragged edges and their grain follow from
// where they meet. tree_bark_surface turns the height into normals and occlusion.
import tree_bark;
import tiling_noise;

[[vk::binding(2, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> HeightOut;
[[vk::binding(3, 0)]] [[vk::image_format("r8")]] RWTexture2D<float> ToneOut;

struct BarkBakePush
{
    uint Species;
};
[[vk::push_constant]] ConstantBuffer<BarkBakePush> Push;

static const int2 TileMetres = int2(BarkTile);

float noise(float2 metres, int2 cells, uint salt) { return tilingNoise(metres, cells, TileMetres, salt); }
float fbm(float2 metres, int2 cells, uint octaves, uint salt) { return tilingFbm(metres, cells, TileMetres, octaves, salt); }

// Oak: long plates that join and part, with deep furrows along the trunk and thin cracks across it.
float oakHeight(float2 p, out float tone)
{
    float2 bent = p + float2(0.011 * fbm(p, int2(5, 3), 2u, 1u), 0.030 * noise(p, int2(9, 4), 7u));
    // Bites out of the plates' edges, from finger-wide ones down to splinters.
    float2 bites = float2(fbm(p, int2(30, 24), 3u, 11u), fbm(p, int2(26, 30), 3u, 17u));
    float2 ragged = bent + float2(0.0062, 0.0105) * bites;

    const int2 cells = int2(27, 6);
    int2 period = cells * TileMetres;
    Plate plate = nearestPlate(ragged * float2(cells), period, 3u);
    float widen = 1.0 + 1.1 * noise(p, int2(6, 4), 23u);
    float height = 1.0;
    float edge = 1.0; // metres to the nearest open furrow
    for (uint i = 0u; i < 25u; i++)
    {
        if (i == 12u) continue;
        Border border = plateBorder(plate, i, cells, period, 3u);
        float open = randomOf(border.Hash);
        float upright = smoothstep(0.86, 0.99, border.Upright);
        // Some neighbours have grown together and only a shallow seam is left.
        float depth = lerp(0.30 + 0.40 * open, open < 0.16 ? 0.45 : 0.86 + 0.14 * open, upright);
        float width = lerp(0.0022 + 0.0040 * open, 0.0075 + 0.0080 * open, upright) * widen;
        float wall = saturate(border.Distance / width);
        // Steep at the plate and rounded at the bottom.
        height = min(height, 1.0 - depth * (1.0 - wall) * (1.0 - wall * wall * 0.55));
        if (depth > 0.6) edge = min(edge, border.Distance - width);
    }

    float2 random = randomPair(plate.Hash);
    float top = smoothstep(0.45, 0.95, height);
    // Plates stand at their own height and lean, and round off towards their edges.
    float lean = plate.Offset.x * (random.x - 0.5) * 0.34 + plate.Offset.y * (random.y - 0.5) * 0.26;
    height += top * (lean - 0.20 * randomOf(plate.Hash) - 0.12 * (1.0 - smoothstep(0.0, 0.010, edge)));

    // Plates break across into blocks, here and there, and each block has weathered down differently.
    const int2 blockCells = int2(34, 21);
    float2 blockPoint = bent + float2(0.0075 * fbm(p, int2(48, 40), 3u, 29u), 0.0105 * fbm(p, int2(44, 30), 3u, 31u));
    Plate block = nearestPlate(blockPoint * float2(blockCells), blockCells * TileMetres, 41u);
    float worn = smoothstep(-0.25, 0.35, fbm(p, int2(8, 6), 2u, 47u)); // where the cracks have opened
    float crack = 0.0;
    for (uint i = 0u; i < 25u; i++)
    {
        if (i == 12u) continue;
        Border border = plateBorder(block, i, blockCells, blockCells * TileMetres, 41u);
        float across = 1.0 - smoothstep(0.45, 0.95, border.Upright);
        float open = smoothstep(0.30, 1.0, randomOf(border.Hash)) * lerp(0.35, 1.0, across) * worn;
        crack = max(crack, open * (1.0 - smoothstep(0.0, 0.0012 + 0.0026 * open, border.Distance)));
    }
    height -= crack * 0.30;
    height += (randomOf(block.Hash) - 0.5) * 0.17 * top;

    // Cork layers show as ledges on the furrows' walls and as flaked-off patches on the plates.
    float strata = fbm(p, int2(22, 30), 3u, 53u);
    float layers = height * 6.0 + 1.9 * strata;
    float stepped = (floor(layers) + smoothstep(0.45, 0.85, frac(layers)) - 1.9 * strata) / 6.0;
    height = lerp(height, stepped, 0.48);

    // Grain: fibres along the trunk, pits, and dust-sized roughness.
    float fibres = fbm(p, int2(90, 20), 2u, 61u);
    float pits = fbm(p, int2(70, 60), 3u, 71u);
    height += 0.050 * fibres + 0.060 * pits + 0.030 * fbm(p, int2(210, 150), 2u, 89u) - 0.10 * smoothstep(0.28, 0.60, fbm(p, int2(80, 60), 2u, 79u)) * top;
    tone = saturate(0.5 + 0.40 * (random.x - 0.5) + 0.34 * (randomOf(block.Hash * 7u) - 0.5)
        + 0.30 * fbm(p, int2(7, 5), 3u, 83u) + 0.45 * pits + 0.25 * fibres);
    return saturate(0.04 + 0.92 * height);
}

// Spruce: small rounded scales that overlap like shingles, each lifted along its lower edge.
float spruceScales(float2 p, int2 cells, float reach, uint salt, inout float height, inout uint top)
{
    float2 q = p * float2(cells);
    int2 period = cells * TileMetres;
    int2 home = int2(floor(q));
    float rim = 1.0; // cells to the edge of the scale on top
    for (int i = 0; i < 25; i++)
    {
        int2 cell = home + int2(i % 5, i / 5) - 2;
        uint hash = hashCell(cell, period, salt + 101u);
        float2 random = randomPair(hash);
        float2 offset = q - plateCentre(cell, period, salt);
        // Wider or taller, and never quite round.
        float2 shape = offset * float2(lerp(0.85, 1.25, random.x), lerp(1.20, 0.85, random.x));
        float angle = atan2(shape.y, shape.x);
        float radius = reach * (0.80 + 0.35 * random.y + 0.07 * sin(angle * 3.0 + random.x * 40.0) + 0.05 * sin(angle * 5.0 + random.y * 40.0));
        float inside = radius - length(shape);
        if (inside <= 0.0) continue;
        float scale = 0.30 + 0.38 * randomOf(hash) - 0.30 * offset.y - 0.10 * offset.x * (random.y - 0.5);
        scale *= smoothstep(0.0, 0.09, inside);
        if (scale <= height) continue;
        height = scale;
        top = hash;
        rim = inside;
    }
    return rim;
}

float spruceHeight(float2 p, out float tone)
{
    float2 bent = p + float2(0.0055 * fbm(p, int2(38, 38), 3u, 1u), 0.0060 * fbm(p, int2(36, 40), 3u, 7u));
    float ground = 0.12 + 0.16 * fbm(p, int2(40, 30), 3u, 11u);
    float height = ground;
    uint top = 0u;
    spruceScales(bent, int2(40, 29), 0.70, 3u, height, top);
    // Younger flakes on top, in patches.
    float young = smoothstep(-0.10, 0.25, fbm(p, int2(7, 6), 2u, 23u));
    float flakes = 0.0;
    uint flake = 0u;
    spruceScales(bent + 0.31, int2(76, 60), 0.62, 41u, flakes, flake);
    if (flake != 0u && randomOf(flake * 3u) < 0.55 * young)
    {
        height += 0.22 * flakes;
        top = flake;
    }
    float broad = fbm(p, int2(5, 3), 2u, 53u);
    height += 0.14 * broad;
    float grain = fbm(p, int2(110, 90), 3u, 61u);
    height += 0.095 * grain + 0.050 * fbm(p, int2(60, 190), 2u, 71u);
    tone = saturate(0.5 + 0.60 * (randomOf(top * 7u + 1u) - 0.5) + 0.45 * fbm(p, int2(9, 7), 3u, 83u) + 0.45 * grain);
    return saturate(0.05 + 0.95 * height);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint w, h;
    HeightOut.GetDimensions(w, h);
    float2 p = (float2(tid.xy) + 0.5) / float2(w, h) * BarkTile;
    float tone;
    HeightOut[tid.xy] = Push.Species == 2u ? spruceHeight(p, tone) : oakHeight(p, tone);
    ToneOut[tid.xy] = tone;
}
