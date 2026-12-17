// Depth & shadow cascade mesh shader for GPU-generated Hermite spline stem segments.
import sundex;
import r3d_common;
import tree_common;
import seasons;
#ifndef SHADOW_PASS
import tree_occlusion;
#endif

[[vk::binding(11, 0)]] StructuredBuffer<StemSegmentRecord> Segments;
[[vk::binding(12, 0)]] StructuredBuffer<uint> Counters;
[[vk::binding(13, 0)]] ConstantBuffer<TreeDrawUniforms> TreeDraw;

struct StemPayload
{
    uint Indices[32];
};

struct StemDepthVertex
{
    float4 Pos : SV_Position;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD0;
    nointerpolation float Weight : TEXCOORD1;
    float3 WorldPos : TEXCOORD2;
#else
    nointerpolation float Weight : TEXCOORD0;
#endif
};

#ifndef DEPTH_ONLY
struct DepthNormalCoverageOutput
{
    float4 NormalRoughness : SV_Target0;
    uint Coverage : SV_Coverage;
};
#endif

groupshared StemPayload sPayload;
groupshared uint sCount;
#ifdef NO_TASK
groupshared uint sStem;
groupshared bool sStemDrawn;
#endif
#ifndef SHADOW_PASS
groupshared uint sTested;
groupshared uint sKept;
#endif

uint RingSides(float3 pos, float radius, uint maxSides, bool shadow)
{
    if (shadow)
        return Push.Cascade >= 2u ? 3u : clamp(min(maxSides, 4u), 3u, 4u);
    float circumPx = TwoPi * ProjectRadiusPx(pos, radius, Frame.CameraPosNear.xyz, Frame.ScreenProj);
    float f = circumPx / max(TreeDraw.PixelsPerTri, 1.0);
    return clamp(uint(ceil(f)), 3u, min(maxSides, 10u));
}

// Whether this pass draws the record at a place in the dispatch; idx is the record, and tested says whether its
// occlusion was checked.
bool KeepStem(uint linear, uint perGroup, out uint idx, out bool tested)
{
    tested = false;
    uint total = min(Counters[CntSegments], TreeDraw.MaxSegments);
    idx = linear;
#ifdef SHADOW_PASS
    if (linear >= total) return false;
#else
    if (!TreeOcclusionRecord(TreeKindStem, TreeDraw, linear, total, idx)) return false;
#endif
    StemSegmentRecord seg = Segments[idx];
    uint visMask = UnpackVisMask(seg.Meta);
    uint viewBit = Push.Cascade == NoCascade ? 1u : (1u << (Push.Cascade + 1u));
    bool keep = (visMask & viewBit) != 0u;
#ifndef SHADOW_PASS
    if (keep && TreeDraw.OcclusionPhase != TreeOcclusionOff)
    {
        float3 boxMin, boxMax;
        TreeStemBox(seg, TreeDraw.WindAxisAmp, boxMin, boxMax);
        keep = TreeOcclusionKeep(TreeKindStem, TreeDraw, idx, boxMin, boxMax, perGroup);
        tested = true;
    }
#endif
#ifdef SHADOW_PASS
    // Cull sub-texel twigs in far shadow cascades (C2: 5.37 cm/texel, C3: 12.7 cm/texel).
    if (keep && Push.Cascade >= 2u)
    {
        float minRadius = Push.Cascade == 2u ? 0.022 : 0.055;
        keep = max(seg.R0, seg.R1) >= minRadius;
    }
#endif
    return keep;
}

#ifndef NO_TASK
[shader("amplification")]
[numthreads(32, 1, 1)]
void taskMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    if (lane == 0u)
    {
        sCount = 0u;
#ifndef SHADOW_PASS
        sTested = 0u;
        sKept = 0u;
#endif
    }
    GroupMemoryBarrierWithGroupSync();

    uint idx;
    bool tested;
    bool keep = KeepStem((groupId.x + groupId.y * MaxGroupsPerDimension) * StemTaskGroupSize + lane, StemTaskGroupSize, idx, tested);
#ifndef SHADOW_PASS
    if (tested)
    {
        InterlockedAdd(sTested, 1u);
        if (keep) InterlockedAdd(sKept, 1u);
    }
#endif
    if (keep)
    {
        uint slot;
        InterlockedAdd(sCount, 1u, slot);
        sPayload.Indices[slot] = idx;
    }

    GroupMemoryBarrierWithGroupSync();
#ifndef SHADOW_PASS
    if (lane == 0u) TreeOcclusionCount(TreeKindStem, TreeDraw.OcclusionPhase, sTested, sKept);
#endif
    DispatchMesh(sCount, 1, 1, sPayload);
}
#endif

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex,
#ifndef NO_TASK
    in payload StemPayload payload,
