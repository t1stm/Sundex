// Shades the trees' stems in the visibility buffer as tree_stem_forward does, from vertices it works out itself. MULTISAMPLED
// and EMIT are as in vis_shade_gltf.
#define VIS 1
#include "tree_stem_forward.slang"
import vis_work;
import vis_barycentrics;

#ifdef EMIT
[[vk::binding(15, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutNormalRoughness;
#ifdef MULTISAMPLED
[[vk::binding(31, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDominantDepth;
#endif
#else
[[vk::binding(15, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutColor;
#ifdef MULTISAMPLED
[[vk::binding(31, 0)]] RWStructuredBuffer<uint2> EdgePool;
#endif
#endif
[[vk::binding(21, 0)]] [[vk::image_format("rg16f")]] RWTexture2D<float2> OutVelocity;

#ifdef MULTISAMPLED
[SpecializationConstant] const bool Edges = false;
[[vk::binding(28, 0)]] Sampler2DMS<uint2> VisBuffer;
#else
static const bool Edges = false;
[[vk::binding(28, 0)]] Texture2D<uint2> VisBuffer;
#endif
[[vk::binding(29, 0)]] StructuredBuffer<uint> Worklist; // with Edges, vis_compact_msaa's, two entries per surface
[[vk::binding(30, 0)]] StructuredBuffer<VisDispatch> Dispatches;

struct StemVisPush
{
    float4x4 ViewProj; // sundex.View's, which is only there in render passes
};
[[vk::push_constant]] ConstantBuffer<StemVisPush> VisPush; // r3d_common has a Push

// As ViewClip.
float4 VisStemClip(float3 position) { return mul(float4(position - Frame.CameraPosNear.xyz, 0.0), VisPush.ViewProj); }

[shader("compute")]
[numthreads(VisGroupSize, 1, 1)]
void computeMain(uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    VisDispatch work = Dispatches[VisTreeStem];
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

    StemSegmentRecord seg = Segments[vis.x & 0xFFFFFFu];
    TreeSpeciesGpu species = Species[UnpackSpecies(seg.Meta)];
    bool relief = (vis.x & VisStemRelief) != 0u;
    // As the mesh groups and instances of tree_stem_depth.
    StemTube tube = CameraStemTube(seg, relief, TreeDraw);
    uint3 corners;
    if ((vis.x & VisStemGrid) != 0u)
    {
        tube.FitGrid();
        StemTube grid = tube;
        grid.PatchSides = GridSides;
        corners = StemTubeTriangle(grid, vis.y);
        corners = uint3(tube.GridVertex(corners.x, GridSides), tube.GridVertex(corners.y, GridSides), tube.GridVertex(corners.z, GridSides));
    }
    else
    {
        tube.SelectPatch(vis.y >> 7u);
        corners = StemTubeTriangle(tube, vis.y & 0x7Fu);
    }
    StemForwardVertex v0 = tubeVertex(seg, tube, corners.x, relief, species);
    StemForwardVertex v1 = tubeVertex(seg, tube, corners.y, relief, species);
    StemForwardVertex v2 = tubeVertex(seg, tube, corners.z, relief, species);
    Barycentrics b = PixelBarycentrics(v0.Pos, v1.Pos, v2.Pos, at, Frame.ScreenProj.xy, Frame.CameraPosNear.w);

    float3 normal = b.At(v0.Normal, v1.Normal, v2.Normal);
    float3 tangent = b.At(v0.Tangent, v1.Tangent, v2.Tangent);
    float3 barkCoord = b.At(v0.BarkCoord, v1.BarkCoord, v2.BarkCoord);
    float2 barkDx = b.ChangeX(v0.BarkCoord.xy, v1.BarkCoord.xy, v2.BarkCoord.xy);
    float2 barkDy = b.ChangeY(v0.BarkCoord.xy, v1.BarkCoord.xy, v2.BarkCoord.xy);
    float2 velocity = stemVelocity(b.At(v0.CurrClip, v1.CurrClip, v2.CurrClip), b.At(v0.PrevClip, v1.PrevClip, v2.PrevClip));

#ifdef EMIT
    OutNormalRoughness[pixel] = StemNormalRoughness(species, seg.Meta, seg.SeedHash, b.At(v0.Drawn, v1.Drawn, v2.Drawn), normal, tangent,
        barkCoord, barkDx, barkDy, TreeDraw.Season);
    OutVelocity[pixel] = velocity;
#ifdef MULTISAMPLED
    OutDominantDepth[pixel] = b.Depth;
#endif
#else
    StemPixel p;
    // Of the pixel, not of where in it the surface is, as in fragment shaders.
    p.Pos = float4(float2(pixel) + 0.5, b.Depth, 1.0);
    p.WorldPos = b.At(v0.WorldPos, v1.WorldPos, v2.WorldPos);
    p.Normal = normal;
    p.Tangent = tangent;
    p.BarkCoord = barkCoord;
    p.PixelSize = abs(barkDx) + abs(barkDy);
    float2 repeats = BarkRepeats(species, seg.Meta); // BarkUv's scale
    p.BarkUvDx = barkDx * repeats;
    p.BarkUvDy = barkDy * repeats;
    p.Meta = seg.Meta;
    p.SeedHash = seg.SeedHash;
    p.RestPos = b.At(v0.RestPos, v1.RestPos, v2.RestPos);
    float3 plane = cross(v1.WorldPos - v0.WorldPos, v2.WorldPos - v0.WorldPos);
    float planeSq = dot(plane, plane);
    p.Pixel.PlaneNormal = planeSq > 0.0 ? plane * rsqrt(planeSq) : normalize(normal);
    p.Pixel.DepthWidth = b.DepthWidth;
    // ponytail: of the tube's shape only. That of the finished normal would take shading the pixels next to this one too.
    p.Pixel.SpecularVariance = GeometricSpecularAaVariance(b.ChangeX(v0.Normal, v1.Normal, v2.Normal), b.ChangeY(v0.Normal, v1.Normal, v2.Normal));
    float3 color = shadeStem(p);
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
    OutVelocity[pixel] = velocity;
#endif
}
