// Level 1 and Level 2 GPU stem generator: grows rest-pose branches/twigs, emits visible bark segments
// (culled when sub-pixel), and either spawns the next stem level or emits continuously-thinned leaves.
import tree_common;
import tree_growth;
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
    // The sun's shadows need limbs that are too thin for the camera. These are the radii from which ShadowDrawsStem
    // draws them in the cascades up to the third, and in the last alone.
    uint casterMask = visMask & 0x1Eu;
    float minCasterRadius = (visMask & 0xEu) != 0u ? 0.022 : 0.055;
    if (basePx >= minBarkPx || (casterMask != 0u && rec.Radius >= minCasterRadius))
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
            float radius = max(r0, r1);
            uint segVis = visMask;
            if (basePx < minBarkPx || ProjectRadiusPx(mid, radius, Gen.CameraPosNear.xyz, Gen.ScreenProj) < minBarkPx)
                segVis = radius >= minCasterRadius ? casterMask : 0u;
            if (segVis == 0u) continue;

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
                seg.Meta = PackMeta(spIdx, segVis, level, segExtra, UnpackTreeCoverage(rec.Meta)) | segSnag;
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
    float maturity = TreeMaturity(sp, rec.TrunkLength);

    if (!terminal)
    {
        // Spawn Level 2 child twigs.
        StemLevelGpu child = sp.Levels[level + 1u];
        uint count = TwigCount(child, fullness, maturity);
        float turn = NextFloat(rng) * TwoPi;
        for (uint c = 0u; c < count; c++)
        {
            TreeBranch twig = BranchTwig(sp, level, rec.Length, rec.Radius, rec.Seed, c, count, rng, turn,
                segCount, points, dirs, rights);

            uint slot;
            InterlockedAdd(Counters[CntLevel2], 1u, slot);
            if (slot < Gen.Caps.z)
            {
                StemRecord outRec;
                outRec.Start = twig.Start;
                outRec.Length = twig.Length;
                outRec.CrownCenter = rec.CrownCenter;
                outRec.Radius = twig.Radius;
                outRec.PackedDir = PackOct(twig.Dir);
                outRec.PackedRight = PackOct(twig.Right);
                outRec.TrunkLength = rec.TrunkLength;
                outRec.Seed = twig.Seed;
                outRec.Meta = PackMeta(spIdx, visMask, level + 1u, UnpackExtra(rec.Meta), UnpackTreeCoverage(rec.Meta));
                outRec.CamDist = rec.CamDist;
                outRec.VOffset = rec.VOffset + twig.T * rec.Length;
                outRec.TreePhase = rec.TreePhase;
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
        float treeJitter = rec.TreePhase;
        float effSeason = seasonEffective(season, sp.SeasonOffset, treeJitter);
        if (!spruce && seasonLeafScale(effSeason, spIdx, -1.0) <= 0.001 && seasonLeafScale(effSeason, spIdx, 1.0) <= 0.001)
            return;

        uint count = TwigCardCount(sp, spruce, fullness, maturity);
        float turn = NextFloat(rng) * TwoPi;
        float2 cardSize = TwigCardSize(sp, spruce) * clamp(rec.TrunkLength / max(sp.Height, 1.0), 0.65, 1.45);
        bool ellipsoid = (Gen.Caps2.y & EllipsoidCrownNormals) != 0u;
        float3 crownGradient = CrownGradient(spIdx);
        float stand = float(UnpackExtra(rec.Meta)) * (1.0 / 255.0);
        float edge = edgeCrownWeight(spIdx, stand);
        float3 invCrownExtent = InvCrownExtent(sp, spIdx, rec.TrunkLength, edge);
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

            float3 at, leafDir, side;
            float t = PlaceTwigCard(spruce, l, count, turn, downAngle, roll, segCount, points, dirs, rights, at, leafDir, side);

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
