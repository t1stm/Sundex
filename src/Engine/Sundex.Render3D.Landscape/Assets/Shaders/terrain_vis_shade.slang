// Shades the terrain's pixels of the visibility buffer as terrain_forward does, from vertices it works out itself. MULTISAMPLED
// and EMIT are as in vis_shade_gltf.
#define VIS 1
#include "terrain_forward.slang"
import vis_work;
import vis_barycentrics;

// Together with what terrain_forward names, these are 31 bindings. A set of push descriptors may be no larger than 32.
#ifdef EMIT
[[vk::binding(15, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutNormalRoughness;
#ifdef MULTISAMPLED
[[vk::binding(31, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDominantDepth;
#endif
#else
[SpecializationConstant] const bool ReusePrepassNR = false;
[[vk::binding(15, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutColor;
#ifdef MULTISAMPLED
[[vk::binding(31, 0)]] RWStructuredBuffer<uint2> EdgePool;
#endif
#endif
[[vk::binding(20, 0)]] [[vk::image_format("rg16f")]] RWTexture2D<float2> OutVelocity;

#ifdef MULTISAMPLED
[SpecializationConstant] const bool Edges = false;
[[vk::binding(28, 0)]] Sampler2DMS<uint2> VisBuffer;
#else
static const bool Edges = false;
[[vk::binding(28, 0)]] Texture2D<uint2> VisBuffer;
#endif
[[vk::binding(29, 0)]] StructuredBuffer<uint> Worklist; // with Edges, vis_compact_msaa's, two entries per surface
[[vk::binding(30, 0)]] StructuredBuffer<VisDispatch> Dispatches;

struct TerrainVisPush
{
    float4x4 ViewProj; // sundex.View's, which is only there in render passes
};
[[vk::push_constant]] ConstantBuffer<TerrainVisPush> VisPush; // r3d_common has a Push

// Reconstructs the three triangle vertex normals, sharing the two coincident midpoint taps on level >= 1.
void groundTriangleNormals(Sampler2DArray heights, float2 xz0, float2 xz1, float2 xz2, float3 morphs, uint level, bool upper, bool clamped,
    out float3 n0, out float3 n1, out float3 n2)
{
    if (level >= 1u && !clamped)
    {
        float texelSize = 0.5 * float(1u << level);
        float twoEps = 2.0 * texelSize;
        float du = InvClipmapTexSize;
        float layer = float(level);
        if (upper)
        {
            float2 uv0 = (xz0 / texelSize + 0.5) * InvClipmapTexSize;
            float2 uv1 = uv0 + float2(2.0 * du, 0.0);
            float2 uv2 = uv1 - float2(0.0, 2.0 * du);
            float hCD = heights.SampleLevel(float3(uv0.x + du, uv0.y, layer), 0.0).r;
            float hDB = heights.SampleLevel(float3(uv1.x, uv1.y - du, layer), 0.0).r;
            n0 = normalize(float3(heights.SampleLevel(float3(uv0.x - du, uv0.y, layer), 0.0).r - hCD, twoEps,
                heights.SampleLevel(float3(uv0.x, uv0.y - du, layer), 0.0).r - heights.SampleLevel(float3(uv0.x, uv0.y + du, layer), 0.0).r));
            n1 = normalize(float3(hCD - heights.SampleLevel(float3(uv1.x + du, uv1.y, layer), 0.0).r, twoEps,
                hDB - heights.SampleLevel(float3(uv1.x, uv1.y + du, layer), 0.0).r));
            n2 = normalize(float3(heights.SampleLevel(float3(uv2.x - du, uv2.y, layer), 0.0).r - heights.SampleLevel(float3(uv2.x + du, uv2.y, layer), 0.0).r, twoEps,
                heights.SampleLevel(float3(uv2.x, uv2.y - du, layer), 0.0).r - hDB));
        }
        else
        {
            float2 uv2 = (xz2 / texelSize + 0.5) * InvClipmapTexSize;
            float2 uv0 = uv2 + float2(0.0, 2.0 * du);
            float2 uv1 = uv2 + float2(2.0 * du, 0.0);
            float hCA = heights.SampleLevel(float3(uv2.x, uv2.y + du, layer), 0.0).r;
            float hAB = heights.SampleLevel(float3(uv2.x + du, uv2.y, layer), 0.0).r;
            n0 = normalize(float3(heights.SampleLevel(float3(uv0.x - du, uv0.y, layer), 0.0).r - heights.SampleLevel(float3(uv0.x + du, uv0.y, layer), 0.0).r, twoEps,
                hCA - heights.SampleLevel(float3(uv0.x, uv0.y + du, layer), 0.0).r));
            n1 = normalize(float3(hAB - heights.SampleLevel(float3(uv1.x + du, uv1.y, layer), 0.0).r, twoEps,
                heights.SampleLevel(float3(uv1.x, uv1.y - du, layer), 0.0).r - heights.SampleLevel(float3(uv1.x, uv1.y + du, layer), 0.0).r));
            n2 = normalize(float3(heights.SampleLevel(float3(uv2.x - du, uv2.y, layer), 0.0).r - hAB, twoEps,
                heights.SampleLevel(float3(uv2.x, uv2.y - du, layer), 0.0).r - hCA));
        }
        if (level < ClipmapLevels - 1u)
        {
            if (morphs.x > 0.001) n0 = normalize(lerp(n0, sampleClipmapNormal(heights, xz0, level + 1u), morphs.x));
            if (morphs.y > 0.001) n1 = normalize(lerp(n1, sampleClipmapNormal(heights, xz1, level + 1u), morphs.y));
            if (morphs.z > 0.001) n2 = normalize(lerp(n2, sampleClipmapNormal(heights, xz2, level + 1u), morphs.z));
        }
    }
    else
    {
        n0 = groundVertexNormal(heights, xz0, level, morphs.x);
        n1 = groundVertexNormal(heights, xz1, level, morphs.y);
        n2 = groundVertexNormal(heights, xz2, level, morphs.z);
    }
}

[shader("compute")]
[numthreads(VisGroupSize, 1, 1)]
void computeMain(uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    VisDispatch work = Dispatches[VisTerrain];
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

    TerrainTileGpu tile = Tiles[vis.x & 0xFFFFFFu];
    uint level = uint(tile.originStepLevel.w + 0.5);
    bool clamped = (DrawInfo.LevelFlags & LevelFlagVoidOutside) != 0u;
    bool hasGroundEdits = (DrawInfo.LevelFlags & LevelFlagHasGroundEdits) != 0u;
    bool stepRelief = tile.originStepLevel.z < 1.0;
    // As the mesh groups of terrain_depth.
    uint quad = vis.y >> 1u;
    uint qx = quad & 7u;
    uint qz = quad >> 3u;
    bool upper = (vis.y & 1u) == 0u;
    uint2 corners[3] = {
        uint2(qx, qz + 1u),
        upper ? uint2(qx + 1u, qz + 1u) : uint2(qx + 1u, qz),
        upper ? uint2(qx + 1u, qz) : uint2(qx, qz)
    };
    GroundVertex v[3];
    float4 clip[3];
    [unroll]
    for (uint i = 0u; i < 3u; i++)
    {
        // Only relief tiles (step < 1) need vertex normals during position reconstruction; others defer or reuse prepass normals.
        v[i] = groundVertex(HeightAtlas, SurfaceMaterials, tile.originStepLevel.xy, corners[i],
            tile.originStepLevel.z, level, tile.ringOriginExtent.xy, tile.ringOriginExtent.z,
            clamped, DrawInfo.LevelBounds, DrawInfo.Relief, stepRelief);
        // As ViewClip.
        clip[i] = mul(float4(v[i].Position - Frame.CameraPosNear.xyz, 0.0), VisPush.ViewProj);
    }
    Barycentrics b = PixelBarycentrics(clip[0], clip[1], clip[2], at, Frame.ScreenProj.xy, Frame.CameraPosNear.w);

    GroundPoint p;
    // Of the pixel, not of where in it the surface is, as in fragment shaders.
    p.Pos = float4(float2(pixel) + 0.5, b.Depth, 1.0);
    p.WorldPos = b.At(v[0].Position, v[1].Position, v[2].Position);
    p.Level = level;
    p.Morph = dot(b.Weights, float3(v[0].Morph, v[1].Morph, v[2].Morph));

#ifdef EMIT
    if (!stepRelief)
    {
        groundTriangleNormals(HeightAtlas, v[0].Position.xz, v[1].Position.xz, v[2].Position.xz,
            float3(v[0].Morph, v[1].Morph, v[2].Morph), level, upper, clamped, v[0].Normal, v[1].Normal, v[2].Normal);
    }
    p.Normal = b.At(v[0].Normal, v[1].Normal, v[2].Normal);
    p.Dx = hasGroundEdits ? b.ChangeX(v[0].Position, v[1].Position, v[2].Position) : float3(0.0);
    p.Dy = hasGroundEdits ? b.ChangeY(v[0].Position, v[1].Position, v[2].Position) : float3(0.0);
    float4 curr = ViewClipNoJitter(p.WorldPos);
    float4 prev = PrevViewClip(p.WorldPos);
    float2 velocity = (curr.xy / max(curr.w, 1e-4) - prev.xy / max(prev.w, 1e-4)) * float2(0.5, -0.5);

    OutNormalRoughness[pixel] = groundNormalRoughness(SurfaceMaterials, p.WorldPos, normalize(p.Normal), level, p.Morph, p.Dx, p.Dy,
        DrawInfo.Season, DrawInfo.SnowLine, hasGroundEdits);
    OutVelocity[pixel] = velocity;
#ifdef MULTISAMPLED
    OutDominantDepth[pixel] = b.Depth;
#endif
#else
    bool known = ReusePrepassNR && coversMost;
    p.Dx = b.ChangeX(v[0].Position, v[1].Position, v[2].Position);
    p.Dy = b.ChangeY(v[0].Position, v[1].Position, v[2].Position);
    p.Paint = hasGroundEdits ? paintAt(p.WorldPos, min(level, ClipmapLevels - 1u), p.Morph) : (GroundPaint)0;

    bool reuseNormal = known && !stepRelief;
    if (reuseNormal && hasGroundEdits && p.Paint.Total > 0.0005 && length(p.WorldPos - Frame.CameraPosNear.xyz) < Frame.RtFgFadeEnd)
    {
        [unroll]
        for (int k = 0; k < 3; k++)
        {
            if (p.Paint.Weights[k] > 0.0)
            {
                SurfaceMaterialGpu m = SurfaceMaterials[p.Paint.Ids[k]];
                if (m.Variant == VariantTextured && m.NormalTexIdx != NoTexture)
                    reuseNormal = false;
            }
        }
    }

    if (reuseNormal)
    {
        p.Normal = sxTextures[NonUniformResourceIndex(Frame.RtNormalRoughnessTex)].Load(int3(int2(pixel), 0)).xyz;
        p.Pixel.SpecularVariance = 0.0;
    }
    else
    {
        if (!stepRelief)
        {
            groundTriangleNormals(HeightAtlas, v[0].Position.xz, v[1].Position.xz, v[2].Position.xz,
                float3(v[0].Morph, v[1].Morph, v[2].Morph), level, upper, clamped, v[0].Normal, v[1].Normal, v[2].Normal);
        }
        p.Normal = b.At(v[0].Normal, v[1].Normal, v[2].Normal);
        // ponytail: of the ground's shape only. That of the finished normal would take shading the pixels next to this one too.
        p.Pixel.SpecularVariance = GeometricSpecularAaVariance(b.ChangeX(v[0].Normal, v[1].Normal, v[2].Normal),
            b.ChangeY(v[0].Normal, v[1].Normal, v[2].Normal));
    }

    float3 plane = cross(v[1].Position - v[0].Position, v[2].Position - v[0].Position);
    float planeSq = dot(plane, plane);
    p.Pixel.PlaneNormal = planeSq > 0.0 ? plane * rsqrt(planeSq) : normalize(p.Normal);
    p.Pixel.DepthWidth = b.DepthWidth;
    float3 color = shadeGround(p);
#ifdef MULTISAMPLED
    if (Edges)
    {
        EdgePool[surface & 0x7FFFFFFFu] = uint2(f32tof16(color.r) | f32tof16(color.g) << 16u, f32tof16(color.b));
        // The pixel moves as the surface that covers most of it.
        if (!coversMost) return;
    }
    else
#endif
    OutColor[pixel] = float4(color, 1.0);
    if (known) return;

    float4 curr = ViewClipNoJitter(p.WorldPos);
    float4 prev = PrevViewClip(p.WorldPos);
    OutVelocity[pixel] = (curr.xy / max(curr.w, 1e-4) - prev.xy / max(prev.w, 1e-4)) * float2(0.5, -0.5);
#endif
}
