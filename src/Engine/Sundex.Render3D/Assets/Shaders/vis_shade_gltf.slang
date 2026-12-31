// Shades the glTF pixels of the visibility buffer as r3d_forward does, from vertices it fetches itself. With MULTISAMPLED,
// a pixel is shaded once in the middle, and in Edges each of its surfaces once, in the middle of the samples it covers.
// With EMIT, it only finds the normal, roughness, motion and depth of the surface that covers most of each pixel, for the
// passes before the shading. The shading takes them from there (ReusePrepassNR) instead of reading the normal map again.
import r3d_common;
import r3d_lighting;
import vis_common;
import vis_barycentrics;

[SpecializationConstant] const bool AlphaMask = false;
#ifdef EMIT
// Whether a late depth prepass can have put custom geometry in front of triangles whose ids are still in the buffer.
[SpecializationConstant] const bool LateCustomGeometry = false;
// Whether the shading needs SpecularVariance.
[SpecializationConstant] const bool KeepVariance = false;
[[vk::binding(15, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutNormalRoughness;
[[vk::binding(19, 0)]] [[vk::image_format("r16f")]] RWTexture2D<float> OutSpecularVariance;
#ifdef MULTISAMPLED
[[vk::binding(20, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDominantDepth;
#endif
#else
[SpecializationConstant] const bool ReusePrepassNR = false;
[[vk::binding(15, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutColor;
[[vk::binding(19, 0)]] Texture2D<float4> NormalRoughness;
[[vk::binding(20, 0)]] Texture2D<float> SpecularVariance;
#endif

#ifdef MULTISAMPLED
[SpecializationConstant] const bool Edges = false;
[[vk::binding(11, 0)]] Sampler2DMS<uint2> VisBuffer;
[[vk::binding(17, 0)]] StructuredBuffer<uint2> EdgeWorklist; // vis_compact_msaa
#ifndef EMIT
[[vk::binding(18, 0)]] RWStructuredBuffer<uint2> EdgePool;
#endif
#else
[[vk::binding(11, 0)]] Texture2D<uint2> VisBuffer;
[[vk::binding(12, 0)]] Texture2D<float> Depth;
#endif
[[vk::binding(13, 0)]] StructuredBuffer<uint> Worklist;
[[vk::binding(14, 0)]] StructuredBuffer<VisDispatch> Dispatches;
[[vk::binding(16, 0)]] [[vk::image_format("rg16f")]] RWTexture2D<float2> OutVelocity;

[shader("compute")]
[numthreads(VisGroupSize, 1, 1)]
void computeMain(uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    VisDispatch work = Dispatches[AlphaMask ? VisGltfAlphaMask : VisGltfOpaque];
    uint item = (group.x + group.y * VisMaxGroups) * VisGroupSize + lane;
#ifdef MULTISAMPLED
    if (item >= (Edges ? work.EdgeCount : work.Count)) return;
    uint2 surface = Edges ? EdgeWorklist[work.EdgeFirst + item] : uint2(Worklist[work.First + item], 0u);
    uint2 pixel = UnpackPixel(surface.x);
    uint samples = UnpackSamples(surface.x);
    float2 at = float2(pixel) + 0.5 + VisSampleCentroid(samples);
    uint2 vis = VisBuffer.Load(int2(pixel), int(firstbitlow(samples)));
    bool coversMost = !Edges || surface.y >> 31u != 0u;
#ifdef EMIT
    // ponytail: the other surfaces' items are read only to end here. Their own list would save that.
    if (!coversMost) return;
#endif
#else
    if (item >= work.Count) return;
    uint2 pixel = UnpackPixel(Worklist[work.First + item]);
    float2 at = float2(pixel) + 0.5;
    uint2 vis = VisBuffer.Load(int3(int2(pixel), 0));
    bool coversMost = true;
#endif
#ifdef EMIT
    bool known = false;
#else
    bool known = ReusePrepassNR && coversMost;
#endif

    VisTriangle t = LoadVisTriangle(vis);
    float4x4 world = LoadTransform(t.Instance);
    float4x4 prevWorld = LoadPrevTransform(t.Instance);
    MaterialRecord mat = Materials[t.Material];
    float3 position[3], prevPosition[3], normal[3];
    float4 clip[3], tangent[3];
    float2 uv[3];
    for (uint i = 0u; i < 3u; i++)
    {
        VertexAttributes a = t.Vertices[i].Attributes();
        position[i] = mul(float4(t.Vertices[i].Position(), 1.0), world).xyz;
        prevPosition[i] = mul(float4(t.Vertices[i].PrevPosition(), 1.0), prevWorld).xyz;
        // As ViewClip.
        clip[i] = mul(float4(position[i] - Frame.CameraPosNear.xyz, 0.0), VisGeo.ViewProj);
        normal[i] = TransformNormal(a.Normal, world);
        tangent[i] = TransformTangent(a.Tangent, world);
        uv[i] = a.Uv;
    }
    Barycentrics b = PixelBarycentrics(clip[0], clip[1], clip[2], at, Frame.ScreenProj.xy, Frame.CameraPosNear.w);
    // Of the pixel, not of where in it the surface is, as in fragment shaders.
#ifdef MULTISAMPLED
    float4 fragCoord = float4(float2(pixel) + 0.5, b.Depth, 1.0);
#else
    float4 fragCoord = float4(at, Depth.Load(int3(int2(pixel), 0)), 1.0);
#ifdef EMIT
    // As vis_classify_msaa's HiddenSamples. The geometry in front wrote its own normal here.
    if (LateCustomGeometry && fragCoord.z > b.Depth * 1.0001 + b.DepthWidth * 0.1) return;
#endif
#endif

    float3 worldPos = b.At(position[0], position[1], position[2]);
    float3 dpdxW = b.ChangeX(position[0], position[1], position[2]);
    float3 dpdyW = b.ChangeY(position[0], position[1], position[2]);
    float2 uvAt = b.At(uv[0], uv[1], uv[2]);
    float2 uvDx = b.ChangeX(uv[0], uv[1], uv[2]);
    float2 uvDy = b.ChangeY(uv[0], uv[1], uv[2]);
    float3 normalAt = b.At(normal[0], normal[1], normal[2]);
    float4 tangentAt = b.At(tangent[0], tangent[1], tangent[2]);
    Surface s;
    PixelDerivatives d;
    float materialAo = 1.0;
    float heightSunVis = 1.0;
#ifdef EMIT
    d.SpecularVariance = 0.0;
    bool needsVariance = KeepVariance;
    // Of the textures, only the normal, roughness, and ORM occlusion.
    mat.BaseColorTex = mat.EmissiveTex = NoTexture;
    s = LoadSurfaceGrad(mat, uvAt, uvDx, uvDy, normalAt, tangentAt, materialAo);
#else
    if (mat.HeightTex != NoTexture && mat.HeightDepth > 0.001)
    {
        heightSunVis = ApplyMeshHeightRelief(mat, uvAt, uvDx, uvDy, worldPos, dpdxW, dpdyW, normalAt, tangentAt, true);
        known = false;
    }
    bool needsVariance = !known;
    if (known)
    {
        s = LoadSurfaceGrad(mat, uvAt, uvDx, uvDy, NormalRoughness.Load(int3(int2(pixel), 0)), materialAo);
        d.SpecularVariance = SpecularVariance.Load(int3(int2(pixel), 0));
    }
    else
        s = LoadSurfaceGrad(mat, uvAt, uvDx, uvDy, normalAt, tangentAt, materialAo);
#endif
    if (needsVariance)
    {
        // The normals of the pixels to the right and below, if they showed this triangle too.
        // ponytail: without the decals' normals, which would take evaluating them for those pixels as well.
        d.SpecularVariance = GeometricSpecularAaVariance(
            MappedNormal(mat, UvGradient(uvAt + uvDx, uvDx, uvDy), normalAt + b.ChangeX(normal[0], normal[1], normal[2]),
                tangentAt + b.ChangeX(tangent[0], tangent[1], tangent[2])) - s.Normal,
            MappedNormal(mat, UvGradient(uvAt + uvDy, uvDx, uvDy), normalAt + b.ChangeY(normal[0], normal[1], normal[2]),
                tangentAt + b.ChangeY(tangent[0], tangent[1], tangent[2])) - s.Normal);
    }
    float3 plane = cross(position[1] - position[0], position[2] - position[0]);
    float planeSq = dot(plane, plane);
    d.PlaneNormal = planeSq > 0.0 ? plane * rsqrt(planeSq) : s.Normal;
    d.DepthWidth = b.DepthWidth;
    // Masked geometry shows both sides, and the back faces the other way.
    if (AlphaMask && !known && (vis.x & VisFrontFace) == 0u) s.Normal = -s.Normal;
#ifdef EMIT
    s.Roughness = WeatheredRoughness(s.Roughness, s.Metallic, mat.AlphaMode, s.Normal, worldPos, materialAo);
#else
    ApplySurfaceWeathering(s, mat, worldPos, materialAo, known);
#endif
    ApplyClusteredDecals(s, worldPos, fragCoord, dpdxW, dpdyW, known);

#ifdef EMIT
    OutNormalRoughness[pixel] = float4(s.Normal, s.Roughness);
    if (KeepVariance) OutSpecularVariance[pixel] = d.SpecularVariance;
#ifdef MULTISAMPLED
    OutDominantDepth[pixel] = b.Depth;
#endif
#else
    float3 v = normalize(Frame.CameraPosNear.xyz - worldPos);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    float3 color = Frame.Counts.y != 0u ? DebugShading(Frame.Counts.y, s, worldPos)
        : ShadeWithDerivatives(s, worldPos, fragCoord, v, sunL, (DirectSurfaceLighting)0, materialAo, d, 1.0, heightSunVis);
#ifdef MULTISAMPLED
    if (Edges)
    {
        EdgePool[surface.y & 0x7FFFFFFFu] = uint2(f32tof16(color.r) | f32tof16(color.g) << 16u, f32tof16(color.b));
        // The pixel moves as the surface that covers most of it.
        if (!coversMost) return;
    }
    else
#endif
    OutColor[pixel] = float4(color, 1.0);
    if (known) return;
#endif

    float4 curr = ViewClipNoJitter(worldPos);
    float4 prev = PrevViewClip(b.At(prevPosition[0], prevPosition[1], prevPosition[2]));
    OutVelocity[pixel] = (curr.xy / max(curr.w, 1e-4) - prev.xy / max(prev.w, 1e-4)) * float2(0.5, -0.5);
}
