// Generates one rest-pose (zero wind) tree archetype BLAS geometry in a single 64-lane workgroup:
// - Full mode (0-24 m): GI-tessellated stems (L0 trunk w/ root flare, L1 limbs, L2 >= MinTwigRadius)
//   + tight 8-vertex cutout twig cards with atlas UV and per-cluster tint/crown AO (area-matched
//   opaque cutouts when FlagOpaqueLeaves is set on hardware without VK_EXT_opacity_micromap).
//   StemSides, MinTwigRadius and LeafKeep follow the tree detail setting.
// - Coarse mode (24-120 m): low-poly trunk/limbs + 100% opaque crown cluster octahedrons (~200-300 tris).
// - Snag mode: trunk + stubby snag branches only (no foliage).
import tree_common;
import tree_twigs;
import forest_crown;
import r3d_rt_common;

[[vk::binding(0, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;
[[vk::binding(1, 0)]] StructuredBuffer<float2> TwigCutouts; // 6 tiles * 8 CCW local UVs
[[vk::binding(2, 0)]] RWStructuredBuffer<RtVertex> OutStemVerts;
[[vk::binding(3, 0)]] RWStructuredBuffer<uint> OutStemIndices;
[[vk::binding(4, 0)]] RWStructuredBuffer<RtVertex> OutLeafVerts;

struct TreeRtEmitPush
{
    uint  Species;
    uint  Seed;
    uint  Flags;         // bit 0 = IsSnag, bit 1 = CoarseProxy
    uint  MaxStemVerts;
    uint  MaxStemTris;
    uint  MaxLeafSlots;  // MaxLeafCards (Full: 8 verts/slot) or MaxCoarseClusters (Coarse: 6 verts/slot)
    float StandCoverage;
    float StemSides;     // scale on the sides of trunks and limbs, up to 1
    float MinTwigRadius; // Level 2 twigs thinner than this, in meters, carry no bark
    float LeafKeep;      // fraction of the leaf cards, up to 1; the rest grow to cover the same area
};
[[vk::push_constant]] ConstantBuffer<TreeRtEmitPush> Push;

static const uint FlagSnag         = 1u << 0u;
static const uint FlagCoarse       = 1u << 1u;
static const uint FlagOpaqueLeaves = 1u << 2u;
// Area-matched linear scale for 4-vertex opaque leaf diamond cutouts (~40% effective canopy opacity after 3D card overlap).
static const float OpaqueLeafCutoutScale = 0.72;
// Tightens coarse opaque octahedron crown clusters to preserve canopy sky openness at 24-120 m.
static const float CoarseCrownRadiusScale = 0.82;

static const uint MaxTrunkSegs = 12u;
static const uint MaxBranchSegs = 8u;
static const float RootFlareFraction = 0.10;
static const float RootFlareStrength = 0.75;
static const float TrunkDiameterVariation = 0.16;
static const float3 TrunkLean = float3(0.10, 0.16, 0.06);
static const float3 TrunkSweep = float3(0.13, 0.22, 0.07);
static const uint SnagBranches = 4u;
static const float SnagBranchScale = 0.32;
static const float TerminalClusterSpan = 0.18;
static const float TerminalTipRadiusFraction = 0.008;
static const float BroadleafCardCount = 0.80;
static const float SpruceCardCount = 0.68;
static const float3 ClusterTintVariation = float3(0.055, 0.042, 0.025);

struct L1BranchJob
{
    float3 Start;
    float  Length;
    float3 Dir;
    float  Radius;
    float3 Right;
    float  VOffset;
    uint   Seed;
    uint   Pad0;
    uint   Pad1;
    uint   Pad2;
};

groupshared L1BranchJob sL1[64];
groupshared uint   sL1Count;
groupshared float3 sCrownCenter;
groupshared float  sTrunkLen;
groupshared uint   sStemVertCnt;
groupshared uint   sStemTriCnt;
groupshared uint   sLeafSlotCnt;

float TrunkT(uint ring, uint segCount)
{
    return ring == 0u ? 0.0 : lerp(RootFlareFraction, 1.0, float(ring - 1u) / float(segCount - 1u));
}

float TrunkSegmentCoordinate(float t, uint segCount)
{
    return t < RootFlareFraction ? t / RootFlareFraction
        : 1.0 + (t - RootFlareFraction) * float(segCount - 1u) / (1.0 - RootFlareFraction);
}

float StemRadiusAt(float baseRadius, float taper, float t, bool terminal)
{
    float fraction = max(1.0 - taper * t, 0.05);
    if (terminal)
        fraction = lerp(fraction, TerminalTipRadiusFraction, smoothstep(0.0, 1.0, t));
    return baseRadius * fraction;
}

float Fullness(TreeSpeciesGpu sp, float trunkLen, uint level, float stemLen)
{
    float longest = trunkLen;
    for (uint l = 1u; l <= level; l++)
        longest *= (sp.Levels[l].Length + sp.Levels[l].LengthV);
    return clamp(stemLen / max(longest, 1e-4), 0.2, 1.0);
}

void EmitStemTube(
    float3 points[MaxTrunkSegs + 1u],
    float3 dirs[MaxTrunkSegs + 1u],
    float3 rights[MaxTrunkSegs + 1u],
    uint segCount,
    uint sides,
    float baseRadius,
    float taper,
    bool isTrunk,
    bool terminal,
    float vOffset,
    float stemLen,
    float barkSeed,
    uint spIdx)
{
    uint cols = sides + 1u;
    uint rows = segCount + 1u;
    uint vertCount = cols * rows;
    uint triCount = sides * segCount * 2u;

    uint vBase, tBase;
    InterlockedAdd(sStemVertCnt, vertCount, vBase);
    InterlockedAdd(sStemTriCnt, triCount, tBase);
    if (vBase >= Push.MaxStemVerts || vertCount > Push.MaxStemVerts - vBase
        || tBase >= Push.MaxStemTris || triCount > Push.MaxStemTris - tBase)
    {
        // Zero any claimed triangle index slots within [0, Push.MaxStemTris) to point at inactive deadVert (0),
        // because sStemTriCnt already advanced past them and the tail cleanup loop only starts at sStemTriCnt.
        if (tBase < Push.MaxStemTris)
        {
            uint fillCount = min(triCount, Push.MaxStemTris - tBase);
            for (uint k = 0u; k < fillCount; k++)
            {
                uint t = tBase + k;
                OutStemIndices[t * 3u + 0u] = 0u;
                OutStemIndices[t * 3u + 1u] = 0u;
                OutStemIndices[t * 3u + 2u] = 0u;
            }
        }
        return;
    }

    for (uint r = 0u; r <= segCount; r++)
    {
        float t = isTrunk ? TrunkT(r, segCount) : float(r) / float(segCount);
        float rSeg = isTrunk
            ? baseRadius * max(1.0 - taper * t, 0.05)
            : StemRadiusAt(baseRadius, taper, t, terminal);
        float3 tanDir = dirs[r];
        float3 rightDir = normalize(rights[r] - tanDir * dot(rights[r], tanDir));
        float3 upDir = cross(tanDir, rightDir);
        float vCoord = vOffset + t * stemLen;

        for (uint c = 0u; c <= sides; c++)
        {
            float uCoord = float(c) / float(sides);
            float angle = c == sides ? TwoPi : uCoord * TwoPi;
            float3 n = normalize(rightDir * cos(angle) + upDir * sin(angle));
            float rad = rSeg;
            if (isTrunk && r == 0u)
            {
                float lobes = 0.90 + 0.10 * cos(3.0 * angle + barkSeed * TwoPi);
                rad = rSeg * (1.0 + RootFlareStrength * lobes);
            }

            // Subtle bark variation; birch trunks carry dark fissured base bark up to ~1.5 m.
            float furrowWave = 0.93 + 0.07 * sin(angle * 4.0 + vCoord * 1.4 + barkSeed * TwoPi);
            float3 barkTint = float3(furrowWave, furrowWave, furrowWave);
            if (Species[spIdx].BarkVariant == 1u && isTrunk)
            {
                float ragged = 0.25 * sin(angle * 3.0 + barkSeed * TwoPi);
                float paperMask = smoothstep(0.55, 1.55, vCoord + ragged);
                barkTint *= lerp(float3(0.24, 0.23, 0.24), float3(1.0, 0.99, 0.97), paperMask);
            }
            else if (isTrunk && vCoord < 0.85)
            {
                // Subtle earthy root-collar darkening near soil contact.
                float collar = smoothstep(0.0, 0.85, vCoord);
                barkTint *= lerp(float3(0.72, 0.70, 0.65), float3(1.0, 1.0, 1.0), collar);
            }

            RtVertex v;
            v.Position = points[r] + n * rad;
            v.PackedOctNormal = PackRtOctNormal(n);
            v.PackedHalfUV = PackRtHalfUV(float2(uCoord, vCoord));
            v.PackedTintAo = PackRtTintAo(float4(saturate(barkTint), 1.0));
            OutStemVerts[vBase + r * cols + c] = v;
        }
    }

    uint outT = tBase;
    for (uint r = 0u; r < segCount; r++)
    {
        for (uint c = 0u; c < sides; c++)
        {
            uint a = vBase + r * cols + c;
            uint b = a + 1u;
            uint cIdx = a + cols;
            uint d = b + cols;

            OutStemIndices[outT * 3u + 0u] = a;
            OutStemIndices[outT * 3u + 1u] = b;
            OutStemIndices[outT * 3u + 2u] = d;
            outT++;

            OutStemIndices[outT * 3u + 0u] = a;
            OutStemIndices[outT * 3u + 1u] = d;
            OutStemIndices[outT * 3u + 2u] = cIdx;
            outT++;
        }
    }
}

void EmitLeafCard(
    float3 at,
    float3 leafDir,
    float3 side,
    float cardLen,
    float cardWid,
    float3 crownCenter,
    float3 crownGradient,
    float3 invCrownExtent,
    uint species,
    uint variation,
    float clusterTint,
    float stand)
{
    uint slot;
    InterlockedAdd(sLeafSlotCnt, 1u, slot);
    if (slot >= Push.MaxLeafSlots) return;

    float3 faceN = normalize(cross(side, leafDir));
    float3 crownOffset = at + leafDir * (cardLen * 0.5) - crownCenter;
    float3 radial = crownOffset * crownGradient;
    float radialLenSq = dot(radial, radial);
    float3 crownN = radialLenSq > 1e-8 ? radial * rsqrt(radialLenSq) : faceN;

    // Keep shading normal in faceN's hemisphere so CommittedTriangleFrontFace flipping is consistent.
    if (dot(crownN, faceN) < 0.0) crownN = -crownN;
    float3 leafN = normalize(lerp(faceN, crownN, 0.45));

    float3 crownCoord = crownOffset * invCrownExtent;
    float height = saturate(0.5 + 0.5 * crownCoord.y);
    float fringe = saturate(length(crownCoord));
    float skyVis = crownSkyVisibility(height, fringe, stand);

    float3 tintRgb = saturate(float3(0.92, 0.92, 0.92) + ClusterTintVariation * clusterTint);
    uint packedN = PackRtOctNormal(leafN);
    uint packedTint = PackRtTintAo(float4(tintRgb, skyVis));

    uint variant = min(species, 2u) * 2u + (variation & 1u);
    uint2 tile = uint2(variant & 3u, variant >> 2u);
    float2 tileBase = float2(tile * TwigTileSize);
    float2 tileSizeF = float2(TwigTileSize);
    float invAtlas = 1.0 / float(TwigAtlasSize);

    bool opaqueLeaves = (Push.Flags & FlagOpaqueLeaves) != 0u;
    if (opaqueLeaves)
    {
        // Emit 4-vertex (2-triangle) area-matched opaque diamond from the 4 octagon edge midpoints (3x fewer BLAS tris).
        float2 q0 = 0.5 * (TwigCutouts[variant * 8u + 0u] + TwigCutouts[variant * 8u + 1u]);
        float2 q1 = 0.5 * (TwigCutouts[variant * 8u + 2u] + TwigCutouts[variant * 8u + 3u]);
        float2 q2 = 0.5 * (TwigCutouts[variant * 8u + 4u] + TwigCutouts[variant * 8u + 5u]);
        float2 q3 = 0.5 * (TwigCutouts[variant * 8u + 6u] + TwigCutouts[variant * 8u + 7u]);
        float2 uvCenter = 0.25 * (q0 + q1 + q2 + q3);
        float2 quad[4] = { q0, q1, q2, q3 };

        uint vBase = slot * 4u;
        for (uint k = 0u; k < 4u; k++)
        {
            float2 localUv = lerp(uvCenter, quad[k], OpaqueLeafCutoutScale);
            float3 pos = at + leafDir * (localUv.y * cardLen) + side * ((localUv.x - 0.5) * cardWid);
            float2 texel = clamp(localUv * tileSizeF, float2(0.5), tileSizeF - 0.5);
            float2 atlasUv = (tileBase + texel) * invAtlas;

            RtVertex v;
            v.Position = pos;
            v.PackedOctNormal = packedN;
            v.PackedHalfUV = PackRtHalfUV(atlasUv);
            v.PackedTintAo = packedTint;
            OutLeafVerts[vBase + k] = v;
        }
        return;
    }

    uint vBase = slot * 8u;
    for (uint k = 0u; k < 8u; k++)
    {
        float2 localUv = TwigCutouts[variant * 8u + k];
        float3 pos = at + leafDir * (localUv.y * cardLen) + side * ((localUv.x - 0.5) * cardWid);
        float2 texel = clamp(localUv * tileSizeF, float2(0.5), tileSizeF - 0.5);
        float2 atlasUv = (tileBase + texel) * invAtlas;

        RtVertex v;
        v.Position = pos;
        v.PackedOctNormal = packedN;
        v.PackedHalfUV = PackRtHalfUV(atlasUv);
        v.PackedTintAo = packedTint;
        OutLeafVerts[vBase + k] = v;
    }
}

void EmitCoarseCrownCluster(
    float3 center,
    float3 radii,
    float3 crownCenter,
    float3 crownGradient,
    float3 invCrownExtent,
    uint species,
    float clusterTint,
    float stand)
{
    uint slot;
    InterlockedAdd(sLeafSlotCnt, 1u, slot);
    if (slot >= Push.MaxLeafSlots) return;

    float3 crownOffset = center - crownCenter;
    float3 radial = crownOffset * crownGradient;
    float radialLenSq = dot(radial, radial);
    float3 crownN = radialLenSq > 1e-8 ? radial * rsqrt(radialLenSq) : float3(0.0, 1.0, 0.0);

    float3 crownCoord = crownOffset * invCrownExtent;
    float height = saturate(0.5 + 0.5 * crownCoord.y);
    float fringe = saturate(length(crownCoord));
    float skyVis = crownSkyVisibility(height, fringe, stand);

    float3 tintRgb = saturate(float3(0.92, 0.92, 0.92) + ClusterTintVariation * clusterTint);
    uint packedTint = PackRtTintAo(float4(tintRgb, skyVis));

    uint variant = min(species, 2u) * 2u;
    uint2 tile = uint2(variant & 3u, variant >> 2u);
    float2 centerUv = (float2(tile * TwigTileSize) + float2(TwigTileSize) * 0.5) / float(TwigAtlasSize);
    uint packedUv = PackRtHalfUV(centerUv);

    static const float3 OctDirs[6] = {
        float3( 0.0,  1.0,  0.0),
        float3( 1.0,  0.0,  0.0),
        float3( 0.0,  0.0, -1.0),
        float3(-1.0,  0.0,  0.0),
        float3( 0.0,  0.0,  1.0),
        float3( 0.0, -1.0,  0.0)
    };

    uint vBase = slot * 6u;
    for (uint k = 0u; k < 6u; k++)
    {
        float3 d = OctDirs[k];
        float3 n = normalize(lerp(d, crownN, 0.45));
        RtVertex v;
        v.Position = center + d * radii;
        v.PackedOctNormal = PackRtOctNormal(n);
        v.PackedHalfUV = packedUv;
        v.PackedTintAo = packedTint;
        OutLeafVerts[vBase + k] = v;
    }
}

void EmitTerminalLeaves(
    float3 points[MaxTrunkSegs + 1u],
    float3 dirs[MaxTrunkSegs + 1u],
    float3 rights[MaxTrunkSegs + 1u],
    uint segCount,
    float stemLen,
    float trunkLen,
    uint level,
    uint stemSeed,
    uint spIdx,
    TreeSpeciesGpu sp,
    float stand,
    float3 crownCenter,
    float3 crownGradient,
    float3 invCrownExtent)
{
    bool spruce = spIdx == 2u;
    float fullness = Fullness(sp, trunkLen, level, stemLen);
    uint clusterCount = spruce ? 3u : 2u;
    uint fullCount = max(clusterCount, uint(round(float(sp.Leaves) * fullness * (spruce ? SpruceCardCount : BroadleafCardCount))));
    uint count = max(clusterCount, uint(round(float(fullCount) * Push.LeafKeep)));

    uint rng = HashU32(stemSeed ^ (level * 0x9E3779B1u) ^ 0x4CF5AD43u);
    float turn = NextFloat(rng) * TwoPi;
    float firstCluster = spruce ? 0.33 : 0.52;
    float2 cardSize = TwigCardSize(sp, spruce) * clamp(trunkLen / max(sp.Height, 1.0), 0.65, 1.45)
        * sqrt(float(fullCount) / float(count));
    float clusterTint = float(HashU32(stemSeed ^ 0x85EBCA6Bu) & 1023u) * (2.0 / 1023.0) - 1.0;

    for (uint l = 0u; l < count; l++)
    {
        turn += GoldenAngleRad;
        float downAngle = (45.0 + Vary(rng, 25.0)) * (Pi / 180.0);
        float roll = Vary(rng, Pi * 0.5);
        float sizeJitter = 1.0 + Vary(rng, 0.22);

        uint cluster = l % clusterCount;
        uint cardsInCluster = (count + clusterCount - 1u - cluster) / clusterCount;
        float withinCluster = (float(l / clusterCount) + 0.5) / float(cardsInCluster) - 0.5;
        float clusterCenter = lerp(firstCluster, 0.86, float(cluster) / float(clusterCount - 1u));
        float t = saturate(clusterCenter + TerminalClusterSpan * withinCluster);
        float f = t * float(segCount);
        uint idx = min(uint(f), segCount - 1u);
        float fracSeg = f - float(idx);
        float3 at = lerp(points[idx], points[idx + 1u], fracSeg);
        float3 pDir = normalize(lerp(dirs[idx], dirs[idx + 1u], fracSeg));
        float3 pRight = normalize(lerp(rights[idx], rights[idx + 1u], fracSeg));
        pRight = normalize(pRight - pDir * dot(pRight, pDir));

        float3 axis = RotateAroundAxis(pRight, pDir, turn);
        float3 leafDir = normalize(RotateAroundAxis(pDir, axis, downAngle));
        float3 side = normalize(RotateAroundAxis(axis, leafDir, roll));

        uint variation = HashU32(stemSeed ^ (l * 0x9E3779B1u + 0xB5297A4Du)) & 63u;
        EmitLeafCard(
            at, leafDir, side,
            cardSize.x * sizeJitter, cardSize.y * sizeJitter,
            crownCenter, crownGradient, invCrownExtent,
            spIdx, variation, clusterTint, stand);
    }
}

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    uint spIdx = min(Push.Species, 2u);
    bool isSnag = (Push.Flags & FlagSnag) != 0u;
    bool isCoarse = (Push.Flags & FlagCoarse) != 0u;
    TreeSpeciesGpu sp = Species[spIdx];
    float stand = saturate(Push.StandCoverage);
    float edge = edgeCrownWeight(spIdx, stand);
    float spread = edgeCrownSpread(spIdx, edge);

    if (lane == 0u)
    {
        sStemVertCnt = 1u;
        sStemTriCnt = 0u;
        sLeafSlotCnt = 0u;
        sL1Count = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    if (lane == 0u)
    {
        // Reserve vertex 0 as a quiet-NaN vertex so unused stem triangles are VK_KHR_acceleration_structure inactive.
        RtVertex deadVert;
        deadVert.PosX = asfloat(0x7FC00000u);
        deadVert.PosY = 0.0;
        deadVert.PosZ = 0.0;
        deadVert.PackedOctNormal = 0u;
        deadVert.PackedHalfUV = 0u;
        deadVert.PackedTintAo = 0u;
        if (Push.MaxStemVerts > 0u) OutStemVerts[0] = deadVert;

        // Grow Level 0 trunk in rest pose (zero wind, Yaw = 0, Scale = 1, Position = 0).
        uint rng = HashU32(Push.Seed ^ 0xA511E9B3u);
        uint formRng = HashU32(Push.Seed ^ 0x68E31DA4u);
        float trunkLen = sp.Height + Vary(rng, sp.HeightV);
        float trunkRadius = trunkLen * sp.Ratio * (1.0 + Vary(formRng, TrunkDiameterVariation));
        float lean = TrunkLean[spIdx] * lerp(0.25, 1.0, NextFloat(formRng));
        float sweep = TrunkSweep[spIdx] * Vary(formRng, 1.0);
        float crownBase = sp.BaseSize - edgeCrownLowering(spIdx, edge);
        float barkSeed = float(HashU32(Push.Seed ^ 0x1B873593u) & 0xFFFFu) * (1.0 / 65536.0);

        StemLevelGpu stem = sp.Levels[0];
        uint segCount = clamp(stem.Segments, 2u, MaxTrunkSegs);
        uint trunkSides = isCoarse ? 4u : max(6u, uint(round(float(clamp(stem.Sides, 6u, 8u)) * Push.StemSides)));

        float3 points[MaxTrunkSegs + 1u];
        float3 dirs[MaxTrunkSegs + 1u];
        float3 rights[MaxTrunkSegs + 1u];

        float3 pos = float3(0.0, 0.0, 0.0);
        float3 right = float3(1.0, 0.0, 0.0); // Yaw = 0
        float3 dir = normalize(float3(0.0, 1.0, 0.0) + right * lean);
        right = normalize(right - dir * dot(right, dir));

        for (uint s = 0u; s <= segCount; s++)
        {
            points[s] = pos;
            dirs[s] = dir;
            rights[s] = right;
            if (s == segCount) break;

            float t = TrunkT(s, segCount);
            float nextT = TrunkT(s + 1u, segCount);
            float step = nextT - t;
            float3 side = RotateAroundAxis(right, dir, NextFloat(rng) * TwoPi);
            float curve = (stem.Curve + sweep * (1.0 - t - nextT) * 4.0) * step;
            float3 nextDir = RotateAroundAxis(dir, right, curve);
            nextDir = RotateAroundAxis(nextDir, side, Vary(rng, stem.CurveV) * step);
            pos += normalize(dir + nextDir) * (trunkLen * step);
            dir = normalize(nextDir);
            right = normalize(right - dir * dot(right, dir));
        }

        EmitStemTube(points, dirs, rights, segCount, trunkSides, trunkRadius, stem.Taper,
            true, false, 0.0, trunkLen, barkSeed, spIdx);

        sTrunkLen = trunkLen;
        float crownF = TrunkSegmentCoordinate(0.5 + 0.5 * crownBase, segCount);
        uint crownIdx = min(uint(crownF), segCount - 1u);
        sCrownCenter = lerp(points[crownIdx], points[crownIdx + 1u], crownF - float(crownIdx));

        if (sp.LevelCount > 1u)
        {
            StemLevelGpu child = sp.Levels[1];
            uint count = isSnag ? min(child.Branches, SnagBranches) : min(child.Branches, 64u);
            float turn = NextFloat(rng) * TwoPi;

            for (uint c = 0u; c < count; c++)
            {
                float u = clamp((float(c) + 0.5 + Vary(rng, 0.3)) / max(float(count), 1.0), 0.0, 1.0);
                float t = crownBase + (1.0 - crownBase) * u;
                float f = TrunkSegmentCoordinate(t, segCount);
                uint idx = min(uint(f), segCount - 1u);
                float fracSeg = f - float(idx);
                float3 at, pDir;
                EvalHermite(points[idx], dirs[idx], points[idx + 1u], dirs[idx + 1u], fracSeg, at, pDir);
                float3 pRight = normalize(lerp(rights[idx], rights[idx + 1u], fracSeg));
                pRight = normalize(pRight - pDir * dot(pRight, pDir));

                turn += child.Rotate + Vary(rng, child.RotateV);
                float3 axis = RotateAroundAxis(pRight, pDir, turn);
                float lowerCrown = 1.0 - smoothstep(0.22, 0.84, u);
                float down = child.DownAngle + Vary(rng, child.DownAngleV) + 0.24 * edge * lowerCrown;
                float3 childDir = normalize(RotateAroundAxis(pDir, axis, down));

                float shapeRatio = ShapeRatio(sp.Shape, (1.0 - t) / max(1.0 - crownBase, 1e-4));
                float childLen = trunkLen * (child.Length + Vary(rng, child.LengthV)) * shapeRatio;
                childLen *= 1.0 + spread * (0.26 + 0.74 * lowerCrown);
                if (isSnag) childLen *= SnagBranchScale;
                float parentR = trunkRadius * (1.0 - stem.Taper * t);
                float childR = min(trunkRadius * pow(max(childLen / max(trunkLen, 1e-4), 1e-4), sp.RatioPower), parentR);
                uint childSeed = HashU32(Push.Seed ^ (c * 2654435761u + 0x3C6EF372u));

                L1BranchJob job;
                job.Start = at;
                job.Length = childLen;
                job.Dir = childDir;
                job.Radius = childR;
                job.Right = axis;
                job.VOffset = t * trunkLen;
                job.Seed = childSeed;
                job.Pad0 = 0u;
                job.Pad1 = 0u;
                job.Pad2 = 0u;
                sL1[c] = job;
            }
            sL1Count = count;
        }
    }

    GroupMemoryBarrierWithGroupSync();

    // Grow Level 1 branches in parallel (one lane per L1 branch).
    if (lane < sL1Count)
    {
        L1BranchJob job = sL1[lane];
        StemLevelGpu stem1 = sp.Levels[1];
        bool l1Terminal = sp.LevelCount <= 2u;
        uint segCount1 = clamp(stem1.Segments, 1u, MaxBranchSegs);
        float segLen1 = job.Length / float(segCount1);
        float curveStep1 = stem1.Curve / float(segCount1);

        uint rng1 = HashU32(job.Seed ^ 0x9E3779B1u);
        float3 points1[MaxTrunkSegs + 1u];
        float3 dirs1[MaxTrunkSegs + 1u];
        float3 rights1[MaxTrunkSegs + 1u];

        float3 pos = job.Start;
        float3 dir = normalize(job.Dir);
        float3 right = normalize(job.Right - dir * dot(job.Right, dir));

        for (uint s = 0u; s <= segCount1; s++)
        {
            points1[s] = pos;
            dirs1[s] = dir;
            rights1[s] = right;
            if (s == segCount1) break;

            pos += dir * segLen1;
            float3 side = RotateAroundAxis(right, dir, NextFloat(rng1) * TwoPi);
            dir = RotateAroundAxis(dir, right, curveStep1);
            dir = RotateAroundAxis(dir, side, Vary(rng1, stem1.CurveV) / float(segCount1));
            dir = normalize(dir);
            right = normalize(right - dir * dot(right, dir));
        }

        // Emit Level 1 bark tube.
        uint coarseStride = spIdx == 2u ? 4u : 2u;
        bool emitL1Stem = !isCoarse || ((lane % coarseStride) == 0u);
        if (emitL1Stem)
        {
            uint sides1 = isCoarse ? 3u : max(3u, uint(round(float(clamp(stem1.Sides, 4u, 5u)) * Push.StemSides)));
            EmitStemTube(points1, dirs1, rights1, segCount1, sides1, job.Radius, stem1.Taper,
                false, l1Terminal, job.VOffset, job.Length, 0.0, spIdx);
        }

        if (!isSnag)
        {
            float trunkLen = sTrunkLen;
            float3 crownCenter = sCrownCenter;
            float crownAspect = spIdx == 0u ? 0.80 : (spIdx == 1u ? 1.50 : 1.75);
            float3 crownGradient = float3(1.0, rcp(crownAspect * crownAspect), 1.0);
            float crownHalfHeight = max(trunkLen * (1.0 - sp.BaseSize + edgeCrownLowering(spIdx, edge)) * 0.5, 0.01);
            float crownRadius = trunkLen * (spIdx == 0u ? 0.37 : (spIdx == 1u ? 0.28 : 0.24));
            crownRadius *= 1.0 + spread;
            float3 invCrownExtent = rcp(max(float3(crownRadius, crownHalfHeight, crownRadius), 0.01));

            if (isCoarse)
            {
                // Opaque alpha-trimmed crown cluster hull (~16-28 octahedrons = 128-224 tris, 100% opaque).
                bool emitCluster = spIdx != 2u || ((lane & 1u) == 0u);
                if (emitCluster)
                {
                    float3 tipPos = points1[segCount1];
                    float3 midPos = lerp(points1[segCount1 / 2u], tipPos, 0.62);
                    float baseR = max(job.Length * (spIdx == 2u ? 0.52 : 0.44) * CoarseCrownRadiusScale, 0.48);
                    float3 radii = spIdx == 2u
                        ? float3(baseR, baseR * 0.58, baseR)
                        : float3(baseR, baseR * 0.78, baseR);
                    float clusterTint = float(HashU32(job.Seed ^ 0x85EBCA6Bu) & 1023u) * (2.0 / 1023.0) - 1.0;
                    EmitCoarseCrownCluster(midPos, radii, crownCenter, crownGradient, invCrownExtent, spIdx, clusterTint, stand);
                }
            }
            else if (l1Terminal)
            {
                // Spruce: Level 1 is terminal, emit tight cutout twig cards directly.
                EmitTerminalLeaves(points1, dirs1, rights1, segCount1, job.Length, trunkLen,
                    1u, job.Seed, spIdx, sp, stand, crownCenter, crownGradient, invCrownExtent);
            }
            else
            {
                // Broadleaf (Oak / Birch): grow Level 2 child twigs in rest pose.
                StemLevelGpu stem2 = sp.Levels[2];
                float fullness1 = Fullness(sp, trunkLen, 1u, job.Length);
                uint count2 = uint(round(float(stem2.Branches) * fullness1));
                uint segCount2 = clamp(stem2.Segments, 1u, MaxBranchSegs);
                float curveStep2 = stem2.Curve / float(segCount2);
                float turn2 = NextFloat(rng1) * TwoPi;

                for (uint c = 0u; c < count2; c++)
                {
                    float u = clamp((float(c) + 0.5 + Vary(rng1, 0.3)) / max(float(count2), 1.0), 0.0, 1.0);
                    float t = 0.15 + 0.85 * u;
                    float f = t * float(segCount1);
                    uint idx = min(uint(f), segCount1 - 1u);
                    float fracSeg = f - float(idx);
                    float3 at = lerp(points1[idx], points1[idx + 1u], fracSeg);
                    float3 pDir = normalize(lerp(dirs1[idx], dirs1[idx + 1u], fracSeg));
                    float3 pRight = normalize(lerp(rights1[idx], rights1[idx + 1u], fracSeg));
                    pRight = normalize(pRight - pDir * dot(pRight, pDir));

                    turn2 += stem2.Rotate + Vary(rng1, stem2.RotateV);
                    float3 axis = RotateAroundAxis(pRight, pDir, turn2);
                    float down = stem2.DownAngle + Vary(rng1, stem2.DownAngleV);
                    float3 childDir = normalize(RotateAroundAxis(pDir, axis, down));

                    float childLen = (stem2.Length + Vary(rng1, stem2.LengthV)) * job.Length * (1.0 - 0.6 * t);
                    float parentR = job.Radius * (1.0 - stem1.Taper * t);
                    float childR = min(job.Radius * pow(max(childLen / max(job.Length, 1e-4), 1e-4), sp.RatioPower), parentR);
                    uint childSeed = HashU32(job.Seed ^ (c * 2654435761u + 0x7F4A7C15u));

                    uint rng2 = HashU32(childSeed ^ (2u * 0x9E3779B1u));
                    float segLen2 = childLen / float(segCount2);
                    float3 points2[MaxTrunkSegs + 1u];
                    float3 dirs2[MaxTrunkSegs + 1u];
                    float3 rights2[MaxTrunkSegs + 1u];

                    float3 p2 = at;
                    float3 d2 = childDir;
                    float3 r2 = normalize(axis - d2 * dot(axis, d2));

                    for (uint s = 0u; s <= segCount2; s++)
                    {
                        points2[s] = p2;
                        dirs2[s] = d2;
                        rights2[s] = r2;
                        if (s == segCount2) break;

                        p2 += d2 * segLen2;
                        float3 side2 = RotateAroundAxis(r2, d2, NextFloat(rng2) * TwoPi);
                        d2 = RotateAroundAxis(d2, r2, curveStep2);
                        d2 = RotateAroundAxis(d2, side2, Vary(rng2, stem2.CurveV) / float(segCount2));
                        d2 = normalize(d2 + float3(0.0, sp.AttractionUp / float(segCount2), 0.0));
                        r2 = normalize(r2 - d2 * dot(r2, d2));
                    }

                    // Skip thin Level 2 terminal twigs: at 1.5 cm that saves ~65% of the stem triangles.
                    if (childR >= Push.MinTwigRadius)
                    {
                        EmitStemTube(points2, dirs2, rights2, segCount2, 3u, childR, stem2.Taper,
                            false, true, job.VOffset + t * job.Length, childLen, 0.0, spIdx);
                    }

                    EmitTerminalLeaves(points2, dirs2, rights2, segCount2, childLen, trunkLen,
                        2u, childSeed, spIdx, sp, stand, crownCenter, crownGradient, invCrownExtent);
                }
            }
        }
    }

    GroupMemoryBarrierWithGroupSync();

    // Mark all unused stem triangles and unused leaf vertices inactive (quiet NaN X per VK_KHR_acceleration_structure).
    uint usedStemTris = min(sStemTriCnt, Push.MaxStemTris);
    for (uint t = usedStemTris + lane; t < Push.MaxStemTris; t += 64u)
    {
        OutStemIndices[t * 3u + 0u] = 0u;
        OutStemIndices[t * 3u + 1u] = 0u;
        OutStemIndices[t * 3u + 2u] = 0u;
    }

    if (!isSnag && Push.MaxLeafSlots > 0u)
    {
        bool opaqueLeaves = (Push.Flags & FlagOpaqueLeaves) != 0u;
        uint vertsPerSlot = isCoarse ? 6u : (opaqueLeaves ? 4u : 8u);
        uint usedLeafVerts = min(sLeafSlotCnt, Push.MaxLeafSlots) * vertsPerSlot;
        uint totalLeafVerts = Push.MaxLeafSlots * vertsPerSlot;
        float qnan = asfloat(0x7FC00000u);
        for (uint v = usedLeafVerts + lane; v < totalLeafVerts; v += 64u)
        {
            RtVertex dead;
            dead.PosX = qnan;
            dead.PosY = 0.0;
            dead.PosZ = 0.0;
            dead.PackedOctNormal = 0u;
            dead.PackedHalfUV = 0u;
            dead.PackedTintAo = 0u;
            OutLeafVerts[v] = dead;
        }
    }
}
