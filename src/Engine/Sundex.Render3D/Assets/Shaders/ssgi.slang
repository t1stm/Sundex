// Indirect diffuse light from what's on screen, at half resolution: visibility bitmasks (Therrien et al. 2023,
// "Screen Space Indirect Lighting with Visibility Bitmask"; the structure follows SSRT3, MIT, see LICENSE-ssrt3.txt).
// Writes what r3d_rt_final_gather does, so its denoiser takes over from here: rgb = irradiance over pi, including the
// ambient light through what nothing on screen blocks, a = distance of the light's sources.
import r3d_common;
import r3d_lighting;
import r3d_rt_gather_common;
import r3d_xegtao;

struct SsgiInfo
{
    float2 NdcToViewMul;     // XeGTAO's view space: x right, y up, z away from the camera
    float2 NdcToViewAdd;
    uint2 FullSize;
    uint2 TraceSize;
    float Radius;            // meters
    float MaxPixels;         // the same on screen at most, in full-resolution pixels
    float Thickness;         // meters each sample is assumed to reach away from the camera
    float MaxDistance;
    uint FrameIndex;
    uint HistoryValid;       // whether SceneColor holds the last frame
    uint DepthMips;
    uint Pad;
};
[[vk::binding(10, 0)]] ConstantBuffer<SsgiInfo> Info;
[[vk::binding(11, 0)]] Sampler2D ViewDepth;        // gtao_prefilter's 5 mips, from full resolution
[[vk::binding(12, 0)]] Sampler2D NormalRoughness;
[[vk::binding(13, 0)]] Sampler2D BentNormal;       // gtao_denoise, view space
[[vk::binding(14, 0)]] Sampler2D SceneColor;       // scene_color_history's 5 mips, from half resolution
[[vk::binding(15, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutRaw;
[[vk::binding(16, 0)]] Sampler2D DominantDepth;    // of the surface that NormalRoughness is of, if Frame has it

static const uint Slices = 2u; // one alone is ten times as noisy: two at right angles even out
static const uint Steps = 4u;
static const float Sectors = 32.0;
static const float ConnectSlope = 0.5; // meters of depth per meter across that two samples of one surface may differ by
static const float HiddenLight = 0.25; // what a surface seen from behind sends out, relative to the ambient light

float3 ViewPosition(float2 pixel, float depth)
{
    return float3((Info.NdcToViewMul * (pixel / float2(Info.FullSize)) + Info.NdcToViewAdd) * depth, depth);
}

float3 ViewToWorld(float3 v) { return mul((float3x3)Frame.ViewMatrix, float3(v.xy, -v.z)); }
float3 WorldToView(float3 w) { float3 v = mul(w, (float3x3)Frame.ViewMatrix); return float3(v.xy, -v.z); }

// The integral of cos(t - n) |sin t| from 0 to angle, with the sign of angle: how much of the slice's irradiance comes
// from there (Jimenez et al. 2016, equation 10).
float SliceArc(float angle, float n)
{
    return sign(angle) * 0.25 * (cos(n) - cos(2.0 * angle - n) + 2.0 * angle * sin(n));
}

uint LowBits(uint count) { return count >= 32u ? ~0u : (1u << count) - 1u; }

// Last frame's radiance at a point of the scene, and in w whether that frame saw it.
float4 LastRadiance(float3 world, float mip)
{
    float4 clip = mul(float4(world, 1.0), Frame.PrevViewProj);
    if (Info.HistoryValid == 0u || clip.w <= Frame.CameraPosNear.w) return float4(0.0);
    float2 uv = float2(0.5, 0.5) + clip.xy / clip.w * float2(0.5, -0.5);
    if (any(uv <= 0.0) || any(uv >= 1.0)) return float4(0.0);
    uint w, h, levels;
    SceneColor.GetDimensions(0u, w, h, levels);
    uint level = min(uint(mip + 0.5), levels - 1u);
    SceneColor.GetDimensions(level, w, h, levels);
    int2 texel = clamp(int2(uv * float2(w, h)), int2(0), int2(int(w), int(h)) - 1);
    float4 last = SceneColor.Load(int3(texel, int(level)));
    return float4(last.rgb, abs(last.a - clip.w) < 0.1 * clip.w + 0.1 ? 1.0 : 0.0);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Info.TraceSize)) return;
    int2 pixel = RtGatherFullPixel(int2(tid.xy), Info.FrameIndex, true, Info.FullSize);
    float depth = Frame.DominantDepthTexture != 0u ? Frame.CameraPosNear.w / max(DominantDepth.Load(int3(pixel, 0)).r, 1e-20)
        : ViewDepth.Load(int3(pixel, 0)).r;
    float4 nr = NormalRoughness.Load(int3(pixel, 0));
    if (depth > Info.MaxDistance || dot(nr.xyz, nr.xyz) < 1e-4)
    {
        OutRaw[tid.xy] = float4(0.0, 0.0, 0.0, 180.0);
        return;
    }

    float2 center = float2(pixel) + 0.5;
    float3 surface = ViewPosition(center, depth);
    float3 position = surface * 0.9999;
    float3 worldNormal = normalize(nr.xyz);
    float3 normal = WorldToView(worldNormal);
    float3 view = -normalize(position);
    float3 world = Frame.CameraPosNear.xyz + ViewToWorld(surface);

    // The three noises are independent: which way the slices lie, where the samples fall, and how sectors round.
    float2 noise = SpatioTemporalNoise(tid.xy, Info.FrameIndex);
    float rounding = frac(52.9829189 * frac(dot(float2(tid.xy), float2(0.06711056, 0.00583715)))
        + float(Info.FrameIndex & 63u) * 0.7320508); // another step per frame than the noises above
    float reach = min(Info.Radius / (depth * abs(Info.NdcToViewMul.x) / float(Info.FullSize.x)), Info.MaxPixels);

    float3 light = 0.0;
    float blocked = 0.0;   // share of the irradiance that comes from surfaces
    float unlit = 0.0;     // share that comes from surfaces whose light isn't known
    float distances = 0.0;
    float total = 0.0;
    for (uint slice = 0u; slice < Slices; slice++)
    {
        float phi = (float(slice) + noise.x) * (XE_GTAO_PI / float(Slices));
        float3 direction = float3(cos(phi), sin(phi), 0.0);
        float3 axis = normalize(direction - dot(direction, view) * view);
        float3 side = cross(axis, view);
        float3 projected = normal - side * dot(normal, side);
        float projectedLength = max(length(projected), 1e-4);
        float n = clamp((dot(projected, axis) < 0.0 ? -1.0 : 1.0) * acos(clamp(dot(projected, view) / projectedLength, -1.0, 1.0)),
            -XE_GTAO_PI_HALF + 1e-3, XE_GTAO_PI_HALF - 1e-3);
        float lowest = n - XE_GTAO_PI_HALF;
        float highest = n + XE_GTAO_PI_HALF;
        float arcStart = SliceArc(lowest, n);
        float arcs = SliceArc(highest, n) - arcStart;
        float share = projectedLength * arcs * (1.0 / float(Slices)); // of the pixel's irradiance, 1 on average
        total += share;

        uint mask = 0u;
        for (int way = -1; way <= 1; way += 2)
        {
            float lastAngle = way < 0 ? lowest : highest;
            float3 lastPosition = position;
            for (uint k = 0u; k < Steps; k++)
            {
                float t = (float(k) + frac(noise.y + float(slice * Steps + k) * 0.6180339887)) / float(Steps);
                float offset = max(t * t * reach, 1.5 + float(k) * 2.0);
                float2 at = center + float(way) * offset * float2(direction.x, -direction.y);
                if (any(at < 0.0) || any(at >= float2(Info.FullSize))) break;
                float mip = clamp(log2(offset) - 3.3, 0.0, float(Info.DepthMips - 1u));
                uint level = uint(mip + 0.5);
                // The mips are rounded down, so the last pixels of a side can lie past a mip's last texel.
                int2 texel = min(int2(at) >> level, max(int2(Info.FullSize) >> level, 1) - 1);
                at = min((float2(texel) + 0.5) * float(1u << level), float2(Info.FullSize) - 0.5); // the texel's own center
                float sampleDepth = ViewDepth.Load(int3(texel, int(level))).r;
                if (sampleDepth <= 0.0 || sampleDepth > 10000.0) break; // sky

                float3 samplePosition = ViewPosition(at, sampleDepth);
                float3 delta = samplePosition - position;
                float dist = max(length(delta), 1e-4);
                float3 toSample = delta / dist;
                float front = float(way) * acos(clamp(dot(toSample, view), -1.0, 1.0));
                float3 toBack = delta - view * Info.Thickness;
                float back = float(way) * acos(clamp(dot(toBack / max(length(toBack), 1e-4), view), -1.0, 1.0));
                float from = min(front, back);
                float to = max(front, back);
                // Two samples of one surface also cover what lies between them.
                float3 gap = samplePosition - lastPosition;
                if (abs(gap.z) <= Info.Thickness + ConnectSlope * length(gap.xy))
                {
                    from = min(from, lastAngle);
                    to = max(to, lastAngle);
                }
                lastAngle = front;
                lastPosition = samplePosition;

                float start = saturate((SliceArc(clamp(from, lowest, highest), n) - arcStart) / arcs);
                float end = saturate((SliceArc(clamp(to, lowest, highest), n) - arcStart) / arcs);
                uint sectors = LowBits(uint(end * Sectors + rounding)) & ~LowBits(uint(start * Sectors + rounding)) & ~mask;
                if (sectors == 0u) continue;
                mask |= sectors;

                float weight = share * float(countbits(sectors)) * (1.0 / Sectors);
                blocked += weight;
                distances += weight * dist;
                float3 sampleNormal = NormalRoughness.Load(int3(int2(at), 0)).xyz;
                float4 radiance = LastRadiance(Frame.CameraPosNear.xyz + ViewToWorld(samplePosition), max(mip - 1.0, 0.0));
                float known = radiance.w * smoothstep(0.0, 0.1, -dot(sampleNormal, ViewToWorld(toSample)));
                light += radiance.rgb * (weight * known);
                unlit += weight * (1.0 - known);
            }
        }
    }

    // Two slices don't add up to exactly 1. Dividing by what they add up to keeps an evenly lit scene even.
    float invTotal = 1.0 / max(total, 1e-3);
    float open = saturate(1.0 - blocked * invTotal);
    float3 bent = ViewToWorld(BentNormal.Load(int3(pixel, 0)).xyz * 2.0 - 1.0);
    float3 ambientNormal = lerp(worldNormal, bent, 0.999 * (1.0 - open));
    float ambientLength = length(ambientNormal);
    ambientNormal = ambientLength > 1e-6 ? ambientNormal / ambientLength : worldNormal;
    float3 ambient = AmbientLight(world, ambientNormal, center, depth);
    float3 result = light * invTotal + ambient * (open + HiddenLight * unlit * invTotal);
    // The denoiser narrows its filter where light comes from within 2 m, for the shadow rays' sharp contacts. This light is
    // smoother, and the ambient occlusion has the contacts.
    float hitDistance = blocked > 1e-3 ? min(4.0 * distances / blocked, 180.0) : 180.0;
    OutRaw[tid.xy] = float4(any(isnan(result)) || any(isinf(result)) ? float3(0.0) : result, hitDistance);
}
