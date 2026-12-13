// Level 0 GPU tree generator: culls trees against camera + 4 shadow cascades, grows rest-pose
// trunks, emits visible trunk segments, and queues Level 1 child branches.
import tree_common;
import forest_crown;
import seasons;

[[vk::binding(1, 0)]] ConstantBuffer<TreeGenUniforms> Gen;
[[vk::binding(2, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;
[[vk::binding(3, 0)]] StructuredBuffer<TreeInstanceGpu> Trees;
[[vk::binding(4, 0)]] RWStructuredBuffer<StemRecord> OutStems;
[[vk::binding(5, 0)]] RWStructuredBuffer<StemSegmentRecord> Segments;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> Counters;
[[vk::binding(11, 0)]] StructuredBuffer<float> TreeArrivals;

static const uint MaxSegs = 12u;
static const float RootFlareFraction = 0.10;
static const float RootFlareStrength = 0.75;
static const float TrunkDiameterVariation = 0.16;
static const float3 TrunkLean = float3(0.10, 0.16, 0.06); // Oak, birch, spruce.
static const float3 TrunkSweep = float3(0.13, 0.22, 0.07);
static const uint SnagBranches = 4u;
static const float SnagBranchScale = 0.32;

float TrunkT(uint ring, uint segCount)
{
    return ring == 0u ? 0.0 : lerp(RootFlareFraction, 1.0, float(ring - 1u) / float(segCount - 1u));
}

float TrunkSegmentCoordinate(float t, uint segCount)
{
    return t < RootFlareFraction ? t / RootFlareFraction
        : 1.0 + (t - RootFlareFraction) * float(segCount - 1u) / (1.0 - RootFlareFraction);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint treeIdx = tid.x;
    if (treeIdx >= Gen.Caps.x) return;

    TreeInstanceGpu tree = Trees[treeIdx];
    uint species = UnpackSpecies(tree.SpeciesFlags);
    uint snagFlag = tree.SpeciesFlags & SnagBit;
    float treeAge = UnpackTreeAge(tree.SpeciesFlags);
    float ageNorm = snagFlag != 0u ? 0.75 : treeAge;
    float ageHeightMul = lerp(0.88, 1.08, ageNorm);
    float season = GenSeason(Gen);
    float snowW = seasonSnowWeight(season);
    TreeSpeciesGpu sp = Species[species];
    uint stand = uint(round(saturate(tree.StandCoverage) * 255.0));
    float edge = edgeCrownWeight(species, float(stand) * (1.0 / 255.0));
    float spread = edgeCrownSpread(species, edge);

    // Conservative tree bounding sphere for frustum + shadow cascade culling.
    float maxH = (sp.Height + sp.HeightV) * tree.Scale * ageHeightMul;
    float3 boundCenter = tree.Position + float3(0.0, maxH * 0.52, 0.0);
    float boundRadius = maxH * (0.72 + 0.5 * spread + 0.08 * snowW);
    uint receiverCulled;
    uint visMask = ComputeVisibilityMask(Gen, boundCenter, boundRadius, receiverCulled);
    if (receiverCulled != 0u)
        InterlockedAdd(Counters[CntReceiverCulled], receiverCulled);
    if (visMask == 0u) return;

    float arrival = TreeArrivalWeight(tree.Position.xz, Gen.Handoff, TreeArrivals);
    float cameraWeight = NearTreeSpatialWeight(tree.Position.xz, Gen.CameraPosNear.xz, Gen.Handoff.ResidentCoverage) * arrival;
    uint coverage = PackTreeCoverage(cameraWeight, arrival);
    if (TreeCameraCoverage(coverage) == 0u) visMask &= ~1u;
    if (TreeShadowCoverage(coverage) == 0u) visMask &= 1u;
    if (visMask == 0u) return;

    InterlockedAdd(Counters[CntVisibleTrees], 1u);
    if ((visMask & FarCascadeBit) != 0u)
        InterlockedAdd(Counters[CntFarCascadeCasters], 1u);

    uint rng = HashU32(tree.Seed ^ 0xA511E9B3u);
    uint formRng = HashU32(tree.Seed ^ 0x68E31DA4u);
    float trunkLen = (sp.Height + Vary(rng, sp.HeightV)) * tree.Scale * ageHeightMul;
    float trunkRadius = trunkLen * sp.Ratio * lerp(0.76, 1.14, ageNorm) * (1.0 + Vary(formRng, TrunkDiameterVariation));
    float lean = TrunkLean[species] * lerp(0.25, 1.0, NextFloat(formRng));
    float sweep = TrunkSweep[species] * Vary(formRng, 1.0);
    float crownBase = sp.BaseSize - edgeCrownLowering(species, edge);
    float windPhase = float(HashU32(tree.Seed ^ 0x51C39B21u) & 0xFFFFu) * (TwoPi / 65536.0);
    float barkSeed = float(HashU32(tree.Seed ^ 0x1B873593u) & 0xFFFFu) * (1.0 / 65536.0);

    StemLevelGpu stem = sp.Levels[0];
    uint segCount = clamp(stem.Segments, 2u, MaxSegs);

    float3 points[MaxSegs + 1u];
    float3 dirs[MaxSegs + 1u];
    float3 rights[MaxSegs + 1u];

    float3 pos = tree.Position;
    float3 right = float3(cos(tree.Yaw), 0.0, sin(tree.Yaw));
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
        // Reverse the sweep's curvature around mid-height to form a shallow S.
        float curve = (stem.Curve + sweep * (1.0 - t - nextT) * 4.0) * step;
        float3 nextDir = RotateAroundAxis(dir, right, curve);
        nextDir = RotateAroundAxis(nextDir, side, Vary(rng, stem.CurveV) * step);
        pos += normalize(dir + nextDir) * (trunkLen * step);
        dir = normalize(nextDir);
        right = normalize(right - dir * dot(right, dir));
    }

    // Emit trunk bark segments (skip only if sub-pixel in camera and not casting shadow).
    float minBarkPx = Gen.LodParams.x;
    for (uint s = 0u; s < segCount; s++)
    {
        float t0 = TrunkT(s, segCount);
        float t1 = TrunkT(s + 1u, segCount);
        float r0 = trunkRadius * max(1.0 - stem.Taper * t0, 0.05);
        float r1 = trunkRadius * max(1.0 - stem.Taper * t1, 0.05);
        if (s == 0u) r0 *= 1.0 + RootFlareStrength;

        float3 mid = 0.5 * (points[s] + points[s + 1u]);
        float rPx = ProjectRadiusPx(mid, max(r0, r1), Gen.CameraPosNear.xyz, Gen.ScreenProj);
        if (rPx < minBarkPx && (visMask & 0x1Eu) == 0u) continue;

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
            seg.V0 = t0 * trunkLen;
            seg.V1 = t1 * trunkLen;
            seg.Meta = PackMeta(species, visMask, 0u, PackSegmentExtra(stem.Sides, tree.StandCoverage), coverage) | snagFlag;
            seg.SeedHash = barkSeed;
            Segments[slot] = seg;
        }
        else
        {
            InterlockedOr(Counters[CntOverflow], 4u);
        }
    }

    // Spawn Level 1 child branches.
    if (sp.LevelCount <= 1u) return;
    float crownF = TrunkSegmentCoordinate(0.5 + 0.5 * crownBase, segCount);
    uint crownIdx = min(uint(crownF), segCount - 1u);
    float3 crownCenter = lerp(points[crownIdx], points[crownIdx + 1u], crownF - float(crownIdx));
    float camDist = length(crownCenter - Gen.CameraPosNear.xyz);
    float leafKeep = clamp(pow(Gen.LodParams.y / max(camDist, 1.0), 1.15), Gen.LodParams.z, 1.0);
    float2 twigSize = TwigCardSize(sp, species == 2u);
    float twigReach = length(twigSize * float2(1.0, 0.5)) * 1.22
        * clamp(trunkLen / max(sp.Height, 1.0), 0.65, 1.45) * rsqrt(leafKeep);
    StemLevelGpu child = sp.Levels[1];
    float branchDensity = lerp(0.45, 1.06, smoothstep(0.10, 0.85, ageNorm));
    uint count = snagFlag != 0u ? min(child.Branches, SnagBranches) : uint(round(float(child.Branches) * branchDensity));
    float turn = NextFloat(rng) * TwoPi;

    for (uint c = 0u; c < count; c++)
    {
        float u = clamp((float(c) + 0.5 + Vary(rng, 0.3)) / float(count), 0.0, 1.0);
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
        if (snagFlag != 0u) childLen *= SnagBranchScale;
        float parentR = trunkRadius * (1.0 - stem.Taper * t);
        float childR = min(trunkRadius * pow(max(childLen / max(trunkLen, 1e-4), 1e-4), sp.RatioPower), parentR);
        uint childSeed = HashU32(tree.Seed ^ (c * 2654435761u + 0x3C6EF372u));

        // Conservative branch bounding sphere culling (expanded downward in winter for snow-load droop).
        float3 bCenter = at + childDir * (childLen * 0.5) - float3(0.0, childLen * 0.22 * snowW, 0.0);
        float bRad = childLen * (0.65 + 0.25 * spread + 0.30 * snowW) + (snagFlag == 0u ? twigReach : 0.0);
        uint bVis = ComputeVisibilityMask(Gen, bCenter, bRad) & visMask;
        if (bVis == 0u) continue;

        uint slot;
        InterlockedAdd(Counters[CntLevel1], 1u, slot);
        if (slot < Gen.Caps.y)
        {
            StemRecord rec;
            rec.Start = at;
            rec.Length = childLen;
            rec.CrownCenter = crownCenter;
            rec.Radius = childR;
            rec.PackedDir = PackOct(childDir);
            rec.PackedRight = PackOct(axis);
            rec.TrunkLength = trunkLen;
            rec.Seed = childSeed;
            rec.Meta = PackMeta(species, bVis, 1u, stand, coverage) | snagFlag;
            rec.CamDist = camDist;
            rec.VOffset = t * trunkLen;
            rec.WindPhase = windPhase + float(c) * 0.43;
            OutStems[slot] = rec;
        }
        else
        {
            InterlockedOr(Counters[CntOverflow], 1u);
        }
    }
}
