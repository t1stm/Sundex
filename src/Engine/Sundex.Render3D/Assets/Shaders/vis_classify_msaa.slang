// vis_classify for 4 samples per pixel. A pixel whose samples show one triangle is shaded once. The others are edges: each
// surface in them gets a place in the pool of shaded surfaces, and vis_composite_edges puts those on the samples.
import r3d_common;
import vis_common;
import vis_barycentrics;

// Whether a late depth prepass can have put custom geometry in front of triangles whose ids are still in the buffer.
[SpecializationConstant] const bool LateCustomGeometry = false;

[[vk::binding(3, 0)]] Sampler2DMS<uint2> VisBuffer;
[[vk::binding(4, 0)]] Sampler2DMS<float> Depth;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> Counts; // vis_common
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> EdgeTiles; // the arguments of an indexed draw, then each 8x8 tile with edges
[[vk::binding(7, 0)]] [[vk::image_format("r8ui")]] RWTexture2D<uint> PixelClasses;
[[vk::binding(11, 0)]] [[vk::image_format("r32ui")]] RWTexture2D<uint> EdgeTable; // only written for edges

// How far apart those sums may be. More takes the edge of a hill in front of another for one surface.
static const float SmoothTerrainStep = 0.0025;

struct VisClassifyPush
{
    uint2 Size;
    uint PoolSize;
};
[[vk::push_constant]] ConstantBuffer<VisClassifyPush> ClassifyPush; // r3d_common has a Push

groupshared uint sHasEdge;

void Count(uint counter, uint count)
{
    uint total = WaveActiveSum(count);
    if (total > 0u && WaveIsFirstLane()) InterlockedAdd(Counts[counter], total);
}

// perKind has 4 bits for each kind.
void CountKinds(uint first, uint perKind)
{
    uint present = WaveActiveBitOr(perKind);
    for (uint kind = 0u; kind < VisKinds; kind++)
        if (((present >> (kind * 4u)) & 0xFu) != 0u) Count(first + kind, (perKind >> (kind * 4u)) & 0xFu);
}

// Whether something is in front of a triangle at samples that hold its id, one bit each.
uint HiddenSamples(uint2 id, uint2 pixel, uint samples, float depth[4])
{
    VisTriangle t = LoadVisTriangle(id);
    float4x4 world = LoadTransform(t.Instance);
    float4 clip[3];
    for (uint i = 0u; i < 3u; i++)
        clip[i] = mul(float4(mul(float4(t.Vertices[i].Position(), 1.0), world).xyz - Frame.CameraPosNear.xyz, 0.0), VisGeo.ViewProj);
    uint hidden = 0u;
    for (uint s = 0u; s < 4u; s++)
    {
        if ((samples & (1u << s)) == 0u) continue;
        Barycentrics b = PixelBarycentrics(clip[0], clip[1], clip[2], float2(pixel) + 0.5 + VisSampleOffsets[s], Frame.ScreenProj.xy, Frame.CameraPosNear.w);
        // The margin is wide: a sample taken for a hidden one by mistake would stay black.
        if (depth[s] > b.Depth * 1.0001 + b.DepthWidth * 0.1) hidden |= 1u << s;
    }
    return hidden;
}

// Whether the samples of a pixel show the terrain without a step in it. Its vertices share their normals and what it shows doesn't
// follow its triangles, which are smaller than a pixel far away, so shading each of them shows no more than shading one. The
// stones of its relief do stand out.
bool IsSmoothTerrain(uint2 id[4], uint2 pixel)
{
    for (uint s = 0u; s < 4u; s++)
        if ((id[s].x & (0xFu << 28u | VisTerrainRelief)) != VisTerrain << 28u) return false;
    // On a plane, the depths of samples on opposite sides of the center add up to the same. An edge through the center does that
    // too, but the pixels next to this one tell it.
    float d = Depth.Load(int2(pixel), 0);
    float opposite = d + Depth.Load(int2(pixel), 3);
    float others = Depth.Load(int2(pixel), 1) + Depth.Load(int2(pixel), 2);
    float across = Depth.Load(int2(pixel) - int2(1, 0), 0) + Depth.Load(int2(pixel) + int2(1, 0), 0);
    float down = Depth.Load(int2(pixel) - int2(0, 1), 0) + Depth.Load(int2(pixel) + int2(0, 1), 0);
    return max(abs(opposite - others), max(abs(across - 2.0 * d), abs(down - 2.0 * d))) <= SmoothTerrainStep * opposite;
}

