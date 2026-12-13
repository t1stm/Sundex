// Level 1 and Level 2 GPU stem generator: grows rest-pose branches/twigs, emits visible bark segments
// (culled when sub-pixel), and either spawns the next stem level or emits continuously-thinned leaves.
import tree_common;
import forest_crown;
import foliage_features;
import seasons;

[[vk::binding(1, 0)]] ConstantBuffer<TreeGenUniforms> Gen;
[[vk::binding(2, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;
[[vk::binding(3, 0)]] StructuredBuffer<StemRecord> InStems;
[[vk::binding(4, 0)]] RWStructuredBuffer<StemRecord> OutStems;
[[vk::binding(5, 0)]] RWStructuredBuffer<StemSegmentRecord> Segments;
[[vk::binding(6, 0)]] RWStructuredBuffer<LeafRecord> Leaves;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> Counters;

struct LevelPush
{
    uint Level;
};
[[vk::push_constant]] ConstantBuffer<LevelPush> Push;

static const uint MaxSegs = 8u;
static const float TerminalClusterSpan = 0.18; // Fraction of the terminal stem length per cluster.
static const float TerminalTipRadiusFraction = 0.008;
static const float BroadleafCardCount = 0.80;
static const float SpruceCardCount = 0.68;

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

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint level = Push.Level;
    uint inCount = level == 1u ? min(Counters[CntLevel1], Gen.Caps.y) : min(Counters[CntLevel2], Gen.Caps.z);
    uint stemIdx = tid.x;
    if (stemIdx >= inCount) return;

    StemRecord rec = InStems[stemIdx];
    uint spIdx = UnpackSpecies(rec.Meta);
    uint visMask = UnpackVisMask(rec.Meta);
    TreeSpeciesGpu sp = Species[spIdx];
    StemLevelGpu stem = sp.Levels[level];
    bool terminal = level + 1u >= sp.LevelCount;
    float season = GenSeason(Gen);
    float snowW = seasonSnowWeight(season);

    uint rng = HashU32(rec.Seed ^ (level * 0x9E3779B1u));
    uint segCount = min(stem.Segments, MaxSegs);
    float segLen = rec.Length / float(segCount);
    float curveStep = stem.Curve / float(segCount);

    float3 points[MaxSegs + 1u];
    float3 dirs[MaxSegs + 1u];
    float3 rights[MaxSegs + 1u];

    float3 pos = rec.Start;
    float3 dir = UnpackOct(rec.PackedDir);
    float3 right = UnpackOct(rec.PackedRight);
    right = normalize(right - dir * dot(right, dir));

    for (uint s = 0u; s <= segCount; s++)
    {
        points[s] = pos;
        dirs[s] = dir;
        rights[s] = right;
        if (s == segCount) break;

        pos += dir * segLen;

        float3 side = RotateAroundAxis(right, dir, NextFloat(rng) * TwoPi);
        dir = RotateAroundAxis(dir, right, curveStep);
        dir = RotateAroundAxis(dir, side, Vary(rng, stem.CurveV) / float(segCount));
        if (level >= 2u)
            dir = normalize(dir + float3(0.0, sp.AttractionUp / float(segCount), 0.0));
        if (snowW > 0.001)
        {
            // Winter snow load bends both Level 1 (including Spruce boughs) and Level 2 branches downward.
            float speciesLoad = spIdx == 2u ? 0.52 : (spIdx == 1u ? 0.26 : 0.18);
            float droop = snowW * speciesLoad * (level == 1u ? 0.72 : 1.0) / float(segCount);
            float horiz = sqrt(saturate(1.0 - dir.y * dir.y));
            dir = normalize(dir - float3(0.0, droop * (0.45 + 0.55 * horiz), 0.0));
        }
        dir = normalize(dir);
        right = normalize(right - dir * dot(right, dir));
    }

    // Emit bark segments only when thick enough to register on screen (Section 3.2 thin-stem culling).
    float minBarkPx = Gen.LodParams.x;
    float basePx = ProjectRadiusPx(rec.Start, rec.Radius, Gen.CameraPosNear.xyz, Gen.ScreenProj);
    if (basePx >= minBarkPx)
    {
        float barkSeed = float(HashU32(rec.Seed ^ 0x6C8E9CF5u) & 0xFFFFu) * (1.0 / 65536.0);
        float segStand = float(UnpackExtra(rec.Meta)) * (1.0 / 255.0);
        uint segExtra = PackSegmentExtra(stem.Sides, segStand);
        uint segSnag = rec.Meta & SnagBit;
        for (uint s = 0u; s < segCount; s++)
        {
            float t0 = float(s) / float(segCount);
            float t1 = float(s + 1u) / float(segCount);
            float r0 = StemRadiusAt(rec.Radius, stem.Taper, t0, terminal);
            float r1 = StemRadiusAt(rec.Radius, stem.Taper, t1, terminal);
            float3 mid = 0.5 * (points[s] + points[s + 1u]);
            if (ProjectRadiusPx(mid, max(r0, r1), Gen.CameraPosNear.xyz, Gen.ScreenProj) < minBarkPx)
                continue;

            uint slot;
            InterlockedAdd(Counters[CntSegments], 1u, slot);
            if (slot < Gen.Caps.w)
            {
                StemSegmentRecord seg;
                seg.P0 = points[s];
                seg.R0 = r0;
                seg.P1 = points[s + 1u];
                seg.R1 = r1;
                seg.PackedT0 = PackOct(dirs[s]);
                seg.PackedT1 = PackOct(dirs[s + 1u]);
                seg.PackedRight0 = PackOct(rights[s]);
                seg.PackedRight1 = PackOct(rights[s + 1u]);
                seg.V0 = rec.VOffset + t0 * rec.Length;
                seg.V1 = rec.VOffset + t1 * rec.Length;
                seg.Meta = PackMeta(spIdx, visMask, level, segExtra, UnpackTreeCoverage(rec.Meta)) | segSnag;
                seg.SeedHash = barkSeed;
                Segments[slot] = seg;
            }
            else
            {
                InterlockedOr(Counters[CntOverflow], 4u);
            }
        }
    }

    if ((rec.Meta & SnagBit) != 0u) return;
    float fullness = Fullness(sp, rec.TrunkLength, level, rec.Length);
    float maturity = saturate((rec.TrunkLength / max(sp.Height, 1.0) - 0.35) / 0.85);

    if (!terminal)
    {
        // Spawn Level 2 child twigs.
        StemLevelGpu child = sp.Levels[level + 1u];
        uint count = max(1u, uint(round(float(child.Branches) * fullness * lerp(0.68, 1.05, maturity))));
        float turn = NextFloat(rng) * TwoPi;
        for (uint c = 0u; c < count; c++)
        {
            float u = clamp((float(c) + 0.5 + Vary(rng, 0.3)) / max(float(count), 1.0), 0.0, 1.0);
            float t = 0.15 + 0.85 * u;
            float f = t * float(segCount);
            uint idx = min(uint(f), segCount - 1u);
            float fracSeg = f - float(idx);
            float3 at = lerp(points[idx], points[idx + 1u], fracSeg);
            float3 pDir = normalize(lerp(dirs[idx], dirs[idx + 1u], fracSeg));
            float3 pRight = normalize(lerp(rights[idx], rights[idx + 1u], fracSeg));
            pRight = normalize(pRight - pDir * dot(pRight, pDir));

            turn += child.Rotate + Vary(rng, child.RotateV);
            float3 axis = RotateAroundAxis(pRight, pDir, turn);
            float down = child.DownAngle + Vary(rng, child.DownAngleV);
            float3 childDir = normalize(RotateAroundAxis(pDir, axis, down));

            float childLen = (child.Length + Vary(rng, child.LengthV)) * rec.Length * (1.0 - 0.6 * t);
            float parentR = rec.Radius * (1.0 - stem.Taper * t);
            float childR = min(rec.Radius * pow(max(childLen / max(rec.Length, 1e-4), 1e-4), sp.RatioPower), parentR);
            uint childSeed = HashU32(rec.Seed ^ (c * 2654435761u + 0x7F4A7C15u));

            uint slot;
            InterlockedAdd(Counters[CntLevel2], 1u, slot);
            if (slot < Gen.Caps.z)
            {
                StemRecord outRec;
                outRec.Start = at;
                outRec.Length = childLen;
                outRec.CrownCenter = rec.CrownCenter;
                outRec.Radius = childR;
                outRec.PackedDir = PackOct(childDir);
                outRec.PackedRight = PackOct(axis);
                outRec.TrunkLength = rec.TrunkLength;
                outRec.Seed = childSeed;
                outRec.Meta = PackMeta(spIdx, visMask, level + 1u, UnpackExtra(rec.Meta), UnpackTreeCoverage(rec.Meta));
                outRec.CamDist = rec.CamDist;
                outRec.VOffset = rec.VOffset + t * rec.Length;
                outRec.WindPhase = rec.WindPhase + float(c) * 0.61;
                OutStems[slot] = outRec;
            }
            else
            {
                InterlockedOr(Counters[CntOverflow], 2u);
            }
        }
    }
    else
    {
        // Each card starts on the terminal stem and carries its own fine twig and blades.
        bool spruce = spIdx == 2u;
        float treeJitter = seasonTreePhase(rec.CrownCenter);
        float effSeason = seasonEffective(season, sp.SeasonOffset, treeJitter);
        if (!spruce && seasonLeafScale(effSeason, spIdx, -1.0) <= 0.001 && seasonLeafScale(effSeason, spIdx, 1.0) <= 0.001)
            return;

        uint clusterCount = spruce ? 3u : 2u;
        uint count = max(clusterCount, uint(round(float(sp.Leaves) * fullness * lerp(0.76, 1.04, maturity)
            * (spruce ? SpruceCardCount : BroadleafCardCount))));
        float turn = NextFloat(rng) * TwoPi;
        float firstCluster = spruce ? 0.33 : 0.52;
        float2 cardSize = TwigCardSize(sp, spruce) * clamp(rec.TrunkLength / max(sp.Height, 1.0), 0.65, 1.45);
        bool ellipsoid = (Gen.Caps2.y & EllipsoidCrownNormals) != 0u;
        float crownAspect = spIdx == 0u ? 0.80 : (spIdx == 1u ? 1.50 : 1.75);
        float3 crownGradient = float3(1.0, rcp(crownAspect * crownAspect), 1.0);
        float stand = float(UnpackExtra(rec.Meta)) * (1.0 / 255.0);
        float edge = edgeCrownWeight(spIdx, stand);
        float crownHalfHeight = max(rec.TrunkLength * (1.0 - sp.BaseSize + edgeCrownLowering(spIdx, edge)) * 0.5, 0.01);
        float crownRadius = rec.TrunkLength * (spIdx == 0u ? 0.37 : (spIdx == 1u ? 0.28 : 0.24));
        crownRadius *= 1.0 + edgeCrownSpread(spIdx, edge);
        float3 invCrownExtent = rcp(max(float3(crownRadius, crownHalfHeight, crownRadius), 0.01));
        uint clusterTint5 = HashU32(rec.Seed ^ 0x85EBCA6Bu) & 31u;
        uint treePhase5 = uint(round(saturate(treeJitter * 0.5 + 0.5) * 31.0)) & 31u;
        uint colorMeta = (clusterTint5 << 22u) | (treePhase5 << 27u);

        for (uint l = 0u; l < count; l++)
        {
            turn += GoldenAngleRad;
            float downAngle = (45.0 + Vary(rng, 25.0)) * (Pi / 180.0);
            float roll = Vary(rng, Pi * 0.5);
            float sizeJitter = 1.0 + Vary(rng, 0.22);
            float lodScale = ContinuousLeafScale(rec.CamDist, l, rec.Seed, Gen.LodParams);
            if (lodScale <= 0.001) continue;

            uint variation = HashU32(rec.Seed ^ (l * 0x9E3779B1u + 0xB5297A4Du)) & 63u;
            float cardOffset = float(variation) * (2.0 / 63.0) - 1.0;
            float seasonalScale = seasonLeafScale(effSeason, spIdx, cardOffset);
            if (seasonalScale <= 0.01) continue;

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

            float3 faceN = normalize(cross(leafDir, side));
            float3 crownOffset = at + leafDir * (cardSize.x * sizeJitter * seasonalScale * 0.5) - rec.CrownCenter;
            float3 radial = ellipsoid ? crownOffset * crownGradient : crownOffset;
            float radialLengthSq = dot(radial, radial);
            float3 outward = radialLengthSq > 1e-8 ? radial * rsqrt(radialLengthSq) : faceN;

            float3 crownCoord = crownOffset * invCrownExtent;
            float height = saturate(0.5 + 0.5 * crownCoord.y);
            float fringe = saturate(length(crownCoord));
            uint exposure = uint(round(crownSkyVisibility(height, fringe, stand) * 63.0));

            uint slot;
            InterlockedAdd(Counters[CntLeaves], 1u, slot);
            if (slot < Gen.Caps2.x)
            {
                LeafRecord leaf;
                leaf.Pos = at;
                leaf.PackedSize = PackSize(cardSize.x * sizeJitter * lodScale * seasonalScale,
                    cardSize.y * sizeJitter * lodScale * seasonalScale, rec.VOffset + t * rec.Length);
                leaf.PackedDir = PackOct(leafDir);
                leaf.PackedSide = PackOct(side);
                leaf.PackedCrownNormal = PackLeafCrown(outward, rec.Meta);
                leaf.Meta = (spIdx & 3u) | (exposure << 2u) | ((visMask & 0xFFu) << 8u)
                    | (variation << 16u) | colorMeta;
                Leaves[slot] = leaf;
            }
            else
            {
                InterlockedOr(Counters[CntOverflow], 8u);
            }
        }
    }
}
