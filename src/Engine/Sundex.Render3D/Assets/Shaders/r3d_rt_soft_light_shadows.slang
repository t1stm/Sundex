// SIGMA-style spatiotemporal denoiser for the 4 sphere-jittered soft RT local-light shadows (NRD SIGMA).
// r3d_rt_light_shadows writes per-pixel 1-spp visibility & penumbra width into SoftShadows[pixel].x (0 = lit, >0 = width).
// This pass estimates local penumbra size, runs an IGN-rotated penumbra-scaled plane-aware spatial filter, and blends with
// reprojected history using variance clamping and LightChanges anti-lag so contacts stay sharp, wide penumbras stay smooth,
// and moving flashlights/casters never trail.
import sundex_bindless;
import r3d_rt_hit;
import r3d_rt_light_changes;

struct SoftShadowInfo
{
    float4x4 ViewProj;
    float4x4 InvViewProj;
    float4x4 PrevViewProj;
    float4x4 PrevInvViewProj;
    uint4 SoftLights;
    uint4 PrevSoftLights;
    uint Width;
    uint Height;
    uint FrameIndex;
    uint HistoryValid;
    float MaxDistance;
    float SearchReach; // meters around a pixel in which it looks for a shadow, 1.2 times the largest light's radius
    float MaxHistory;  // temporal accumulation cap in frames
    float DeltaTime;
};
[[vk::binding(1, 0)]] ConstantBuffer<SoftShadowInfo> Info;
[[vk::binding(7, 0)]] Sampler2D DepthTex;
[[vk::binding(8, 0)]] ConstantBuffer<RtFrameData> Frame;
[[vk::binding(9, 0)]] ConstantBuffer<RtLightChanges> Changes;
[[vk::binding(10, 0)]] RWStructuredBuffer<uint2> SoftShadows; // x: raw widths from r3d_rt_light_shadows, y: denoised lit [0..255]
[[vk::binding(11, 0)]] StructuredBuffer<uint4> PrevHistory;   // x: packed vis, y: packed widths, z: frames of history per light, w: asuint(depth)
[[vk::binding(12, 0)]] RWStructuredBuffer<uint4> CurrHistory;

static const float MaxPixels = 24.0;
static const float HistoryUnit = 1.0 / 16.0; // frames of history per step of their byte, so up to 15.9
static const uint SearchTaps = 8u;
static const uint Taps = 9u;

float4 UnpackBytes(uint packed)
{
    return float4((packed >> uint4(0u, 8u, 16u, 24u)) & 0xFFu) * (1.0 / 255.0);
}

uint PackBytes(float4 v)
{
    uint4 p = uint4(round(saturate(v) * 255.0));
    return p.x | (p.y << 8u) | (p.z << 16u) | (p.w << 24u);
}

float2 DiscPoint(uint i, uint count, float baseAngle)
{
    float r = sqrt((float(i) + 0.5) / float(count));
    float a = float(i) * 2.39996323 + baseAngle;
    return r * float2(cos(a), sin(a));
}

struct Plane
{
    float4 At, Right, Up; // in clip space
    float4 Side, Scale; // a clip position's dot products with them, divided, give its distance to the plane
    float Thickness;
};

// Reads raw shadow widths (0 = lit, >0 = penumbra width in meters) at offset meters along the surface plane.
bool Tap(Plane s, float2 offset, out float4 width)
{
    width = float4(0.0);
    float4 clip = s.At + s.Right * offset.x + s.Up * offset.y;
    if (clip.w <= 1e-4) return false;
    float2 at = float2(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5) * float2(Info.Width, Info.Height) - 0.5;
    int2 px = int2(round(at));
    // To the nearest traced pixel of the row, as every other one is.
    if (Frame.Counts.z > 1u) px.x = int(round((at.x - float(px.y & 1)) * 0.5)) * 2 + (px.y & 1);
    if (any(px < 0) || any(px >= int2(Info.Width, Info.Height))) return false;
    float depth = DepthTex.Load(int3(px, 0)).r;
    if (depth <= 1e-6) return false;
    float2 uv = (float2(px) + 0.5) / float2(Info.Width, Info.Height);
    float4 tap = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0);
    if (abs(dot(tap, s.Side)) > s.Thickness * max(dot(tap, s.Scale), 1e-7)) return false;
    width = UnpackShadowWidths(SoftShadows[px.y * Info.Width + px.x].x);
    return true;
}

