// Level 0 GPU tree generator: culls trees against camera + 4 shadow cascades, grows rest-pose
// trunks, emits visible trunk segments, and queues Level 1 child branches.
import tree_common;
import tree_growth;
import forest_crown;
import seasons;

[[vk::binding(1, 0)]] ConstantBuffer<TreeGenUniforms> Gen;
[[vk::binding(2, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;
[[vk::binding(3, 0)]] StructuredBuffer<TreeInstanceGpu> Trees;
[[vk::binding(4, 0)]] RWStructuredBuffer<StemRecord> OutStems;
[[vk::binding(5, 0)]] RWStructuredBuffer<StemSegmentRecord> Segments;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> Counters;
[[vk::binding(11, 0)]] StructuredBuffer<float> TreeArrivals;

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

    // Share the archetype skeleton seed with GpuTrees' RT BLASes so every trunk's lean, curve, radius, and branch
    // origins match SceneTlas, while keeping yaw, scale, bark offset, wind phase, and seasonal tint unique per tree.
    uint archSeed = TreeArchetypeSeed(species, tree.Seed, snagFlag != 0u);
    uint rng = HashU32(archSeed ^ 0xA511E9B3u);
    uint formRng = HashU32(archSeed ^ 0x68E31DA4u);
    float trunkScale = tree.Scale * ageHeightMul;
    float trunkLen = (sp.Height + Vary(rng, sp.HeightV)) * trunkScale;
    float trunkRadius = TrunkRadius(sp, trunkLen, formRng);
    float crownBase = sp.BaseSize - edgeCrownLowering(species, edge);
    float treePhase = seasonTreePhase(tree.Seed);
    float barkSeed = float(HashU32(tree.Seed ^ 0x1B873593u) & 0xFFFFu) * (1.0 / 65536.0);

    // A turn is about a metre, by the trunk's girth a third of the way up.
    uint barkTurns = PackBarkTurns(max(uint(round(TwoPi * 0.75 * trunkRadius)), 1u));

    StemLevelGpu stem = sp.Levels[0];
    uint segCount = clamp(stem.Segments, 2u, MaxTrunkSegs);

    float3 points[MaxTrunkSegs + 1u];
    float3 dirs[MaxTrunkSegs + 1u];
    float3 rights[MaxTrunkSegs + 1u];

    GrowTrunk(stem, species, tree.Position, float3(cos(tree.Yaw), 0.0, sin(tree.Yaw)), trunkLen, segCount,
        rng, formRng, points, dirs, rights);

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
            seg.Meta = PackMeta(species, visMask, 0u, PackSegmentExtra(stem.Sides, tree.StandCoverage), coverage) | snagFlag | barkTurns;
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
    float3 crownCenter = CrownCenter(points, segCount, crownBase);
    float camDist = length(crownCenter - Gen.CameraPosNear.xyz);
    float leafKeep = clamp(pow(Gen.LodParams.y / max(camDist, 1.0), 1.15), Gen.LodParams.z, 1.0);
    float2 twigSize = TwigCardSize(sp, species == 2u);
    float twigReach = length(twigSize * float2(1.0, 0.5)) * 1.22
        * clamp(trunkLen / max(sp.Height, 1.0), 0.65, 1.45) * rsqrt(leafKeep);
    StemLevelGpu child = sp.Levels[1];
    uint count = snagFlag != 0u ? min(child.Branches, SnagBranches) : min(child.Branches, 64u);
    float turn = NextFloat(rng) * TwoPi;

    for (uint c = 0u; c < count; c++)
    {
        TreeBranch branch = TrunkBranch(sp, trunkLen, trunkRadius, archSeed, snagFlag != 0u, crownBase, edge, spread,
            c, count, rng, turn, segCount, points, dirs, rights);

        // Conservative branch bounding sphere culling (expanded downward in winter for snow-load droop).
        float3 bCenter = branch.Start + branch.Dir * (branch.Length * 0.5) - float3(0.0, branch.Length * 0.22 * snowW, 0.0);
        float bRad = branch.Length * (0.65 + 0.25 * spread + 0.30 * snowW) + (snagFlag == 0u ? twigReach : 0.0);
        uint bVis = ComputeVisibilityMask(Gen, bCenter, bRad) & visMask;
        if (bVis == 0u) continue;

        uint slot;
        InterlockedAdd(Counters[CntLevel1], 1u, slot);
        if (slot < Gen.Caps.y)
        {
            StemRecord rec;
            rec.Start = branch.Start;
            rec.Length = branch.Length;
            rec.CrownCenter = crownCenter;
            rec.Radius = branch.Radius;
            rec.PackedDir = PackOct(branch.Dir);
            rec.PackedRight = PackOct(branch.Right);
            rec.TrunkLength = trunkLen;
            rec.Seed = branch.Seed;
            rec.Meta = PackMeta(species, bVis, 1u, stand, coverage) | snagFlag;
            rec.CamDist = camDist;
            rec.VOffset = branch.T * trunkLen;
            rec.TreePhase = treePhase;
            OutStems[slot] = rec;
        }
        else
        {
            InterlockedOr(Counters[CntOverflow], 1u);
        }
    }
}
