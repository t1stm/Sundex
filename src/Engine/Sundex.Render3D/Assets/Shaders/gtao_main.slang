///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2016-2021, Intel Corporation 
// 
// SPDX-License-Identifier: MIT
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
//
// XeGTAO is based on GTAO/GTSO "Jimenez et al. / Practical Real-Time Strategies for Accurate Indirect Occlusion", 
// https://www.activision.com/cdn/research/Practical_Real_Time_Strategies_for_Accurate_Indirect_Occlusion_NEW%20VERSION_COLOR.pdf
// 
// Implementation:  Filip Strugar (filip.strugar@intel.com), Steve Mccalla <stephen.mccalla@intel.com>
// Version:         1.30
// Details:         https://github.com/GameTechDev/XeGTAO
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
//
// The license is in LICENSE-xegtao.txt next to this file.
//
// Changed for Sundex: XeGTAO_PrefilterDepths16x16 and vaGTAO.hlsl's CSPrefilterDepths16x16 as one compute shader,
// Changed for Sundex: XeGTAO_MainPass and vaGTAO.hlsl's CSGTAOHigh (3 slices, 3 steps) as one compute shader, in
// full precision with the default constants. Normals come from the depth in place
// (XE_GTAO_GENERATE_NORMALS_INPLACE, with XE_GTAO_FP32_DEPTHS). The point-clamp MIP sampling is a Load from the
// nearest MIP.
import r3d_xegtao;

[[vk::binding(2, 0)]] Sampler2D SourceViewspaceDepth;   // 5 MIPs from gtao_prefilter
[[vk::binding(3, 0)]] [[vk::image_format("unknown")]] RWTexture2D<float4> OutWorkingAOTerm; // r8 for the visibility, or rgba8 with the view-space bent normal in yzw
[[vk::binding(4, 0)]] [[vk::image_format("r8")]] RWTexture2D<float> OutWorkingEdges;
[[vk::push_constant]] ConstantBuffer<GTAOConstants> Consts;

[SpecializationConstant] const bool BentNormals = false;

static const float SliceCount = 3;
static const float StepsPerSlice = 3;

// What SampleLevel with a point, point, point, clamp sampler reads.
float SampleViewspaceDepth(float2 uv, float mipLevel)
{
    uint mip = min(uint(mipLevel + 0.5), XE_GTAO_DEPTH_MIP_LEVELS - 1u);
    uint w, h, levels;
    SourceViewspaceDepth.GetDimensions(mip, w, h, levels);
    int2 texel = clamp(int2(floor(uv * float2(w, h))), int2(0, 0), int2(int(w), int(h)) - 1);
    return SourceViewspaceDepth.Load(int3(texel, int(mip))).r;
}

