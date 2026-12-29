// Visibility buffer compute shading and normal/depth/motion emit for GpuGrass from the compact 40-byte blade pool.
import sundex;
import r3d_common;
import wind_field;
import grass_common;
import vis_work;
import vis_barycentrics;
#ifndef EMIT
import r3d_lighting;
import foliage_lighting;
import distant_lighting;
#endif

[[vk::binding(10, 0)]] StructuredBuffer<GrassPatch> Patches;
[[vk::binding(11, 0)]] ConstantBuffer<GrassDrawUniforms> GrassDraw;
#ifndef EMIT
[[vk::binding(16, 0)]] Sampler2DArray WorldHeight;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;
#endif
[[vk::binding(23, 0)]] StructuredBuffer<CompactGrassBlade> Blades;

#ifdef EMIT
[[vk::binding(24, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutNormalRoughness;
#ifdef MULTISAMPLED
[[vk::binding(31, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDominantDepth;
#endif
#else
[[vk::binding(24, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutColor;
#ifdef MULTISAMPLED
[[vk::binding(31, 0)]] RWStructuredBuffer<uint2> EdgePool;
#endif
#endif
[[vk::binding(25, 0)]] [[vk::image_format("rg16f")]] RWTexture2D<float2> OutVelocity;

#ifdef MULTISAMPLED
[SpecializationConstant] const bool Edges = false;
[[vk::binding(28, 0)]] Sampler2DMS<uint2> VisBuffer;
#else
static const bool Edges = false;
[[vk::binding(28, 0)]] Texture2D<uint2> VisBuffer;
#endif
[[vk::binding(29, 0)]] StructuredBuffer<uint> Worklist;
[[vk::binding(30, 0)]] StructuredBuffer<VisDispatch> Dispatches;

struct GrassVisPush
{
    float4x4 ViewProj;
};
[[vk::push_constant]] ConstantBuffer<GrassVisPush> VisPush;

float4 visGrassClip(float3 position)
{
    return mul(float4(position - Frame.CameraPosNear.xyz, 0.0), VisPush.ViewProj);
}

struct GrassVisVert
{
    float4 Clip;
    float3 WorldPos;
    float3 PrevWorldPos;
    float3 Normal;
    float2 Uv;
};

GrassVisVert evalNearVertex(GrassBlade b, uint localV, uint segments)
{
    uint row = localV >> 1u;
    float sideSign = (localV & 1u) == 0u ? -1.0 : 1.0;
    float t = float(row) * (1.0 / float(segments));

    float3 center, tanDir;
    evalGrassBezier(b.P0, b.P1, b.P2, t, center, tanDir);
    float halfW = grassBladeHalfWidth(b, t);
    float3 worldPos = center + b.side * (sideSign * halfW);

    float3 prevCenter, prevTanDir;
    evalGrassBezier(b.P0, b.prevP1, b.prevP2, t, prevCenter, prevTanDir);
    float3 prevWorldPos = prevCenter + b.side * (sideSign * halfW);

    GrassVisVert o;
    o.Clip = visGrassClip(worldPos);
    o.WorldPos = worldPos;
    o.PrevWorldPos = prevWorldPos;
#ifdef EMIT
    o.Normal = b.groundNormal;
    o.Uv = float2(0.0);
#else
    float3 rawFace = cross(b.side, tanDir);
    float rawFaceLenSq = dot(rawFace, rawFace);
    float3 faceN = rawFaceLenSq > 1e-8 ? rawFace * rsqrt(rawFaceLenSq) : float3(0.0, 1.0, 0.0);
    faceN.y = abs(faceN.y);
    float bladeSubpixel = 1.0 - smoothstep(0.75, 2.2, b.baseWidth * grassPixelsPerMeter(b.camDist));
    float farNormalBlend = max(smoothstep(18.0, 55.0, b.camDist), bladeSubpixel);
    float3 nearN = normalize(lerp(b.groundNormal, faceN, 0.22 + 0.28 * t) + b.side * (sideSign * 0.28 * (1.0 - bladeSubpixel)));
    float3 leanDir = normalize(b.P2 - b.P0 + float3(0.0, 0.01, 0.0));
    float3 farN = normalize(lerp(b.groundNormal, leanDir, 0.30 * t));
    o.Normal = normalize(lerp(nearN, farN, farNormalBlend));
    o.Uv = float2(sideSign, grassShadeAlong(b, t));
#endif
    return o;
}

GrassVisVert evalFarVertex(GrassBlade b, uint corner, float budget, uint bladeSlot)
{
    GrassBlade prevBlade = b;
    prevBlade.P1 = b.prevP1;
    prevBlade.P2 = b.prevP2;
    float3 worldPos = lod2BladeVertex(b, corner, budget, bladeSlot);
    float3 prevWorldPos = lod2BladeVertex(prevBlade, corner, budget, bladeSlot);
    float t = corner >= 2u ? 1.0 : 0.0;

    GrassVisVert o;
    o.Clip = visGrassClip(worldPos);
    o.WorldPos = worldPos;
    o.PrevWorldPos = prevWorldPos;
#ifdef EMIT
    o.Normal = b.groundNormal;
    o.Uv = float2(0.0);
#else
    float3 leanDir = normalize(b.P2 - b.P0 + float3(0.0, 0.01, 0.0));
    o.Normal = normalize(lerp(b.groundNormal, leanDir, 0.30 * t));
    o.Uv = float2((corner & 1u) == 0u ? -1.0 : 1.0, grassShadeAlong(b, t));
#endif
    return o;
}

[shader("compute")]
[numthreads(VisGroupSize, 1, 1)]
void computeMain(uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    VisDispatch work = Dispatches[VisGrass];
    uint item = (group.x + group.y * VisMaxGroups) * VisGroupSize + lane;
    if (item >= (Edges ? work.EdgeCount : work.Count)) return;
    uint packed = Worklist[Edges ? (work.EdgeFirst + item) * 2u : work.First + item];
    uint2 pixel = UnpackPixel(packed);
    float2 at = float2(pixel) + 0.5;
    bool coversMost = true;
#ifdef MULTISAMPLED
    uint surface = Edges ? Worklist[(work.EdgeFirst + item) * 2u + 1u] : 0u;
    coversMost = !Edges || surface >> 31u != 0u;
#ifdef EMIT
    if (!coversMost) return;
#endif
    uint samples = UnpackSamples(packed);
    at += VisSampleCentroid(samples);
    uint2 vis = VisBuffer.Load(int2(pixel), int(firstbitlow(samples)));
#else
    uint2 vis = VisBuffer.Load(int3(int2(pixel), 0));
#endif

    uint bucket = (vis.x >> 26u) & 3u;
    bool isFrontFace = (vis.x & VisGrassFront) != 0u;
    uint bladeIdx = vis.x & 0xFFFFFFu;
    uint triId = vis.y & 7u;

    float budget;
    uint bladeSlot;
    CompactGrassBlade cb = Blades[bucket * GrassVisBladeCapacity + bladeIdx];
    GrassPatch patch = Patches[bucket * GrassBucketCapacity + (cb.PatchSlotBudget & 0xFFFFu)];
    GrassBlade b = UnpackCompactGrassBlade(cb, patch, Frame.CameraPosNear.xyz, budget, bladeSlot);

    GrassVisVert v[3];
    if (bucket < 2u)
    {
        uint segments = bucket == 0u ? 3u : 2u;
        uint seg = triId >> 1u;
        uint vBase = seg * 2u;
        uint3 lv = (triId & 1u) == 0u ? uint3(vBase, vBase + 1u, vBase + 3u) : uint3(vBase, vBase + 3u, vBase + 2u);
        [unroll]
        for (uint k = 0u; k < 3u; k++) v[k] = evalNearVertex(b, lv[k], segments);
    }
    else
    {
        uint3 corners = (triId & 1u) == 0u ? uint3(0u, 1u, 3u) : uint3(0u, 3u, 2u);
        [unroll]
        for (uint k = 0u; k < 3u; k++) v[k] = evalFarVertex(b, corners[k], budget, bladeSlot);
    }

    Barycentrics bary = PixelBarycentrics(v[0].Clip, v[1].Clip, v[2].Clip, at, Frame.ScreenProj.xy, Frame.CameraPosNear.w);
    float3 worldPos = bary.At(v[0].WorldPos, v[1].WorldPos, v[2].WorldPos);
    float3 prevWorldPos = bary.At(v[0].PrevWorldPos, v[1].PrevWorldPos, v[2].PrevWorldPos);
    float4 curr = ViewClipNoJitter(worldPos);
    float4 prev = PrevViewClip(prevWorldPos);
    float2 velocity = (curr.xy / max(curr.w, 1e-4) - prev.xy / max(prev.w, 1e-4)) * float2(0.5, -0.5);

#ifdef EMIT
    OutNormalRoughness[pixel] = float4(normalize(b.groundNormal), 2.0 + 0.80);
    OutVelocity[pixel] = velocity;
#ifdef MULTISAMPLED
    OutDominantDepth[pixel] = bary.Depth;
#endif
#else
    float3 interpN = bary.At(v[0].Normal, v[1].Normal, v[2].Normal);
    float3 n = normalize(interpN);
    if (bucket < 2u)
    {
        float backfaceFade = 1.0 - smoothstep(10.0, 26.0, b.camDist);
        if (!isFrontFace && backfaceFade > 0.0) n = normalize(lerp(n, float3(0.0, 1.0, 0.0), 0.28 * backfaceFade));
    }

    float2 uv = bary.At(v[0].Uv, v[1].Uv, v[2].Uv);
    float2 duvdx = bary.ChangeX(v[0].Uv, v[1].Uv, v[2].Uv);
    float2 duvdy = bary.ChangeY(v[0].Uv, v[1].Uv, v[2].Uv);
    float ribWidth = (abs(duvdx.x) + abs(duvdy.x)) * 16.0;
    float2 dpx = bary.ChangeX(v[0].WorldPos.xz, v[1].WorldPos.xz, v[2].WorldPos.xz);
    float2 dpy = bary.ChangeY(v[0].WorldPos.xz, v[1].WorldPos.xz, v[2].WorldPos.xz);
    float footprint = max(length(dpx), length(dpy));

    PixelDerivatives pd;
    float3 plane = cross(v[1].WorldPos - v[0].WorldPos, v[2].WorldPos - v[0].WorldPos);
    float planeSq = dot(plane, plane);
    pd.PlaneNormal = planeSq > 1e-12 ? plane * rsqrt(planeSq) : n;
    pd.DepthWidth = bary.DepthWidth;
    pd.SpecularVariance = GeometricSpecularAaVariance(
        bary.ChangeX(v[0].Normal, v[1].Normal, v[2].Normal),
        bary.ChangeY(v[0].Normal, v[1].Normal, v[2].Normal));

    float4 meta = float4(b.lushness, b.bladeHash, b.trample, b.camDist);
    float4 meta2 = float4(b.dryness, b.clumpAo, b.biome, b.heightRatio);
    float distantSun = distantGroundSun(WorldHeight, VistaAtlas, worldPos, GrassDraw.terrainSeed, GrassDraw.vistaFeatures);
    float3 color = ShadeGrassWithDerivatives(n, uv, ribWidth, footprint, meta, meta2, worldPos,
        float4(float2(pixel) + 0.5, bary.Depth, 1.0), pd, GrassDraw.counts.w, distantSun, GrassDraw.seasonParams.x);

#ifdef MULTISAMPLED
    if (Edges)
    {
        EdgePool[surface & 0x7FFFFFFFu] = uint2(f32tof16(color.r) | f32tof16(color.g) << 16u, f32tof16(color.b));
        if (!coversMost) return;
    }
    else
#endif
    OutColor[pixel] = float4(color, 1.0);
    OutVelocity[pixel] = velocity;
#endif
}
