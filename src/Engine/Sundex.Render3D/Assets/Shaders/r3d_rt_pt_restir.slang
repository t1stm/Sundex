// ReSTIR PT spatial reconnection resampling with exact Pairwise MIS (Lin et al. 2022, GRIS Algorithm 6) and visibility
// validation. Reads temporal reconnection reservoirs written by path_gather.slang, resamples across 3 valid spatial
// neighbors using symmetric invertible reconnection shifts, writes spatially-propagated reservoirs for next frame's
// temporal reuse, and outputs demodulated E/Pi into OutRawGather for the spatiotemporal denoiser.
import sundex_bindless;
import r3d_rt_common;
import r3d_rt_hit;
import r3d_rt_gather_common;
import r3d_rt_restir_common;

[[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] StructuredBuffer<RtMaterialRecord> Materials;
[[vk::binding(3, 0)]] Sampler2D DepthTex;
[[vk::binding(4, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(5, 0)]] StructuredBuffer<RtGiReservoir> InReservoirs;
[[vk::binding(6, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutRawGather;

struct PtRestirPush
{
    float4x4 InvViewProj;
    float4 CameraPos;
    uint2 Size;
    uint FrameIndex;
    uint RecordCount;
    float Reach;       // search disk radius in pixels
    float MaxHistory;  // spatial+temporal M cap
};
[[vk::push_constant]] ConstantBuffer<PtRestirPush> Push;

static const uint MaxNeighbours = 5u;
static const uint SteadyNeighbours = 4u;
static const uint FlagFoliage = 1u;
static const uint FlagReusable = 2u;
static const float MaxRayRadiance = 64.0;

bool Surface(int2 px, out float3 p, out float3 origin, out float3 n, out bool foliage)
{
    float depth = DepthTex.Load(int3(px, 0)).r;
    float4 nr = NormalRoughnessTex.Load(int3(px, 0));
    float lengthSq = dot(nr.xyz, nr.xyz);
    n = nr.xyz * rsqrt(max(lengthSq, 1e-8));
    foliage = nr.w > 1.1;
    p = RtGatherWorldPos(px, depth, Push.Size, Push.InvViewProj);
    origin = RtGatherOrigin(p, n, Push.CameraPos.xyz, foliage);
    return depth > 1e-6 && lengthSq >= 1e-4;
}

bool ReconnectionVisible(float3 origin, float3 targetPos)
{
    float3 toTarget = targetPos - origin;
    float dist = length(toTarget);
    if (dist <= 0.02) return true;
    return TraceRtVisibility(SceneTlas, RtRecords, Push.RecordCount, Materials, origin, toTarget / dist, 0.005,
        dist * 0.99 - 0.01, RT_MASK_ALL, RAY_FLAG_NONE) > 0.5;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.Size)) return;
    uint slot = tid.y * Push.Size.x + tid.x;
    RtGiReservoir ownRes = InReservoirs[slot];
    RtGiSample own = UnpackReservoir(ownRes);

    float3 p, origin, n;
    bool foliage;
    if (own.Count <= 0.0 || !Surface(int2(tid.xy), p, origin, n, foliage)) return;

    bool ownReusable = (ownRes.Foliage & FlagReusable) != 0u;
    float ownTarget = Target(origin, n, own);

    // Foliage doesn't spatially reuse across neighboring cards (normals and depths jump on every blade/leaf).
    if (foliage)
    {
        float firstT = length(own.Position - origin);
        OutRawGather[tid.xy] = float4(own.Radiance * (Cosine(origin, n, own) * rcp(RtPi) * own.Weight), firstT);
        return;
    }

    uint random = RandomSeed(tid.xy, Push.FrameIndex * 2u + 1u);
    float turn = Random01(random);
    float reach = max(0.025 * length(p - Push.CameraPos.xyz), 0.06);

    // Gather valid spatial neighbors first so pairwise MIS knows the exact active neighbor count k.
    // Right after a light toggle or disocclusion (low history or frame-0 4-path burst), widen search to 5 neighbors over 1.5x radius.
    bool transient = own.Count < 5.0;
    uint searchCount = transient ? MaxNeighbours : SteadyNeighbours;
    float searchReach = transient ? Push.Reach * 1.5 : Push.Reach;
    int2 nPx[MaxNeighbours];
    float3 nOrigin[MaxNeighbours];
    float3 nNormal[MaxNeighbours];
    RtGiReservoir nRes[MaxNeighbours];
    uint validCount = 0u;

    for (uint i = 0u; i < searchCount; i++)
    {
        float angle = 2.0 * RtPi * (turn + float(i) / float(searchCount));
        float distance = searchReach * sqrt((float(i) + Random01(random)) / float(searchCount));
        int2 q = int2(tid.xy) + int2(round(distance * float2(cos(angle), sin(angle))));
        if (any(q < 0) || any(q >= int2(Push.Size)) || all(q == int2(tid.xy))) continue;

        float3 qp, qOrigin, qn;
        bool qFoliage;
        if (!Surface(q, qp, qOrigin, qn, qFoliage) || qFoliage || dot(n, qn) < 0.9 || abs(dot(qp - p, n)) > reach) continue;

        RtGiReservoir qr = InReservoirs[uint(q.y) * Push.Size.x + uint(q.x)];
        RtGiSample qs = UnpackReservoir(qr);
        if (qs.Count <= 0.0) continue;

        nPx[validCount] = q;
        nOrigin[validCount] = qOrigin;
        nNormal[validCount] = qn;
        nRes[validCount] = qr;
        validCount++;
    }

    RtGiPick pick;
    pick.Sample = own;
    pick.Sample.Count = 0.0;
    pick.Sum = 0.0;
    bool pickedVerifiedVisible = true; // path_gather found the pixel's own sample from here, or checked it

    float mc = max(own.Count, 1.0);
    float totalCount = mc;
    float canonicalMis = validCount > 0u ? 0.0 : 1.0;

    if (validCount > 0u)
    {
        float invK = rcp(float(validCount));
        float mcShare = mc * invK;

        for (uint i = 0u; i < validCount; i++)
        {
            RtGiSample qs = UnpackReservoir(nRes[i]);
            bool qReusable = (nRes[i].Foliage & FlagReusable) != 0u;
            float mi = min(qs.Count, Push.MaxHistory);
            totalCount += mi;

            // Forward shift (neighbor i -> canonical c): reconnect c to neighbor's reconnection vertex.
            // Visibility is deferred to a single ray on the winning sample (matching real-time ReSTIR PT / r3d_rt_restir_gi)
            // instead of tracing 8-10 visibility rays per pixel inside the neighbor loop.
            if (qReusable && qs.Weight > 0.0)
            {
                float jForward = SymmetricReuseJacobian(nOrigin[i], origin, qs);
                if (jForward > 0.0)
                {
                    float targetAtC = Target(origin, n, qs);
                    float pAtI = Target(nOrigin[i], nNormal[i], qs);
                    if (targetAtC > 0.0 && pAtI > 0.0)
                    {
                        float shiftedPdf = targetAtC * jForward;
                        float misI = invK * (mi * pAtI) / max(mi * pAtI + mcShare * shiftedPdf, 1e-12);
                        float risW = misI * shiftedPdf * qs.Weight;
                        if (pick.Add(qs, risW, mi, Random01(random)))
                        {
                            pickedVerifiedVisible = false;
                        }
                    }
                }
            }

            // Backward shift (canonical c -> neighbor i): accumulate canonical pairwise MIS weight.
            float backwardTerm = 0.0;
            if (ownReusable && ownTarget > 0.0)
            {
                float jBackward = SymmetricReuseJacobian(origin, nOrigin[i], own);
                if (jBackward > 0.0)
                {
                    float targetAtI = Target(nOrigin[i], nNormal[i], own);
                    if (targetAtI > 0.0)
                        backwardTerm = mi * targetAtI * jBackward;
                }
            }
            canonicalMis += invK * (mcShare * ownTarget) / max(mcShare * ownTarget + backwardTerm, 1e-12);
        }
    }

    // Add canonical sample with its exact accumulated pairwise MIS weight.
    float canonicalRisW = canonicalMis * ownTarget * own.Weight;
    if (pick.Add(own, canonicalRisW, mc, Random01(random)))
    {
        pickedVerifiedVisible = true;
    }

    RtGiSample chosen = pick.Sample;
    chosen.Count = min(totalCount, Push.MaxHistory);
    float chosenTarget = Target(origin, n, chosen);
    chosen.Weight = chosenTarget > 0.0
        ? min(pick.Sum, MaxRayRadiance * RtPi) / max(chosenTarget, 1e-12)
        : 0.0;

    if (!pickedVerifiedVisible && chosen.Weight > 0.0 && !ReconnectionVisible(origin, chosen.Position))
        chosen.Weight = 0.0;

    float firstT = length(chosen.Position - origin);
    OutRawGather[tid.xy] = float4(chosen.Radiance * (Cosine(origin, n, chosen) * rcp(RtPi) * chosen.Weight), firstT);
}
