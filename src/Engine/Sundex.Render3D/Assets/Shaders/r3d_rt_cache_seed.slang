// Phase 5 RTGI Pass 1: Screen-tile cache seeder.
// Runs over 4x4 screen tiles with jitter that changes each time, tracing 1 primary RayQuery ray per tile
// against SceneTlas AND inspecting resolved depth (_hHiZDepth) to seed non-TLAS surfaces (GpuGrass).
// For thin-transmissive foliage, seeds both +N and -N faces so backlit leaf undersides always converge.
import sundex_bindless;
import r3d_rt_common;
import r3d_rt_hit;
import r3d_rt_cache_common;

[[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] StructuredBuffer<RtMaterialRecord> Materials;
[[vk::binding(3, 0)]] Sampler2D DepthTex;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> HashKeyLo;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> HashKeyHi;
[[vk::binding(6, 0)]] RWStructuredBuffer<float4> CellData;
[[vk::binding(7, 0)]] RWStructuredBuffer<RtCacheMeta> CellMeta;
[[vk::binding(8, 0)]] RWStructuredBuffer<uint> CellLastUsed;

struct RtCacheSeedPush
{
    float4x4 InvViewProj;
    float4   CameraPosNear;
    uint     Width;
    uint     Height;
    uint     FrameIndex;
    uint     RecordCount;
    uint     SeedFrames; // frames from one run to the next
};
[[vk::push_constant]] ConstantBuffer<RtCacheSeedPush> Push;

static const uint2 TileOffsets[16] = {
    uint2(0, 0), uint2(2, 2), uint2(2, 0), uint2(0, 2),
    uint2(1, 1), uint2(3, 3), uint2(3, 1), uint2(1, 3),
    uint2(1, 0), uint2(3, 2), uint2(3, 0), uint2(1, 2),
    uint2(0, 1), uint2(2, 3), uint2(2, 1), uint2(0, 3)
};

float3 ReconstructWorldPos(uint2 px, float depth)
{
    float2 uv = (float2(px) + 0.5) / float2(float(Push.Width), float(Push.Height));
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
    float4 wp = mul(float4(ndc, depth, 1.0), Push.InvViewProj);
    return wp.xyz / max(wp.w, 1e-7);
}

float3 EstimateDepthNormal(uint2 px, float3 centerPos, float3 rayDir)
{
    uint2 pxR = uint2(min(px.x + 1u, Push.Width - 1u), px.y);
    uint2 pxD = uint2(px.x, min(px.y + 1u, Push.Height - 1u));
    float dR = DepthTex.Load(int3(int(pxR.x), int(pxR.y), 0)).r;
    float dD = DepthTex.Load(int3(int(pxD.x), int(pxD.y), 0)).r;

    if (dR > 0.0 && dD > 0.0)
    {
        float3 pR = ReconstructWorldPos(pxR, dR);
        float3 pD = ReconstructWorldPos(pxD, dD);
        float3 e1 = pR - centerPos;
        float3 e2 = pD - centerPos;
        if (dot(e1, e1) < 1.0 && dot(e2, e2) < 1.0)
        {
            float3 n = cross(e2, e1);
            float lenSq = dot(n, n);
            if (lenSq > 1e-10)
            {
                n *= rsqrt(lenSq);
                return dot(n, -rayDir) < 0.0 ? -n : n;
            }
        }
    }
    return float3(0.0, 1.0, 0.0);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint tileCountX = (Push.Width + 3u) >> 2u;
    uint tileCountY = (Push.Height + 3u) >> 2u;
    if (tid.x >= tileCountX || tid.y >= tileCountY) return;

    uint2 jitter = TileOffsets[(Push.FrameIndex / Push.SeedFrames + (tid.x * 7u + tid.y * 13u)) & 15u];
    uint2 px = tid.xy * 4u + jitter;
    if (px.x >= Push.Width || px.y >= Push.Height) return;

    float2 uv = (float2(px) + 0.5) / float2(float(Push.Width), float(Push.Height));
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
    float4 nearP = mul(float4(ndc, 1.0, 1.0), Push.InvViewProj);
    float4 farP  = mul(float4(ndc, 0.5, 1.0), Push.InvViewProj);
    float3 camPos = Push.CameraPosNear.xyz;
    float3 rayDir = normalize(farP.xyz / farP.w - nearP.xyz / nearP.w);

    float depth = DepthTex.Load(int3(int(px.x), int(px.y), 0)).r;
    bool hasDepth = depth > 0.0;
    float3 depthPos = float3(0.0);
    float depthDist = 1e6;
    if (hasDepth)
    {
        depthPos = ReconstructWorldPos(px, depth);
        depthDist = length(depthPos - camPos);
    }

    // 1. Trace primary ray through SceneTlas for exact surface positions/normals on trees, leaves, terrain, meshes.
    bool tlasHit = false;
    float tlasT = 1e6;
    if (Push.RecordCount > 0u)
    {
        RtClosestHit hit;
        if (TraceRtClosestHit(
                SceneTlas, RtRecords, Push.RecordCount, Materials,
                camPos, rayDir, max(Push.CameraPosNear.w, 0.001), RT_CACHE_FADE_END + 4.0,
                RT_MASK_ALL, hit))
        {
            tlasHit = true;
            tlasT = hit.T;
            RtGeometryRecord rec = RtRecords[hit.RecordIndex];
            float3 worldPos;
            float3 smoothN = RtInterpolateHitNormal(rec, hit.PrimitiveIndex, hit.Barycentrics, hit.ObjectToWorld, worldPos);
            float3 frontN = dot(smoothN, -rayDir) < 0.0 ? -smoothN : smoothN;

            bool thinTrans = RtRecordHasFlag(rec, RT_FLAG_THIN_TRANSMISSIVE);
            uint cellFlags = RtCacheFlags(thinTrans, RtIsTree(RtRecordKind(rec)));

            // A cell is lit at one point, and in time at points all over what the camera sees of it. One point alone could
            // be under the eaves, or on a wall inside that shares the cell, and darken a whole front.
            bool moveAnchor = RtCacheHashMix(tid.x + tid.y * 4099u + RtCacheHashMix(Push.FrameIndex)) % RT_CACHE_ANCHOR_CHANCE == 0u;
            uint lodSteps = RtCacheNextLodWeight(hit.T, RtCacheComputeLod(hit.T)) > 0.0 ? 2u : 1u;
            for (uint step = 0u; step < lodSteps; step++)
                RtCacheInsertOrTouch(
                    HashKeyLo, HashKeyHi, CellData, CellMeta, CellLastUsed,
                    worldPos, frontN, camPos, Push.FrameIndex, cellFlags, step, moveAnchor);

            // Seed opposite side of thin-transmissive foliage so backlit leaves always have a valid cell.
            if (thinTrans)
            {
                RtCacheInsertOrTouch(
                    HashKeyLo, HashKeyHi, CellData, CellMeta, CellLastUsed,
                    worldPos, -frontN, camPos, Push.FrameIndex, cellFlags);
            }
        }
    }

    // 2. Seed resolved depth buffer surfaces that diverge from the TLAS hit (grass, shrubs, swayed/archetype stems).
    // Existing TLAS-seeded slots keep their anchor (RtCacheInsertOrTouch only refreshes CellLastUsed).
    if (hasDepth && depthDist <= RT_CACHE_FADE_END + 4.0 && (!tlasHit || abs(depthDist - tlasT) > 0.12))
    {
        float3 depthN = EstimateDepthNormal(px, depthPos, rayDir);
        RtCacheInsertOrTouch(
            HashKeyLo, HashKeyHi, CellData, CellMeta, CellLastUsed,
            depthPos, depthN, camPos, Push.FrameIndex, 0u);

        // Also seed upward normal cell for foreground grass so upward-tilted blades never miss.
        if (depthN.y < 0.7071)
        {
            RtCacheInsertOrTouch(
                HashKeyLo, HashKeyHi, CellData, CellMeta, CellLastUsed,
                depthPos, float3(0.0, 1.0, 0.0), camPos, Push.FrameIndex, 0u);
        }
    }
}