void XeGTAO_OutputWorkingTerm(const uint2 pixCoord, float visibility, float3 bentNormal)
{
    visibility = saturate(visibility / float(XE_GTAO_OCCLUSION_TERM_SCALE));
    OutWorkingAOTerm[pixCoord] = float4(visibility, bentNormal * 0.5 + 0.5);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 dispatchThreadID : SV_DispatchThreadID)
{
    const GTAOConstants consts = Consts;
    const uint2 pixCoord = dispatchThreadID.xy;
    if (any(pixCoord >= uint2(consts.ViewportSize))) return;
    const float sliceCount = SliceCount;
    const float stepsPerSlice = StepsPerSlice;
    const float2 localNoise = SpatioTemporalNoise(pixCoord, uint(consts.NoiseIndex));

    float2 normalizedScreenPos = (pixCoord + 0.5) * consts.ViewportPixelSize;

    float4 valuesUL = SourceViewspaceDepth.GatherRed(float2(pixCoord * consts.ViewportPixelSize));
    float4 valuesBR = SourceViewspaceDepth.GatherRed(float2(pixCoord * consts.ViewportPixelSize), int2(1, 1));

    // viewspace Z at the center
    float viewspaceZ = valuesUL.y;

    // viewspace Zs left top right bottom
    const float pixLZ = valuesUL.x;
    const float pixTZ = valuesUL.z;
    const float pixRZ = valuesBR.z;
    const float pixBZ = valuesBR.x;

    float4 edgesLRTB = XeGTAO_CalculateEdges((float)viewspaceZ, (float)pixLZ, (float)pixRZ, (float)pixTZ, (float)pixBZ);
    OutWorkingEdges[pixCoord] = XeGTAO_PackEdges(edgesLRTB);

    // Changed for Sundex: nothing occludes the sky, which gtao_prefilter clamps to 1e5.
    if (viewspaceZ >= 9.9e4)
    {
        XeGTAO_OutputWorkingTerm(pixCoord, 1.0, float3(0.0, 0.0, -1.0));
        return;
    }

    // XE_GTAO_GENERATE_NORMALS_INPLACE
    float3 CENTER = XeGTAO_ComputeViewspacePosition(normalizedScreenPos, viewspaceZ, consts);
    float3 LEFT = XeGTAO_ComputeViewspacePosition(normalizedScreenPos + float2(-1, 0) * consts.ViewportPixelSize, pixLZ, consts);
    float3 RIGHT = XeGTAO_ComputeViewspacePosition(normalizedScreenPos + float2(1, 0) * consts.ViewportPixelSize, pixRZ, consts);
    float3 TOP = XeGTAO_ComputeViewspacePosition(normalizedScreenPos + float2(0, -1) * consts.ViewportPixelSize, pixTZ, consts);
    float3 BOTTOM = XeGTAO_ComputeViewspacePosition(normalizedScreenPos + float2(0, 1) * consts.ViewportPixelSize, pixBZ, consts);
    float3 viewspaceNormal = (float3)XeGTAO_CalculateNormal(edgesLRTB, CENTER, LEFT, RIGHT, TOP, BOTTOM);

    // Move center pixel slightly towards camera to avoid imprecision artifacts due to depth buffer imprecision; offset depends on depth texture format used
    viewspaceZ *= 0.99999;     // this is good for FP32 depth buffer

    const float3 pixCenterPos = XeGTAO_ComputeViewspacePosition(normalizedScreenPos, viewspaceZ, consts);
    const float3 viewVec = (float3)normalize(-pixCenterPos);

    const float effectRadius = (float)consts.EffectRadius * (float)XE_GTAO_DEFAULT_RADIUS_MULTIPLIER;
    const float sampleDistributionPower = (float)XE_GTAO_DEFAULT_SAMPLE_DISTRIBUTION_POWER;
    const float thinOccluderCompensation = (float)XE_GTAO_DEFAULT_THIN_OCCLUDER_COMPENSATION;
    const float falloffRange = (float)XE_GTAO_DEFAULT_FALLOFF_RANGE * effectRadius;

    const float falloffFrom = effectRadius * ((float)1 - (float)consts.EffectFalloffRange);

    // fadeout precompute optimisation
    const float falloffMul = (float)-1.0 / (falloffRange);
    const float falloffAdd = falloffFrom / (falloffRange) + (float)1.0;

    float visibility = 0;
    float3 bentNormal = 0;

    // see "Algorithm 1" in https://www.activision.com/cdn/research/Practical_Real_Time_Strategies_for_Accurate_Indirect_Occlusion_NEW%20VERSION_COLOR.pdf
    {
        const float noiseSlice = (float)localNoise.x;
        const float noiseSample = (float)localNoise.y;

        // quality settings / tweaks / hacks
        const float pixelTooCloseThreshold = 1.3;      // if the offset is under approx pixel size (pixelTooCloseThreshold), push it out to the minimum distance

        // approx viewspace pixel size at pixCoord; approximation of NDCToViewspace( normalizedScreenPos.xy + consts.ViewportPixelSize.xy, pixCenterPos.z ).xy - pixCenterPos.xy;
        const float2 pixelDirRBViewspaceSizeAtCenterZ = viewspaceZ.xx * consts.NDCToViewMul_x_PixelSize;

        float screenspaceRadius = effectRadius / (float)pixelDirRBViewspaceSizeAtCenterZ.x;

        // fade out for small screen radii
        visibility += saturate((10 - screenspaceRadius) / 100) * 0.5;

        // this is the min distance to start sampling from to avoid sampling from the center pixel (no useful data obtained from sampling center pixel)
        const float minS = (float)pixelTooCloseThreshold / screenspaceRadius;

        //[unroll]
        for (float slice = 0; slice < sliceCount; slice++)
        {
            float sliceK = (slice + noiseSlice) / sliceCount;
            // lines 5, 6 from the paper
            float phi = sliceK * XE_GTAO_PI;
            float cosPhi = cos(phi);
            float sinPhi = sin(phi);
            float2 omega = float2(cosPhi, -sinPhi);       //lpfloat2 on omega causes issues with big radii

            // convert to screen units (pixels) for later use
            omega *= screenspaceRadius;

            // line 8 from the paper
            const float3 directionVec = float3(cosPhi, sinPhi, 0);

            // line 9 from the paper
            const float3 orthoDirectionVec = directionVec - (dot(directionVec, viewVec) * viewVec);

            // line 10 from the paper
            //axisVec is orthogonal to directionVec and viewVec, used to define projectedNormal
            const float3 axisVec = normalize(cross(orthoDirectionVec, viewVec));

            // line 11 from the paper
            float3 projectedNormalVec = viewspaceNormal - axisVec * dot(viewspaceNormal, axisVec);

            // line 13 from the paper
            float signNorm = (float)sign(dot(orthoDirectionVec, projectedNormalVec));

            // line 14 from the paper
            float projectedNormalVecLength = max(length(projectedNormalVec), 1e-5);
            float cosNorm = (float)saturate(dot(projectedNormalVec, viewVec) / projectedNormalVecLength);

            // line 15 from the paper
            float n = signNorm * XeGTAO_FastACos(cosNorm);

            // this is a lower weight target; not using -1 as in the original paper because it is under horizon, so a 'weight' has different meaning based on the normal
            const float lowHorizonCos0 = cos(n + XE_GTAO_PI_HALF);
            const float lowHorizonCos1 = cos(n - XE_GTAO_PI_HALF);

            // lines 17, 18 from the paper, manually unrolled the 'side' loop
            float horizonCos0 = lowHorizonCos0; //-1;
            float horizonCos1 = lowHorizonCos1; //-1;

            [unroll]
            for (float step = 0; step < stepsPerSlice; step++)
            {
                // R1 sequence (http://extremelearning.com.au/unreasonable-effectiveness-of-quasirandom-sequences/)
                const float stepBaseNoise = float(slice + step * stepsPerSlice) * 0.6180339887498948482; // <- this should unroll
                float stepNoise = frac(noiseSample + stepBaseNoise);

                // approx line 20 from the paper, with added noise
                float s = (step + stepNoise) / (stepsPerSlice); // + (lpfloat2)1e-6f);

                // additional distribution modifier
                s = (float)pow(s, (float)sampleDistributionPower);

                // avoid sampling center pixel
                s += minS;

                // approx lines 21-22 from the paper, unrolled
                float2 sampleOffset = s * omega;

                float sampleOffsetLength = length(sampleOffset);

                // note: when sampling, using point_point_point or point_point_linear sampler works, but linear_linear_linear will cause unwanted interpolation between neighbouring depth values on the same MIP level!
                const float mipLevel = (float)clamp(log2(sampleOffsetLength) - consts.DepthMIPSamplingOffset, 0, XE_GTAO_DEPTH_MIP_LEVELS);

                // Snap to pixel center (more correct direction math, avoids artifacts due to sampling pos not matching depth texel center - messes up slope - but adds other
                // artifacts due to them being pushed off the slice). Also use full precision for high res cases.
                sampleOffset = round(sampleOffset) * (float2)consts.ViewportPixelSize;

                float2 sampleScreenPos0 = normalizedScreenPos + sampleOffset;
                float SZ0 = SampleViewspaceDepth(sampleScreenPos0, mipLevel);
                float3 samplePos0 = XeGTAO_ComputeViewspacePosition(sampleScreenPos0, SZ0, consts);

                float2 sampleScreenPos1 = normalizedScreenPos - sampleOffset;
                float SZ1 = SampleViewspaceDepth(sampleScreenPos1, mipLevel);
                float3 samplePos1 = XeGTAO_ComputeViewspacePosition(sampleScreenPos1, SZ1, consts);

                float3 sampleDelta0 = (samplePos0 - float3(pixCenterPos)); // using lpfloat for sampleDelta causes precision issues
                float3 sampleDelta1 = (samplePos1 - float3(pixCenterPos)); // using lpfloat for sampleDelta causes precision issues
                float sampleDist0 = (float)length(sampleDelta0);
                float sampleDist1 = (float)length(sampleDelta1);

                // approx lines 23, 24 from the paper, unrolled
                float3 sampleHorizonVec0 = (float3)(sampleDelta0 / sampleDist0);
                float3 sampleHorizonVec1 = (float3)(sampleDelta1 / sampleDist1);

                // any sample out of radius should be discarded - also use fallof range for smooth transitions; this is a modified idea from "4.3 Implementation details, Bounding the sampling area"
                float weight0 = saturate(sampleDist0 * falloffMul + falloffAdd);
                float weight1 = saturate(sampleDist1 * falloffMul + falloffAdd);

                // sample horizon cos
                float shc0 = (float)dot(sampleHorizonVec0, viewVec);
                float shc1 = (float)dot(sampleHorizonVec1, viewVec);

                // discard unwanted samples
                shc0 = lerp(lowHorizonCos0, shc0, weight0); // this would be more correct but too expensive: cos(lerp( acos(lowHorizonCos0), acos(shc0), weight0 ));
                shc1 = lerp(lowHorizonCos1, shc1, weight1); // this would be more correct but too expensive: cos(lerp( acos(lowHorizonCos1), acos(shc1), weight1 ));

                // this is a version where thicknessHeuristic is completely disabled
                horizonCos0 = max(horizonCos0, shc0);
                horizonCos1 = max(horizonCos1, shc1);
            }

            // I can't figure out the slight overdarkening on high slopes, so I'm adding this fudge - in the training set, 0.05 is close (PSNR 21.34) to disabled (PSNR 21.45)
            projectedNormalVecLength = lerp(projectedNormalVecLength, 1, 0.05);

            // line ~27, unrolled
            float h0 = -XeGTAO_FastACos((float)horizonCos1);
            float h1 = XeGTAO_FastACos((float)horizonCos0);
            float iarc0 = ((float)cosNorm + (float)2 * (float)h0 * (float)sin(n) - (float)cos((float)2 * (float)h0 - n)) / (float)4;
            float iarc1 = ((float)cosNorm + (float)2 * (float)h1 * (float)sin(n) - (float)cos((float)2 * (float)h1 - n)) / (float)4;
            float localVisibility = (float)projectedNormalVecLength * (float)(iarc0 + iarc1);
            visibility += localVisibility;

            if (!BentNormals) continue;

            // "Algorithm 2", which computes bent normals. Changed for Sundex: the paper's rotation takes (0, 0, -1) to
            // viewVec, which only turns directionVec into the slice's own axis at the screen's center. The slice's
            // axes are already here, so the vector is built on them.
            float t0 = (6 * sin(h0 - n) - sin(3 * h0 - n) + 6 * sin(h1 - n) - sin(3 * h1 - n) + 16 * sin(n) - 3 * (sin(h0 + n) + sin(h1 + n))) / 12;
            float t1 = (-cos(3 * h0 - n) - cos(3 * h1 - n) + 8 * cos(n) - 3 * (cos(h0 + n) + cos(h1 + n))) / 12;
            bentNormal += (normalize(orthoDirectionVec) * t0 + viewVec * t1) * projectedNormalVecLength;
        }
        visibility /= (float)sliceCount;
        visibility = pow(visibility, (float)consts.FinalValuePower);
        visibility = max((float)0.03, visibility); // disallow total occlusion (which wouldn't make any sense anyhow since pixel is visible but also helps with packing bent normals)
    }

    if (BentNormals)
    {
        // Every direction blocked leaves no bent normal.
        float bentLength = length(bentNormal);
        bentNormal = bentLength > 1e-4 ? bentNormal / bentLength : viewspaceNormal;
    }
    XeGTAO_OutputWorkingTerm(pixCoord, visibility, bentNormal);
}
