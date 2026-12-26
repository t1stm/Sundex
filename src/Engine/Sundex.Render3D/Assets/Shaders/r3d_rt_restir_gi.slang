// Lets each pixel of the final gather pick from what its neighbours found, then checks with a ray that the light it picked
// can reach it. Runs between r3d_rt_final_gather, which leaves the reservoirs, and the denoiser, which reads OutRawGather.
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
[[vk::binding(5, 0)]] StructuredBuffer<RtGiReservoir> Reservoirs;
[[vk::binding(6, 0)]] RWTexture2D<float4> OutRawGather;

struct RestirPush
{
    float4x4 InvViewProj;
    float4 CameraPos;
    uint2 FullSize;
    uint2 TraceSize;
    uint FrameIndex;
    uint RecordCount;
    uint HalfRes;
    float Reach; // of the search for neighbours, in traced pixels
};
[[vk::push_constant]] ConstantBuffer<RestirPush> Push;

static const uint Neighbours = 4u;

// Where the surface is that a traced pixel shows, and where its rays start.
bool Surface(int2 px, out float3 p, out float3 origin, out float3 n, out bool foliage)
{
    int2 full = RtGatherFullPixel(px, Push.FrameIndex, Push.HalfRes != 0u, Push.FullSize);
    float depth = DepthTex.Load(int3(full, 0)).r;
    float4 nr = NormalRoughnessTex.Load(int3(full, 0));
    float lengthSq = dot(nr.xyz, nr.xyz);
    n = nr.xyz * rsqrt(max(lengthSq, 1e-8));
    foliage = nr.w > 1.1;
    p = RtGatherWorldPos(full, depth, Push.FullSize, Push.InvViewProj);
    origin = RtGatherOrigin(p, n, Push.CameraPos.xyz, foliage);
    return depth > 1e-6 && lengthSq >= 1e-4;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.TraceSize)) return;
    float3 p, origin, n;
    bool foliage;
    RtGiSample own = UnpackReservoir(Reservoirs[tid.y * Push.TraceSize.x + tid.x]);
    // The gather already wrote what a pixel without a surface or out of its reach gets.
    if (own.Count <= 0.0 || !Surface(int2(tid.xy), p, origin, n, foliage)) return;

    // Leaves share with nobody: the next card faces another way and sees another part of the scene.
    if (foliage)
    {
        OutRawGather[tid.xy] = float4(own.Radiance * (Cosine(origin, n, own) * rcp(RtPi) * own.Weight), length(own.Position - origin));
        return;
    }

    RtGiPick pick;
    pick.Sample = own;
    pick.Sum = Target(origin, n, own) * own.Weight * own.Count;
    float3 places[Neighbours + 1u];
    float3 normals[Neighbours + 1u];
    float counts[Neighbours + 1u];
    uint from = 0u;
    places[0] = origin;
    normals[0] = n;
    counts[0] = own.Count;

    uint random = RandomSeed(tid.xy, Push.FrameIndex * 2u + 1u);
    float turn = Random01(random);
    float reach = max(0.02 * length(p - Push.CameraPos.xyz), 0.05);
    for (uint i = 0u; i < Neighbours; i++)
    {
        counts[i + 1u] = 0.0;
        places[i + 1u] = origin;
        normals[i + 1u] = n;
        float angle = 2.0 * RtPi * (turn + float(i) / float(Neighbours));
        float distance = Push.Reach * sqrt((float(i) + Random01(random)) / float(Neighbours));
        int2 q = int2(tid.xy) + int2(round(distance * float2(cos(angle), sin(angle))));
        if (any(q < 0) || any(q >= int2(Push.TraceSize)) || all(q == int2(tid.xy))) continue;
        float3 qp, qOrigin, qn;
        bool qFoliage;
        if (!Surface(q, qp, qOrigin, qn, qFoliage) || qFoliage || dot(n, qn) < 0.9 || abs(dot(qp - p, n)) > reach) continue;
        RtGiSample s = UnpackReservoir(Reservoirs[uint(q.y) * Push.TraceSize.x + uint(q.x)]);
        if (s.Count <= 0.0) continue;
        if (pick.Add(s, Target(origin, n, s) * s.Weight * ReuseJacobian(qOrigin, origin, s) * s.Count, s.Count, Random01(random)))
            from = i + 1u;
        places[i + 1u] = qOrigin;
        normals[i + 1u] = qn;
        counts[i + 1u] = s.Count;
    }

    // Each pixel counts by how likely it was to find this sample. A pixel that finds one at a grazing angle gives it a great
    // weight, which would light up a neighbour that faces it. Whether something stands between them and the sample is not
    // checked, which darkens the edges of indirect shadows a little.
    RtGiSample s = pick.Sample;
    float all = 0.0;
    for (uint i = 0u; i <= Neighbours; i++) all += counts[i] * Density(places[i], normals[i], s);
    float target = Target(origin, n, s);
    float weight = target > 0.0 && all > 0.0 ? pick.Sum / target * Density(places[from], normals[from], s) / all : 0.0;

    float3 toSample = s.Position - origin;
    float dist = length(toSample);
    // r3d_rt_final_gather found the pixel's own sample from here, or checked it.
    if (from != 0u && weight > 0.0 && dist > 0.02)
        weight *= TraceRtVisibility(SceneTlas, RtRecords, Push.RecordCount, Materials, origin, toSample / dist, 0.005,
            dist * 0.99 - 0.01, RT_MASK_ALL, RAY_FLAG_CULL_BACK_FACING_TRIANGLES);
    OutRawGather[tid.xy] = float4(s.Radiance * (Cosine(origin, n, s) * rcp(RtPi) * weight), dist);
}
