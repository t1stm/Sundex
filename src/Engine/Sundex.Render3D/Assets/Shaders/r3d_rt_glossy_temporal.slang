// Averages r3d_rt_glossy over time. A reflection doesn't stick to the surface but lies behind it, so its history comes from
// where the reflected thing was on screen, and from where the surface was if that fails. The result goes through
// r3d_rt_denoise_atrous, which reads OutColor's variance and OutMoments' w.
import r3d_rt_gather_common;
import r3d_rt_light_changes;

struct GlossyTemporalInfo
{
    float4x4 InvViewProj;
    float4x4 PrevViewProj;
    float4x4 PrevInvViewProj;
    float4 CameraPos;     // w = the angle of a full pixel, in radians
    uint2 FullSize;
    uint2 TraceSize;
    uint FrameIndex;
    uint PrevFrameIndex;
    uint HalfRes;
    uint HistoryValid;
    float MaxHistory;     // in frames
    float DeltaTime;
    float InvExposure;    // scene radiance that displays as 1
    uint Pad;
};
[[vk::binding(1, 0)]] ConstantBuffer<GlossyTemporalInfo> Info;
[[vk::binding(2, 0)]] Sampler2D RawTex;
[[vk::binding(3, 0)]] Texture2D<uint2> DepthNormalTex;
[[vk::binding(4, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(5, 0)]] Sampler2D PrevColorTex;
[[vk::binding(6, 0)]] Sampler2D PrevMomentsTex;
[[vk::binding(7, 0)]] Texture2D<uint2> PrevDepthNormalTex;
[[vk::binding(8, 0)]] RWTexture2D<float4> OutColor;   // rgb, variance
[[vk::binding(9, 0)]] RWTexture2D<float4> OutMoments; // luminance, its square, frames, how far neighbours may blend: 2 is all
[[vk::binding(10, 0)]] ConstantBuffer<RtLightChanges> Changes;
[[vk::binding(11, 0)]] StructuredBuffer<uint> ActiveTiles;

static const uint MaxTileGroupsX = 65535u;

float3 PlaceOf(int2 px, float depth, uint frame, float4x4 invViewProj)
{
    return RtGatherWorldPos(RtGatherFullPixel(px, frame, Info.HalfRes != 0u, Info.FullSize), depth, Info.FullSize, invViewProj);
}

// What the last frame had where target is seen, as far as it lies on the plane through p.
bool History(float3 target, float3 p, float3 n, float reach, out float4 color, out float3 moments)
{
    color = float4(0.0);
    moments = float3(0.0);
    float4 clip = mul(float4(target, 1.0), Info.PrevViewProj);
    if (Info.HistoryValid == 0u || clip.w <= 1e-5) return false;
    float2 prevUv = float2(clip.x, -clip.y) / clip.w * 0.5 + 0.5;
    if (any(prevUv <= 0.0) || any(prevUv >= 1.0)) return false;
    // The pixels that the previous frame traced, which half resolution moves around within its 2x2 blocks.
    float2 at = prevUv * float2(Info.FullSize) - 0.5;
    if (Info.HalfRes != 0u) at = (at - float2(RtGatherOffset(Info.PrevFrameIndex))) * 0.5;
    int2 base = int2(floor(at));
    float2 f = at - float2(base);
    float sum = 0.0;
    for (uint i = 0u; i < 4u; i++)
    {
        int2 corner = int2(int(i & 1u), int(i >> 1u));
        int2 q = base + corner;
        if (any(q < 0) || any(q >= int2(Info.TraceSize))) continue;
        uint2 dn = PrevDepthNormalTex.Load(int3(q, 0));
        float qDepth = asfloat(dn.y);
        if (qDepth <= 1e-6 || dot(UnpackRtNormal(dn.x), n) < 0.95) continue;
        if (abs(dot(PlaceOf(q, qDepth, Info.PrevFrameIndex, Info.PrevInvViewProj) - p, n)) > reach) continue;
        float w = (corner.x == 1 ? f.x : 1.0 - f.x) * (corner.y == 1 ? f.y : 1.0 - f.y);
        color += PrevColorTex.Load(int3(q, 0)) * w;
        moments += PrevMomentsTex.Load(int3(q, 0)).xyz * w;
        sum += w;
    }
    if (sum < 0.05) return false;
    color /= sum;
    moments /= sum;
    return true;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 gtid : SV_GroupThreadID)
{
    uint tileIdx = groupId.y * MaxTileGroupsX + groupId.x;
    if (tileIdx >= ActiveTiles[3]) return;
    uint packedTile = ActiveTiles[4u + tileIdx];
    uint2 tid = uint2(packedTile & 0xFFFFu, packedTile >> 16u) * 8u + gtid.xy;
    if (any(tid >= Info.TraceSize)) return;
    int2 px = int2(tid);
    uint2 dn = DepthNormalTex.Load(int3(px, 0));
    float depth = asfloat(dn.y);
    if (depth <= 1e-6)
    {
        OutColor[tid] = float4(0.0);
        OutMoments[tid] = float4(0.0);
        return;
    }
    float3 n = UnpackRtNormal(dn.x);
    float3 p = PlaceOf(px, depth, Info.FrameIndex, Info.InvViewProj);
    float3 toSurface = p - Info.CameraPos.xyz;
    float dist = length(toSurface);
    float roughness = NormalRoughnessTex.Load(
        int3(RtGatherFullPixel(px, Info.FrameIndex, Info.HalfRes != 0u, Info.FullSize), 0)).w;
    float4 raw = RawTex.Load(int3(px, 0));

    float reach = max(0.03, 0.01 * dist);
    float3 sum = float3(0.0), sumSq = float3(0.0);
    float nbSumL = 0.0, nbSumL2 = 0.0, nbMaxL = 0.0, nbCount = 0.0;
    float sumDistance = 0.0, count = 0.0;
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            int2 q = px + int2(x, y);
            if (any(q < 0) || any(q >= int2(Info.TraceSize))) continue;
            uint2 qdn = DepthNormalTex.Load(int3(q, 0));
            float qDepth = asfloat(qdn.y);
            if (qDepth <= 1e-6 || dot(UnpackRtNormal(qdn.x), n) < 0.95) continue;
            if (abs(dot(PlaceOf(q, qDepth, Info.FrameIndex, Info.InvViewProj) - p, n)) > reach) continue;
            float4 c = RawTex.Load(int3(q, 0));
            float3 cr = max(c.rgb, float3(0.0));
            sum += cr;
            sumSq += cr * cr;
            sumDistance += rcp(max(c.a, 0.01)); // the nearest counts most, as its parallax is what one sees go wrong
            count += 1.0;
            if (x != 0 || y != 0)
            {
                float ql = RtGatherLuma(cr);
                nbSumL += ql;
                nbSumL2 += ql * ql;
                nbMaxL = max(nbMaxL, ql);
                nbCount += 1.0;
            }
        }
    }
    float3 mean = sum / count;
    float3 deviation = sqrt(max(sumSq / count - mean * mean, float3(0.0)));
    float hitDistance = count / sumDistance;

    // A rough surface's picture lies nearer than the hit, and at 0.6 nearly on it.
    float rough = saturate((roughness - 0.1) / 0.5);
    float behind = hitDistance * (1.0 - rough * rough);
    float4 before;
    float3 beforeMoments;
    bool known = History(p + toSurface / dist * behind, p, n, reach, before, beforeMoments)
        || History(p, p, n, reach, before, beforeMoments);

    // Local-luminance firefly suppression on raw 1-spp glossy rays (tight when settled, generous on fresh light jumps).
    float heldFrames = RtLightChangeFrames(Changes, p, 8.0, Info.DeltaTime);
    bool settled = known && heldFrames >= 3.0 && beforeMoments.z >= 3.0;
    float nbMeanL = nbCount > 0.0 ? nbSumL / nbCount : RtGatherLuma(mean);
    float trimmedMeanL = nbCount >= 3.0 ? (nbSumL - nbMaxL) / (nbCount - 1.0) : nbMeanL;
    float nbStdL = nbCount > 0.0 ? sqrt(max(nbSumL2 / nbCount - nbMeanL * nbMeanL, 0.0)) : RtGatherLuma(deviation);
    float refL = settled ? max(RtGatherLuma(before.rgb), trimmedMeanL) : trimmedMeanL;
    float displayUnit = max(Info.InvExposure, 1e-4);
    float maxL = max(refL * (settled ? 4.0 : 6.0) + nbStdL * (settled ? 3.0 : 4.0) + (settled ? 0.005 : 1.0) * displayUnit,
        (settled ? 0.01 : 2.0) * displayUnit);
    float rawL = RtGatherLuma(max(raw.rgb, float3(0.0)));
    float3 rawColor = max(raw.rgb, float3(0.0));
    if (rawL > maxL) rawColor *= maxL / max(rawL, 1e-5);

    float luma = RtGatherLuma(rawColor);
    float3 color = rawColor;
    float2 moments = float2(luma, luma * luma);
    float frames = 1.0;
    if (known)
    {
        frames = min(beforeMoments.z + 1.0, min(Info.MaxHistory, heldFrames));
        float alpha = rcp(max(frames, 1.0));
        // What the neighbourhood doesn't show any more is gone, like something that moved in the reflection.
        float3 held = clamp(before.rgb, mean - 3.0 * deviation - 0.08 * displayUnit, mean + 3.0 * deviation + 0.08 * displayUnit);
        color = lerp(lerp(before.rgb, held, 0.5), rawColor, alpha);
        moments = lerp(beforeMoments.xy, moments, max(alpha, 0.12));
    }
    float variance = max(moments.y - moments.x * moments.x, 0.0);
    float meanLuma = RtGatherLuma(mean);
    if (frames < 4.0) variance = max(variance, RtGatherLuma(deviation * deviation) + (frames < 2.0 ? 0.25 * meanLuma * meanLuma : 0.0));

    // The surface's lobe covers this many traced pixels, which is how much its neighbours show the same.
    float lobe = hitDistance * roughness * roughness / ((dist + hitDistance) * Info.CameraPos.w * (Info.HalfRes != 0u ? 2.0 : 1.0));
    OutColor[tid] = float4(max(color, 0.0), min(variance, 64.0));
    OutMoments[tid] = float4(moments, frames, 2.0 * saturate(lobe / 8.0));
}
