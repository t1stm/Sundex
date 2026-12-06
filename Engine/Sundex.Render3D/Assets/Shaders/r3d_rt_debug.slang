// Primary-ray RayQuery debug visualizer: renders interpolated world-space normals or GeometryKind colors
// directly from SceneTlas + RtGeometryRecord via buffer device addresses.
import sundex_bindless;
import r3d_rt_common;

[[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] RWTexture2D<float4> OutColor;

struct RtDebugPush
{
    float4x4 InvViewProj;
    float4   CameraPosNear; // xyz = camera world position, w = near plane
    uint     Width;
    uint     Height;
    uint     Mode;          // 1 = PrimaryNormals, 2 = GeometryKind
    uint     RecordCount;
};
[[vk::push_constant]] ConstantBuffer<RtDebugPush> Push;

float3 GeometryKindPalette(uint kind)
{
    switch (kind)
    {
    case RT_KIND_MESH_POOL:   return float3(0.20, 0.62, 0.92);
    case RT_KIND_TREE_STEM:   return float3(0.55, 0.32, 0.14);
    case RT_KIND_TREE_LEAF:   return float3(0.22, 0.78, 0.24);
    case RT_KIND_TERRAIN:     return float3(0.76, 0.66, 0.30);
    case RT_KIND_VISTA_PROXY: return float3(0.68, 0.32, 0.82);
    default:                  return float3(1.00, 0.00, 1.00);
    }
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.Width || tid.y >= Push.Height) return;

    float2 uv = (float2(tid.xy) + 0.5) / float2(float(Push.Width), float(Push.Height));
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);

    // Reversed-Z camera ray reconstruction (matches sky.slang).
    float4 nearP = mul(float4(ndc, 1.0, 1.0), Push.InvViewProj);
    float4 farP  = mul(float4(ndc, 0.5, 1.0), Push.InvViewProj);
    float3 dir = normalize(farP.xyz / farP.w - nearP.xyz / nearP.w);

    RayDesc ray;
    ray.Origin = Push.CameraPosNear.xyz;
    ray.Direction = dir;
    ray.TMin = max(Push.CameraPosNear.w, 0.001);
    ray.TMax = 10000.0;

    RayQuery<RAY_FLAG_NONE> q;
    q.TraceRayInline(SceneTlas, RAY_FLAG_NONE, RT_MASK_ALL, ray);
    while (q.Proceed())
    {
        if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            uint candIdx = q.CandidateInstanceID() + q.CandidateGeometryIndex();
            if (candIdx < Push.RecordCount)
            {
                RtGeometryRecord candRec = RtRecords[candIdx];
                if (RtRecordHasFlag(candRec, RT_FLAG_ALPHA_TESTED) && RtRecordKind(candRec) == RT_KIND_TREE_LEAF)
                {
                    float2 candUv = RtInterpolateHitUV(candRec, q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics());
                    uint texSlot = candRec.MaterialId & 0xFFFFu;
                    // sxSamplers[0] = Sampler.LinearClamp
                    float alpha = sxTextures[NonUniformResourceIndex(texSlot)].SampleLevel(sxSamplers[0], candUv, 0.0).a;
                    if (alpha >= 0.5)
                        q.CommitNonOpaqueTriangleHit();
                }
                else
                {
                    q.CommitNonOpaqueTriangleHit();
                }
            }
            else
            {
                q.CommitNonOpaqueTriangleHit();
            }
        }
    }

    float3 outRgb;
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        uint recIdx = q.CommittedInstanceID() + q.CommittedGeometryIndex();
        if (recIdx >= Push.RecordCount)
        {
            outRgb = float3(1.0, 0.0, 1.0);
        }
        else
        {
            RtGeometryRecord rec = RtRecords[recIdx];
            float3 worldPos;
            float3 worldN = RtInterpolateHitNormal(
                rec,
                q.CommittedPrimitiveIndex(),
                q.CommittedTriangleBarycentrics(),
                q.CommittedObjectToWorld3x4(),
                worldPos);

            if (!q.CommittedTriangleFrontFace() && RtRecordHasFlag(rec, RT_FLAG_DOUBLE_SIDED))
                worldN = -worldN;

            if (Push.Mode == 2u)
            {
                float3 baseCol = GeometryKindPalette(RtRecordKind(rec));
                float ndotl = saturate(dot(worldN, normalize(float3(0.45, 0.80, 0.35))));
                outRgb = baseCol * (0.28 + 0.72 * ndotl);
            }
            else
            {
                // Encode world normal [-1, 1] -> [0, 1], linearized so ACES/sRGB tonemapping preserves RGB balance.
                float3 enc = saturate(worldN * 0.5 + 0.5);
                outRgb = pow(enc, 2.2);
            }
        }
    }
    else
    {
        // Subtle dark sky gradient on miss so hit silhouettes stand out clearly.
        float t = saturate(dir.y * 0.5 + 0.5);
        outRgb = lerp(float3(0.025, 0.035, 0.06), float3(0.008, 0.015, 0.035), t);
    }

    OutColor[tid.xy] = float4(outRgb, 1.0);
}