// Custom geometry has no ids that tell its surfaces apart, so depth does: the sample that most others are about as deep as,
// then the nearest one.
uint MainForwardSample(uint forward, float depth[4])
{
    uint main = 0u;
    float best = 0.0;
    for (uint s = 0u; s < 4u; s++)
    {
        if ((forward & (1u << s)) == 0u) continue;
        float score = depth[s];
        for (uint other = 0u; other < 4u; other++)
            if ((forward & (1u << other)) != 0u && abs(depth[other] - depth[s]) <= 0.02 * depth[s]) score += 2.0;
        if (score <= best) continue;
        best = score;
        main = s;
    }
    return main;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint2 pixel : SV_DispatchThreadID, uint2 tile : SV_GroupID, uint lane : SV_GroupIndex)
{
    if (lane == 0u) sHasEdge = 0u;
    GroupMemoryBarrierWithGroupSync();

    bool inside = all(pixel < ClassifyPush.Size);
    uint kind = 0u;        // what to shade the pixel as if it has one surface, or room for one
    uint surfaces = 0u;    // to shade in compute
    uint shaded = 0u;      // their samples
    uint slots = 0u;       // which one of them each sample shows
    uint surfaceKinds = 0u;
    uint forward = 0u;     // samples that the forward pass shades
    uint main = 0u;        // a sample of the surface that covers most
    uint mainShaded = 0u;  // the same among those shaded in compute
    bool forwardMain = false;
    bool seam = false;
    if (inside)
    {
        uint2 id[4];
        for (uint s = 0u; s < 4u; s++)
        {
            id[s] = VisBuffer.Load(int2(pixel), int(s));
            if (IsForwardPixel(id[s])) id[s] = uint2(0u, 0u);
        }
        bool same = all(id[0] == id[1]) && all(id[0] == id[2]) && all(id[0] == id[3]);
        if (!LateCustomGeometry && same && id[0].x != 0u || IsSmoothTerrain(id, pixel))
        {
            kind = id[0].x >> 28u;
            shaded = 0xFu;
            surfaces = 1u;
        }
        else
        {
            float depth[4];
            for (uint s = 0u; s < 4u; s++) depth[s] = Depth.Load(int2(pixel), int(s));
            uint masks[4] = { 0u, 0u, 0u, 0u };
            uint seen = 0u;
            for (uint s = 0u; s < 4u; s++)
            {
                if ((seen & (1u << s)) != 0u) continue;
                uint mask = 1u << s;
                for (uint other = s + 1u; other < 4u; other++)
                    if (all(id[other] == id[s])) mask |= 1u << other;
                seen |= mask;
                if (id[s].x == 0u)
                {
                    // Custom geometry.
                    for (uint other = s; other < 4u; other++)
                        if ((mask & (1u << other)) != 0u && depth[other] > 0.0) forward |= 1u << other;
                    continue;
                }
                // Custom geometry's own ids come after the late prepass (DrawVisBuffer).
                if (LateCustomGeometry && id[s].x >> 28u <= VisGltfAlphaMask)
                {
                    uint hidden = HiddenSamples(id[s], pixel, mask, depth);
                    forward |= hidden;
                    mask &= ~hidden;
                    if (mask == 0u) continue;
                }
                for (uint other = s; other < 4u; other++)
                    if ((mask & (1u << other)) != 0u) slots |= surfaces << (other * 2u);
                masks[surfaces++] = mask;
                shaded |= mask;
                surfaceKinds += 1u << ((id[s].x >> 28u) * 4u);
            }

            // Most samples win, then the nearest one.
            float best = 0.0, bestShaded = 0.0;
            for (uint i = 0u; i <= surfaces; i++)
            {
                uint mask = i < surfaces ? masks[i] : forward;
                if (mask == 0u) continue;
                float nearest = 0.0;
                for (uint s = 0u; s < 4u; s++)
                    if ((mask & (1u << s)) != 0u) nearest = max(nearest, depth[s]);
                // Reversed-Z depth is at most 1.
                float score = float(countbits(mask)) * 2.0 + nearest;
                if (score > best)
                {
                    best = score;
                    main = firstbitlow(mask);
                    forwardMain = i == surfaces;
                }
                if (i < surfaces && score > bestShaded)
                {
                    bestShaded = score;
                    mainShaded = firstbitlow(mask);
                }
            }
            if (forwardMain) main = MainForwardSample(forward, depth);
            if (surfaces > 0u) kind = id[mainShaded].x >> 28u;
            seam = shaded == 0xFu && ((id[0].x ^ id[1].x) | (id[0].x ^ id[2].x) | (id[0].x ^ id[3].x)) == 0u;
        }
    }

    bool edge = surfaces > 1u || (surfaces == 1u && shaded != 0xFu);
    uint wanted = edge ? surfaces : 0u;
    uint total = WaveActiveSum(wanted);
    uint first = 0u;
    if (total > 0u)
    {
        if (WaveIsFirstLane()) InterlockedAdd(Counts[VisPoolCount], total, first);
        first = WaveReadLaneFirst(first) + WavePrefixSum(wanted);
    }
    // Without room, the pixel is shaded once, as its largest surface that compute shades. That shows on all its samples,
    // of which the forward pass and the sky draw over theirs.
    bool overflow = edge && first + surfaces > ClassifyPush.PoolSize;
    if (overflow)
    {
        edge = false;
        main = mainShaded;
        forwardMain = false;
    }

    if (inside)
    {
        PixelClasses[pixel] = main << 4u | (forwardMain || overflow ? VisClassSpecial : 0u) | (edge ? VisClassEdge | shaded : kind);
        if (edge) EdgeTable[pixel] = first << 8u | slots;
    }
    CountKinds(0u, !inside || edge || (kind == 0u && forward != 0u) ? 0u : 1u << (kind * 4u));
    CountKinds(VisEdgeCounts, edge ? surfaceKinds : 0u);
    Count(VisForwardFallback, kind == 0u && forward != 0u ? 1u : 0u);
    Count(VisEdgePixelCount, edge ? 1u : 0u);
    Count(VisOverflowCount, overflow ? 1u : 0u);
    Count(VisSeamCount, edge && seam ? 1u : 0u);

    if (edge) InterlockedOr(sHasEdge, 1u);
    GroupMemoryBarrierWithGroupSync();
    if (lane == 0u && sHasEdge != 0u)
    {
        uint at;
        InterlockedAdd(EdgeTiles[1], 1u, at);
        EdgeTiles[5u + at] = tile.x | tile.y << 16u;
    }
}
