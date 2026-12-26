// Reflections of what's on screen in smooth surfaces, without ray tracing: walks the mirrored ray through ssr_depth's
// pyramid, cell by cell (after FidelityFX SSSR, MIT, see LICENSE-ffx-sssr.txt), and takes the last frame's colour there,
// blurred by the surface's roughness. One ray per pixel in the mirror direction, so the result holds no noise.
import r3d_common;
import r3d_xegtao;

struct SsrInfo
{
    float2 NdcToViewMul;     // XeGTAO's view space: x right, y up, z away from the camera
    float2 NdcToViewAdd;
    uint2 FullSize;
    uint2 PyramidSize;       // of mip 0
    float MaxDistance;       // meters a ray goes
    float Thickness;         // meters behind a surface at which a ray still counts as hitting it
    float MaxRoughness;
    uint HistoryValid;
};
[[vk::binding(10, 0)]] ConstantBuffer<SsrInfo> Info;
[[vk::binding(11, 0)]] Sampler2D Depth;
[[vk::binding(12, 0)]] Sampler2D NormalRoughness;
[[vk::binding(13, 0)]] Sampler2D Pyramid;
[[vk::binding(14, 0)]] Sampler2D SceneColor;       // scene_color_history
[[vk::binding(15, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutReflection; // rgb, how much of the reflection it is

static const uint MaxSteps = 32u;
static const int TopLevel = 4;

float3 ViewPosition(float2 pixel, float depth)
{
    return float3((Info.NdcToViewMul * (pixel / float2(Info.FullSize)) + Info.NdcToViewAdd) * depth, depth);
}

// In texels of the pyramid's mip 0, and reversed-Z depth: both change linearly along a ray's picture.
float3 ToScreen(float3 view)
{
    float2 uv = (view.xy / view.z - Info.NdcToViewAdd) / Info.NdcToViewMul;
    return float3(uv * float2(Info.FullSize) * 0.5, Frame.CameraPosNear.w / view.z);
}

float3 ViewToWorld(float3 v) { return mul((float3x3)Frame.ViewMatrix, float3(v.xy, -v.z)); }
float3 WorldToView(float3 w) { float3 v = mul(w, (float3x3)Frame.ViewMatrix); return float3(v.xy, -v.z); }

// Where the ray hits, in ToScreen's units, or z = 0 where it hits nothing on screen.
float3 March(float3 start, float3 dir)
{
    float2 inverse = 1.0 / select(abs(dir.xy) > 1e-6, dir.xy, float2(1e-6));
    float2 ahead = select(inverse > 0.0, float2(1.0), float2(0.0));
    float2 screen = float2(Info.FullSize) * 0.5;
    float2 edges = (ahead * screen - start.xy) * inverse;
    float end = min(1.0, min(edges.x, edges.y));
    float nudge = 0.02 * min(abs(inverse.x), abs(inverse.y)); // past a cell's edge, in texels along the main axis

    float2 first = (floor(start.xy) + ahead - start.xy) * inverse;
    float t = min(first.x, first.y) + nudge;
    int level = 0;
    for (uint i = 0u; i < MaxSteps && t < end; i++)
    {
        float3 p = start + dir * t;
        int2 cell = int2(p.xy) >> level;
        float surface = Pyramid.Load(int3(cell, level)).r;
        float2 exits = ((float2(cell) + ahead) * float(1u << level) - start.xy) * inverse;
        float exit = max(min(exits.x, exits.y), t) + nudge;
        // How far the ray stays in front of the nearest thing in the cell. Reversed-Z: in front means a larger depth.
        float reach = dir.z < 0.0 ? (surface - start.z) / dir.z : (p.z > surface ? exit : t);
        if (reach >= exit)
        {
            t = exit;
            level = min(level + 1, TopLevel);
            continue;
        }
        t = max(t, reach);
        if (level > 0)
        {
            level--;
            continue;
        }
        float near = Frame.CameraPosNear.w;
        float surfaceDepth = near / max(surface, 1e-7);
        float behind = near / max(start.z + dir.z * t, 1e-7) - surfaceDepth;
        if (behind <= Info.Thickness + 0.02 * surfaceDepth) return float3(start.xy + dir.xy * t, surface);
        t = exit; // the ray passes behind it
    }
    return float3(0.0);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Info.FullSize)) return;
    OutReflection[tid.xy] = float4(0.0);
    float depth = Depth.Load(int3(int2(tid.xy), 0)).r;
    float4 nr = NormalRoughness.Load(int3(int2(tid.xy), 0));
    // Foliage has 1 or 2 added to its roughness.
    if (Info.HistoryValid == 0u || depth <= 1e-6 || nr.w >= Info.MaxRoughness || dot(nr.xyz, nr.xyz) < 1e-4) return;

    float near = Frame.CameraPosNear.w;
    float3 position = ViewPosition(float2(tid.xy) + 0.5, near / depth);
    float3 normal = WorldToView(normalize(nr.xyz));
    float3 ray = reflect(normalize(position), normal);
    // The pyramid holds the nearest depth of 2x2 pixels, which on a slope is up to two pixels in front of the surface.
    float pixelSize = abs(Info.NdcToViewMul.y) / float(Info.FullSize.y);
    float3 origin = position + normal * (2.0 * pixelSize * position.z);
    if (origin.z <= near) return;
    float reach = Info.MaxDistance;
    if (ray.z < 0.0) reach = min(reach, 0.98 * (origin.z - near) / -ray.z);
    if (reach <= 1e-4) return;
    float3 start = ToScreen(origin);
    float3 hit = March(start, ToScreen(origin + ray * reach) - start);
    if (hit.z <= 0.0) return;

    float2 hitPixel = hit.xy * 2.0;
    float3 hitView = ViewPosition(hitPixel, near / hit.z);
    float3 hitWorld = Frame.CameraPosNear.xyz + ViewToWorld(hitView);
    float3 hitNormal = NormalRoughness.Load(int3(clamp(int2(hitPixel), int2(0), int2(Info.FullSize) - 1), 0)).xyz;
    float weight = smoothstep(0.0, 0.15, -dot(hitNormal, ViewToWorld(ray))); // not the side turned away
    float2 uv = hitPixel / float2(Info.FullSize);
    float4 clip = mul(float4(hitWorld, 1.0), Frame.PrevViewProj);
    if (weight <= 0.0 || clip.w <= near) return;
    float2 lastUv = float2(0.5, 0.5) + clip.xy / clip.w * float2(0.5, -0.5);
    float2 margin = min(min(uv, 1.0 - uv), min(lastUv, 1.0 - lastUv)) * float2(float(Info.FullSize.x) / float(Info.FullSize.y), 1.0);
    weight *= smoothstep(0.0, 0.06, min(margin.x, margin.y));
    if (weight <= 0.0) return;
    uint w, h, levels;
    SceneColor.GetDimensions(0u, w, h, levels);
    float lastDepth = SceneColor.Load(int3(int2(lastUv * float2(w, h)), 0)).a;
    weight *= 1.0 - smoothstep(0.1, 0.2, abs(lastDepth - clip.w) / clip.w);

    // The reflection's cone at the hit, in pixels of SceneColor's mip 0.
    float radius = nr.w * nr.w * length(hitView - origin) / (hitView.z * pixelSize * 2.0);
    float mip = clamp(log2(max(radius, 1.0)), 0.0, float(levels - 1u));
    float3 color = SceneColor.SampleLevel(lastUv, mip).rgb;
    weight *= 1.0 - smoothstep(Info.MaxRoughness * 0.67, Info.MaxRoughness, nr.w);
    OutReflection[tid.xy] = float4(color, weight);
}