bool ReprojectHistory(float3 p, float3 n, float maxPlaneDist, out float4 prevVis, out float4 prevHist)
{
    prevVis = float4(1.0);
    prevHist = float4(0.0);
    if (Info.HistoryValid == 0u) return false;
    float4 clip = mul(float4(p, 1.0), Info.PrevViewProj);
    if (clip.w <= 1e-4) return false;
    float2 prevUv = float2(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5);
    if (any(prevUv <= 0.0) || any(prevUv >= 1.0)) return false;

    float2 prevF = prevUv * float2(Info.Width, Info.Height) - 0.5;
    int2 base = int2(floor(prevF));
    float2 f = prevF - float2(base);
    int stride = Frame.Counts.z > 1u ? 2 : 1;

    float4 accVis = float4(0.0);
    float4 accHist = float4(0.0);
    float accW = 0.0;
    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        int2 c = int2(int(i & 1u), int(i >> 1u));
        int2 q = base + c;
        float fx = f.x;
        if (stride == 2)
        {
            // Between the two traced pixels of this row, which lie two apart and start at its parity.
            int parity = q.y & 1;
            float column = (prevF.x - float(parity)) * 0.5;
            fx = frac(column);
            q.x = (int(floor(column)) + c.x) * 2 + parity;
        }
        if (any(q < 0) || any(q >= int2(Info.Width, Info.Height))) continue;

        uint4 h = PrevHistory[uint(q.y) * Info.Width + uint(q.x)];
        float qDepth = asfloat(h.w);
        if (qDepth <= 1e-6 || h.z == 0u) continue;

        float2 qUv = (float2(q) + 0.5) / float2(Info.Width, Info.Height);
        float4 qWp = mul(float4(qUv.x * 2.0 - 1.0, 1.0 - qUv.y * 2.0, qDepth, 1.0), Info.PrevInvViewProj);
        float3 qPos = qWp.xyz / max(qWp.w, 1e-7);
        float planeDist = abs(dot(qPos - p, n));
        if (planeDist > maxPlaneDist) continue;

        float w = (c.x == 1 ? fx : 1.0 - fx) * (c.y == 1 ? f.y : 1.0 - f.y) * (1.0 - planeDist / maxPlaneDist);
        if (w <= 1e-5) continue;
        accVis += UnpackBytes(h.x) * w;
        accHist += UnpackBytes(h.z) * (255.0 * HistoryUnit) * w;
        accW += w;
    }

    if (accW <= 1e-4) return false;
    prevVis = accVis / accW;
    prevHist = accHist / accW;
    return true;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint2 px = Frame.Counts.z > 1u ? uint2(tid.x * 2u + (tid.y & 1u), tid.y) : tid.xy;
    if (px.x >= Info.Width || px.y >= Info.Height) return;
    uint pixel = px.y * Info.Width + px.x;
    uint rawPacked = SoftShadows[pixel].x;
    float4 own = UnpackShadowWidths(rawPacked);
    float4 lit = select(own > 0.0, float4(0.0), float4(1.0));
    float4 stdVis = float4(0.0);

    float depth = DepthTex.Load(int3(int2(px), 0)).r;
    float4 nr = (Frame.RtGiFlags & 2u) != 0u
        ? sxTextures[Frame.RtNormalRoughnessTex].Load(int3(int2(px), 0)) : float4(0.0);
    float2 uv = (float2(px) + 0.5) / float2(Info.Width, Info.Height);
    float4 wp = mul(float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0), Info.InvViewProj);
    float3 p = wp.xyz / max(wp.w, 1e-7);
    float dist = length(p - Frame.CameraPosNear.xyz);
    float4 histOut = float4(0.0);

    // Leaves (roughness above 1) keep their hard shadows: a leaf is hardly wider than an edge.
    if (depth > 1e-6 && dot(nr.xyz, nr.xyz) > 0.9 && nr.w <= 1.1 && dist < Info.MaxDistance)
    {
        float3 n = normalize(nr.xyz);
        Plane s;
        s.Side = mul(Info.InvViewProj, float4(n, -dot(n, p)));
        s.Scale = mul(Info.InvViewProj, float4(0.0, 0.0, 0.0, 1.0));
        s.Thickness = max(0.015, 0.004 * dist);
        float3 t = normalize(abs(n.y) < 0.99 ? cross(float3(0.0, 1.0, 0.0), n) : cross(float3(1.0, 0.0, 0.0), n));
        s.At = mul(float4(p, 1.0), Info.ViewProj);
        s.Right = mul(float4(t, 0.0), Info.ViewProj);
        s.Up = mul(float4(cross(n, t), 0.0), Info.ViewProj);
        float metersPerPixel = 2.0 * dist / (Frame.ScreenProj.y * Frame.ScreenProj.w);
        float farthest = MaxPixels * metersPerPixel;

        float ign = frac(52.9829189 * frac(dot(float2(px) + float2(5.588238, 17.1319) * float(Info.FrameIndex & 63u),
            float2(0.06711056, 0.00583715))));
        float baseAngle = ign * 6.2831853;

        float4 width = own;
        float4 blocked = select(own > 0.0, float4(1.0), float4(0.0));
        float found = 1.0;
        float reach = min(Info.SearchReach, farthest);
        if (reach > 0.25 * metersPerPixel)
        {
            for (uint i = 0u; i < SearchTaps; i++)
            {
                float4 w;
                if (!Tap(s, DiscPoint(i, SearchTaps, baseAngle) * reach, w)) continue;
                found += 1.0;
                width += w;
                blocked += select(w > 0.0, float4(1.0), float4(0.0));
            }
            width = min(width / max(blocked, 1.0), farthest);
            for (uint light = 0u; light < 4u; light++)
            {
                // Smoothly ramp spatial softening from 0.25 to 1.25 pixels instead of popping on at a hard cutoff.
                if (blocked[light] <= 0.0 || blocked[light] >= found || width[light] <= 0.25 * metersPerPixel) continue;
                float sum = lit[light];
                float count = 1.0;
                for (uint i = 0u; i < Taps; i++)
                {
                    float4 w;
                    if (!Tap(s, DiscPoint(i, Taps, baseAngle + float(light) * 1.5707963) * width[light], w)) continue;
                    sum += w[light] > 0.0 ? 0.0 : 1.0;
                    count += 1.0;
                }
                float mean = sum / count;
                float softBlend = smoothstep(0.25 * metersPerPixel, 1.25 * metersPerPixel, width[light]);
                lit[light] = lerp(lit[light], mean, softBlend);
                stdVis[light] = sqrt(max(mean * (1.0 - mean), 0.0)) * softBlend;
            }
        }

        // SIGMA temporal stabilization with neighborhood variance clamp + LightChanges anti-lag.
        float4 prevVis;
        float4 prevHist;
        float maxPlaneDist = max(0.04, 0.012 * dist);
        if (ReprojectHistory(p, n, maxPlaneDist, prevVis, prevHist))
        {
            float changeCap = RtLightChangeFrames(Changes, p, 2.5, Info.DeltaTime);
            // Any slot whose light index changed starts over so shadows never blend across different lights.
            histOut = select(Info.PrevSoftLights == Info.SoftLights, prevHist + 1.0, float4(1.0));
            histOut = max(min(histOut, min(Info.MaxHistory, changeCap)), 1.0);
            float4 clampMargin = max(stdVis * 1.5, float4(0.12));
            float4 clampedPrev = clamp(prevVis, lit - clampMargin, lit + clampMargin);
            lit = lerp(clampedPrev, lit, rcp(histOut));
        }
        else
        {
            histOut = float4(1.0);
        }
    }

    uint packedVis = PackBytes(lit);
    SoftShadows[pixel].y = packedVis;
    CurrHistory[pixel] = uint4(packedVis, rawPacked, PackBytes(histOut / (255.0 * HistoryUnit)), asuint(depth));
}
