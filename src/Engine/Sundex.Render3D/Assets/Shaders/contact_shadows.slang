// Copyright 2023 Sony Interactive Entertainment.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
//
// A copy of the License is in LICENSE-bend-sss.txt next to this file.

// Screen-space contact shadows for the sun, from Bend Studio's bend_sss_gpu.h
// (https://www.bendstudio.com/blog/inside-bend-screen-space-shadows/).
//
// Changed for Sundex: ported to Slang as a standalone compute shader. The dispatch parameters became push
// constants and compile-time constants. The point-border sampler became a bounds-checked Load returning the far
// depth (0, reversed-Z). Writes outside the target are skipped, and the debug outputs are gone. The dispatch list
// comes from ContactShadows3D.BuildDispatchList (bend_sss_cpu.h). The output is packed with the depth it was
// marched from (see the end), so lit shaders can tell whether their fragment is that surface.

[[vk::binding(2, 0)]] Texture2D<float> DepthTexture;
[[vk::binding(3, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutputTexture;

struct ContactShadowPush
{
    float4 LightCoordinate; // DispatchList::LightCoordinate_Shader
    int2 WaveOffset;        // DispatchData::WaveOffset_Shader
    int2 DepthSize;
    float SurfaceThickness;
    float BilinearThreshold;
    float ShadowContrast;
    float Pad;
};
[[vk::push_constant]] ConstantBuffer<ContactShadowPush> Push;

#define WAVE_SIZE 64
#define SAMPLE_COUNT 60
#define HARD_SHADOW_SAMPLES 4
#define FADE_OUT_SAMPLES 8

static const bool IgnoreEdgePixels = true;
static const bool UsePrecisionOffset = false;
static const bool BilinearSamplingOffsetMode = false;
static const bool UseEarlyOut = true;
// Sky (0) and the near plane (1) need no shadow.
static const float2 DepthBounds = float2(0.0, 1.0);
static const float FarDepthValue = 0.0;
static const float NearDepthValue = 1.0;

float ReadDepth(int2 xy)
{
    if (any(xy < 0) || any(xy >= Push.DepthSize)) return FarDepthValue;
    return DepthTexture.Load(int3(xy, 0));
}

bool EarlyOutPixel(float depth)
{
    return depth >= DepthBounds.y || depth <= DepthBounds.x;
}

// Write the visibility in the low 8 bits of the depth it was marched from. The exponent stays, so it's still a
// float near that depth (r3d_lighting's PackedScreenTerm unpacks it). Every in-bounds pixel writes each frame so
// MSAA silhouette/sky pixels never retain stale values from prior frames.
void WriteOutput(float2 write_xy, float depth, float visibility)
{
    int2 out_xy = int2(write_xy);
    if (all(out_xy >= 0) && all(out_xy < Push.DepthSize))
    {
        uint depthBits = asuint(depth) & ~0xFFu;
        // Keep the exponent non-zero so flush-to-zero hardware cannot zero out a sky pixel's low-byte visibility.
        if (depthBits == 0u) depthBits = 0x00800000u;
        OutputTexture[out_xy] = asfloat(depthBits | uint(round(saturate(visibility) * 255.0)));
    }
}

// Gets the start pixel coordinates for the pixels in the wavefront
// Also returns the delta to get to the next pixel after WAVE_COUNT pixels along the ray
void ComputeWavefrontExtents(int3 inGroupID, uint inGroupThreadID, out float2 outDeltaXY, out float2 outPixelXY,
    out float outPixelDistance, out bool outMajorAxisX)
{
    int2 xy = inGroupID.yz * WAVE_SIZE + Push.WaveOffset.xy;

    //integer light position / fractional component
    float2 light_xy = floor(Push.LightCoordinate.xy) + 0.5;
    float2 light_xy_fraction = Push.LightCoordinate.xy - light_xy;
    bool reverse_direction = Push.LightCoordinate.w > 0.0f;

    int2 sign_xy = int2(sign(xy));
    bool horizontal = abs(xy.x + sign_xy.y) < abs(xy.y - sign_xy.x);

    int2 axis;
    axis.x = horizontal ? (+sign_xy.y) : (0);
    axis.y = horizontal ? (0) : (-sign_xy.x);

    // Apply wave offset
    xy = axis * (int)inGroupID.x + xy;
    float2 xy_f = (float2)xy;

    // For interpolation to the light center, we only really care about the larger of the two axis
    bool x_axis_major = abs(xy_f.x) > abs(xy_f.y);
    float major_axis = x_axis_major ? xy_f.x : xy_f.y;

    float major_axis_start = abs(major_axis);
    float major_axis_end = abs(major_axis) - (float)WAVE_SIZE;

    float ma_light_frac = x_axis_major ? light_xy_fraction.x : light_xy_fraction.y;
    ma_light_frac = major_axis > 0 ? -ma_light_frac : ma_light_frac;

    // back in to screen direction
    float2 start_xy = xy_f + light_xy;

    // For the very inner most ring, we need to interpolate to a pixel centered UV, so the UV->pixel rounding doesn't skip output pixels
    float2 end_xy = lerp(Push.LightCoordinate.xy, start_xy, (major_axis_end + ma_light_frac) / (major_axis_start + ma_light_frac));

    // The major axis should be a round number
    float2 xy_delta = (start_xy - end_xy);

    // Inverse the read order when reverse direction is true
    float thread_step = (float)(inGroupThreadID ^ (reverse_direction ? 0 : (WAVE_SIZE - 1)));

    float2 pixel_xy = lerp(start_xy, end_xy, thread_step / (float)WAVE_SIZE);
    float pixel_distance = major_axis_start - thread_step + ma_light_frac;

    outPixelXY = pixel_xy;
    outPixelDistance = pixel_distance;
    outDeltaXY = xy_delta;
    outMajorAxisX = x_axis_major;
}

// Number of bilinear sample reads performed per-thread
#define READ_COUNT (SAMPLE_COUNT / WAVE_SIZE + 2)

// Common shared data
groupshared float DepthData[READ_COUNT * WAVE_SIZE];
groupshared bool LdsEarlyOut;

[shader("compute")]
[numthreads(WAVE_SIZE, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 groupThreadId : SV_GroupThreadID)
{
    int3 inGroupID = int3(groupId);
    int inGroupThreadID = int(groupThreadId.x);

    float2 xy_delta;
    float2 pixel_xy;
    float pixel_distance;
    bool x_axis_major;	// major axis is x axis? abs(xy_delta.x) > abs(xy_delta.y).

    ComputeWavefrontExtents(inGroupID, uint(inGroupThreadID), xy_delta, pixel_xy, pixel_distance, x_axis_major);

    // Read in the depth values
    float sampling_depth[READ_COUNT];
    float shadowing_depth[READ_COUNT];
    float depth_thickness_scale[READ_COUNT];
    float sample_distance[READ_COUNT];

    const float direction = -Push.LightCoordinate.w;
    const float z_sign = NearDepthValue > FarDepthValue ? -1 : +1;

    int i;
    bool skip_pixel = false;
    float2 write_xy = floor(pixel_xy);

    [unroll] for (i = 0; i < READ_COUNT; i++)
    {
        // We sample depth twice per pixel per sample, and interpolate with an edge detect filter
        // Interpolation should only occur on the minor axis of the ray - major axis coordinates should be at pixel centers
        int2 read_xy = int2(floor(pixel_xy));
        float minor_axis = x_axis_major ? pixel_xy.y : pixel_xy.x;

        // If a pixel has been detected as an edge, then optionally (IgnoreEdgePixels) don't include it in the shadow
        const float edge_skip = 1e20;	// if edge skipping is enabled, apply an extreme value/blend on edge samples to push the value out of range

        float2 depths;
        float bilinear = frac(minor_axis) - 0.5;

        int bias = bilinear > 0 ? 1 : -1;
        int2 offset_xy = int2(x_axis_major ? 0 : bias, x_axis_major ? bias : 0);

        depths.x = ReadDepth(read_xy);
        depths.y = ReadDepth(read_xy + offset_xy);

        // Depth thresholds (bilinear/shadow thickness) are based on a fractional ratio of the difference between sampled depth and the far clip depth
        depth_thickness_scale[i] = abs(FarDepthValue - depths.x);

        // If depth variance is more than a specific threshold, then just use point filtering
        bool use_point_filter = abs(depths.x - depths.y) > depth_thickness_scale[i] * Push.BilinearThreshold;

        if (BilinearSamplingOffsetMode)
        {
            bilinear = use_point_filter ? 0 : bilinear;
            //both shadow depth and starting depth are the same in this mode, unless shadow skipping edges
            sampling_depth[i] = lerp(depths.x, depths.y, abs(bilinear));
            shadowing_depth[i] = (IgnoreEdgePixels && use_point_filter) ? edge_skip : sampling_depth[i];
        }
        else
        {
            // The pixel starts sampling at this depth
            sampling_depth[i] = depths.x;

            float edge_depth = IgnoreEdgePixels ? edge_skip : depths.x;
            // Any sample in this wavefront is possibly interpolated towards the bilinear sample
            // So use should use a shadowing depth that is further away, based on the difference between the two samples
            float shadow_depth = depths.x + abs(depths.x - depths.y) * z_sign;

            // Shadows cast from this depth
            shadowing_depth[i] = use_point_filter ? edge_depth : shadow_depth;
        }

        // Store for later
        sample_distance[i] = pixel_distance + (WAVE_SIZE * i) * direction;

        // Iterate to the next pixel along the ray. This will be WAVE_SIZE pixels along the ray...
        pixel_xy += xy_delta * direction;
    }

    if (UseEarlyOut)
    {
        // read the depth of the pixel we are shadowing, and early-out
        // The compiler will typically rearrange this code to put it directly after the first depth read
        skip_pixel = EarlyOutPixel(sampling_depth[0]);

        // are all threads in this wave out of bounds?
        bool early_out = WaveActiveAnyTrue(!skip_pixel) == false;

        // WaveGetLaneCount returns the hardware wave size
        if (WaveGetLaneCount() == WAVE_SIZE)
        {
            // Optimal case:
            // If each wavefront is just a single wave, then we can trivially early-out.
            if (early_out == true)
            {
                WriteOutput(write_xy, sampling_depth[0], 1.0);
                return;
            }
        }
        else
        {
            // This wavefront is made up of multiple small waves, so we need to coordinate them for all to early-out together.
            // Doing this can make the worst case (all pixels drawn) a bit more expensive (~15%), but the best-case (all early-out) is typically 2-3x better.
            LdsEarlyOut = true;

            GroupMemoryBarrierWithGroupSync();

            [branch] if (early_out == false)
                LdsEarlyOut = false;

            GroupMemoryBarrierWithGroupSync();

            [branch] if (LdsEarlyOut)
            {
                WriteOutput(write_xy, sampling_depth[0], 1.0);
                return;
            }
        }
    }

    // Write the shadow depths to LDS
    [unroll] for (i = 0; i < READ_COUNT; i++)
    {
        // Perspective correct the shadowing depth, in this space, all light rays are parallel
        float stored_depth = (shadowing_depth[i] - Push.LightCoordinate.z) / sample_distance[i];

        if (i != 0)
        {
            // For pixels within sampling distance of the light, it is possible that sampling will
            // overshoot the light coordinate for extended reads. We want to ignore these samples
            stored_depth = sample_distance[i] > 0 ? stored_depth : 1e10;
        }

        // Store the depth values in groupshared
        int idx = (i * WAVE_SIZE) + inGroupThreadID;
        DepthData[idx] = stored_depth;
    }

    // Sync wavefronts now groupshared DepthData is written
    GroupMemoryBarrierWithGroupSync();

    // If the starting depth isn't in depth bounds, then we don't need a shadow
    if (skip_pixel)
    {
        WriteOutput(write_xy, sampling_depth[0], 1.0);
        return;
    }

    float start_depth = sampling_depth[0];

    // lerp away from far depth by a tiny fraction?
    if (UsePrecisionOffset)
        start_depth = lerp(start_depth, FarDepthValue, -1.0 / 0xFFFF);

    // perspective correct the depth
    start_depth = (start_depth - Push.LightCoordinate.z) / sample_distance[0];

    // Start by reading the next value
    int sample_index = inGroupThreadID + 1;

    float4 shadow_value = 1;
    float hard_shadow = 1;

    // This is the inverse of how large the shadowing window is for the projected sample data.
    // All values in the LDS sample list are scaled by 1.0 / sample_distance, such that all light directions become parallel.
    // The multiply by sample_distance[0] here is to compensate for the projection divide in the data.
    // The 1.0 / SurfaceThickness is to adjust user selected thickness. So a 0.5% thickness will scale depth values from [0,1] to [0,200]. The shadow window is always 1 wide.
    // 1.0 / depth_thickness_scale[0] is because SurfaceThickness is percentage of remaining depth between the sample and the far clip - not a percentage of the full depth range.
    // The min() function is to make sure the window is a minimum width when very close to the light. The +direction term will bias the result so the pixel at the very center of the light is either fully lit or shadowed
    float depth_scale = min(sample_distance[0] + direction, 1.0 / Push.SurfaceThickness) * sample_distance[0] / depth_thickness_scale[0];

    start_depth = start_depth * depth_scale - z_sign;

    // The first number of hard shadow samples, a single pixel can produce a full shadow
    [unroll] for (i = 0; i < HARD_SHADOW_SAMPLES; i++)
    {
        float depth_delta = abs(start_depth - DepthData[sample_index + i] * depth_scale);

        // We want to find the distance of the sample that is closest to the reference depth
        hard_shadow = min(hard_shadow, depth_delta);
    }

    // Brute force go!
    // The main shadow samples, averaged in to a set of 4 shadow values
    [unroll] for (i = HARD_SHADOW_SAMPLES; i < SAMPLE_COUNT - FADE_OUT_SAMPLES; i++)
    {
        float depth_delta = abs(start_depth - DepthData[sample_index + i] * depth_scale);

        // Do the same as the hard_shadow code above, but this will accumulate to 4 separate values.
        // By using 4 values, the average shadow can be taken, which can help soften single-pixel shadows.
        shadow_value[i & 3] = min(shadow_value[i & 3], depth_delta);
    }

    // Final fade out samples
    [unroll] for (i = SAMPLE_COUNT - FADE_OUT_SAMPLES; i < SAMPLE_COUNT; i++)
    {
        float depth_delta = abs(start_depth - DepthData[sample_index + i] * depth_scale);

        // Add the fade value to these samples
        const float fade_out = (float)(i + 1 - (SAMPLE_COUNT - FADE_OUT_SAMPLES)) / (float)(FADE_OUT_SAMPLES + 1) * 0.75;

        shadow_value[i & 3] = min(shadow_value[i & 3], depth_delta + fade_out);
    }

    // Apply the contrast value.
    // A value of 0 indicates a sample was exactly matched to the reference depth (and the result is fully shadowed)
    // We want some boost to this range, so samples don't have to exactly match to produce a full shadow.
    shadow_value = saturate(shadow_value * (Push.ShadowContrast) + (1 - Push.ShadowContrast));
    hard_shadow = saturate(hard_shadow * (Push.ShadowContrast) + (1 - Push.ShadowContrast));

    float result = 0;

    // Take the average of 4 samples, this is useful to reduces aliasing noise in the source depth, especially with long shadows.
    result = dot(shadow_value, 0.25);

    // If the first samples are always producing a hard shadow, then compute this value separately.
    result = min(hard_shadow, result);

    WriteOutput(write_xy, sampling_depth[0], result);
}