#endif
    OutputVertices<StemDepthVertex, 64> verts, OutputIndices<uint3, 124> tris)
{
#ifdef NO_TASK
    // One segment per group; one lane tests it, so a hidden one goes on the late list once.
    if (lane == 0u)
    {
        uint idx;
        bool tested;
        sStemDrawn = KeepStem(groupId.x + groupId.y * MaxGroupsPerDimension, 1u, idx, tested);
        sStem = idx;
#ifndef SHADOW_PASS
        if (tested) TreeOcclusionCount(TreeKindStem, TreeDraw.OcclusionPhase, 1u, sStemDrawn ? 1u : 0u);
#endif
    }
    GroupMemoryBarrierWithGroupSync();
    if (!sStemDrawn)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    uint segIdx = sStem;
#else
    if (groupId.x >= 32u)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    uint segIdx = min(payload.Indices[groupId.x], max(TreeDraw.MaxSegments, 1u) - 1u);
#endif
    StemSegmentRecord seg = Segments[segIdx];
    bool isShadow = Push.Cascade != NoCascade;
    uint maxSides = SegmentMaxSides(seg.Meta);

    float3 dDisp0, dDisp1;
    float3 p0 = seg.P0 + TreeWindSway(seg.P0, seg.V0, TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, dDisp0);
    float3 p1 = seg.P1 + TreeWindSway(seg.P1, seg.V1, TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, dDisp1);

    uint sides0 = RingSides(p0, seg.R0, maxSides, isShadow);
    uint sides1 = RingSides(p1, seg.R1, maxSides, isShadow);
    uint sides = max(sides0, sides1);

    uint vSegs = 1u;
    if (!isShadow)
    {
        float segLen = length(p1 - p0);
        float lenPx = ProjectRadiusPx(0.5 * (p0 + p1), segLen, Frame.CameraPosNear.xyz, Frame.ScreenProj);
        vSegs = clamp(uint(ceil(lenPx / max(TreeDraw.PixelsPerTri * 3.0, 4.0))), 1u, 4u);
    }

    uint cols = sides + 1u;
    uint rows = vSegs + 1u;
    uint vertCount = cols * rows;
    uint triCount = sides * vSegs * 2u;
    SetMeshOutputCounts(vertCount, triCount);

    float3 t0 = normalize(UnpackOct(seg.PackedT0) + dDisp0);
    float3 t1 = normalize(UnpackOct(seg.PackedT1) + dDisp1);
    float3 r0 = UnpackOct(seg.PackedRight0);
    float3 r1 = UnpackOct(seg.PackedRight1);
    float4x4 vp = CurrentViewProj();

    if (lane < vertCount)
    {
        uint row = lane / cols;
        uint col = lane % cols;
        float v = float(row) / float(vSegs);

        float3 center, tanDir;
        EvalHermite(p0, t0, p1, t1, v, center, tanDir);

        float3 rightDir = row == 0u ? r0 : (row == vSegs ? r1 : normalize(lerp(r0, r1, v)));
        rightDir = normalize(rightDir - tanDir * dot(rightDir, tanDir));
        float3 upDir = cross(tanDir, rightDir);

        // Snap start/end rings to each ring's own deterministic side count so adjacent segments join without cracks.
        float angle;
        if (row == 0u)
            angle = col == sides ? TwoPi : (float((col * sides0) / sides) / float(sides0)) * TwoPi;
        else if (row == vSegs)
            angle = col == sides ? TwoPi : (float((col * sides1) / sides) / float(sides1)) * TwoPi;
        else
            angle = (float(col) / float(sides)) * TwoPi;

        float3 normal = rightDir * cos(angle) + upDir * sin(angle);
        float rootSlope;
        float rad = StemRadius(seg, v, angle, rootSlope);
        float3 worldPos = center + normal * rad;
        if (!isShadow || Push.Cascade < 2u)
        {
            float snowAmt = seasonStemSnowMask(worldPos, normal, TreeDraw.Season);
            worldPos += normalize(normal + float3(0.0, 0.85, 0.0)) * (snowAmt * min(rad * 0.35, 0.045));
        }

        StemDepthVertex o;
        o.Pos = mul(float4(worldPos, 1.0), vp);
#ifndef DEPTH_ONLY
        o.Normal = normal;
        o.WorldPos = worldPos;
#endif
        o.Weight = isShadow ? float(TreeShadowCoverage(seg.Meta)) * (1.0 / 31.0)
            : float(TreeCameraCoverage(seg.Meta)) * (1.0 / 63.0);
        verts[lane] = o;
    }

    for (uint t = lane; t < triCount; t += 64u)
    {
        uint quad = t >> 1u;
        uint row = quad / sides;
        uint col = quad % sides;
        uint a = row * cols + col;
        uint b = a + 1u;
        uint c = a + cols;
        uint d = b + cols;
        tris[t] = (t & 1u) == 0u ? uint3(a, b, d) : uint3(a, d, c);
    }
}

#ifdef SHADOW_PASS
[shader("fragment")]
void fragmentMain(StemDepthVertex i)
{
    if (i.Weight < 1.0 && OrderedTreeSamples(i.Weight, i.Pos.xy, 1u) == 0u)
        discard;
}
#elif defined(DEPTH_ONLY)
[shader("fragment")]
uint fragmentMain(StemDepthVertex i) : SV_Coverage
{
    uint coverage = OrderedTreeSamples(i.Weight, i.Pos.xy, TreeDraw.Samples);
    if (coverage == 0u) discard;
    return coverage;
}
#else
[shader("fragment")]
DepthNormalCoverageOutput fragmentMain(StemDepthVertex i)
{
    uint coverage = OrderedTreeSamples(i.Weight, i.Pos.xy, TreeDraw.Samples);
    if (coverage == 0u) discard;
    float3 n = normalize(i.Normal);
    float snowAmt = seasonStemSnowMask(i.WorldPos, n, TreeDraw.Season);
    DepthNormalCoverageOutput o;
    o.NormalRoughness = float4(n, lerp(0.88, 0.65, snowAmt));
    o.Coverage = coverage;
    return o;
}
#endif
