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
// Changed for Sundex: the shared parts of XeGTAO.h and XeGTAO.hlsli as a Slang module, for the passes in
// gtao_prefilter, gtao_main and gtao_denoise. Full precision only (lpfloat is float), the default constants
// (XE_GTAO_USE_DEFAULT_CONSTANTS), no bent normals, no debug views, and the noise of vaGTAO.hlsl's
// SpatioTemporalNoise.

public struct GTAOConstants
{
    public int2 ViewportSize;
    public float2 ViewportPixelSize;                  // .zw == 1.0 / ViewportSize.xy
    public float2 DepthUnpackConsts;
    public float2 CameraTanHalfFOV;
    public float2 NDCToViewMul;
    public float2 NDCToViewAdd;
    public float2 NDCToViewMul_x_PixelSize;
    public float EffectRadius;                       // world (viewspace) maximum size of the shadow
    public float EffectFalloffRange;
    public float RadiusMultiplier;
    public float Padding0;
    public float FinalValuePower;
    public float DenoiseBlurBeta;
    public float SampleDistributionPower;
    public float ThinOccluderCompensation;
    public float DepthMIPSamplingOffset;
    public int NoiseIndex;                         // frameIndex % 64 if using TAA or 0 otherwise
};

public static const uint XE_GTAO_DEPTH_MIP_LEVELS = 5;

public static const float XE_GTAO_DEFAULT_RADIUS_MULTIPLIER = 1.457;           // allows us to use different value as compared to ground truth radius to counter inherent screen space biases
public static const float XE_GTAO_DEFAULT_FALLOFF_RANGE = 0.615;               // distant samples contribute less
public static const float XE_GTAO_DEFAULT_SAMPLE_DISTRIBUTION_POWER = 2.0;     // small crevices more important than big surfaces
public static const float XE_GTAO_DEFAULT_THIN_OCCLUDER_COMPENSATION = 0.0;    // the new 'thickness heuristic' approach
public static const float XE_GTAO_DEFAULT_FINAL_VALUE_POWER = 2.2;             // modifies the final ambient occlusion value using power function - this allows some of the above heuristics to do different things
public static const float XE_GTAO_DEFAULT_DEPTH_MIP_SAMPLING_OFFSET = 3.30;    // main trade-off between performance (memory bandwidth) and quality (temporal stability is the first affected, thin objects next)
public static const float XE_GTAO_OCCLUSION_TERM_SCALE = 1.5;                  // for packing in UNORM (because raw, pre-denoised occlusion term can overshoot 1 but will later average out to 1)

public static const float XE_GTAO_PI = 3.1415926535897932384626433832795;
public static const float XE_GTAO_PI_HALF = 1.5707963267948966192313216916398;

// From https://www.shadertoy.com/view/3tB3z3 - except we're using R2 here
static const uint XE_HILBERT_LEVEL = 6u;
static const uint XE_HILBERT_WIDTH = 1u << XE_HILBERT_LEVEL;

public uint HilbertIndex(uint posX, uint posY)
{
    uint index = 0U;
    for (uint curLevel = XE_HILBERT_WIDTH / 2U; curLevel > 0U; curLevel /= 2U)
    {
        uint regionX = (posX & curLevel) > 0U ? 1u : 0u;
        uint regionY = (posY & curLevel) > 0U ? 1u : 0u;
        index += curLevel * curLevel * ((3U * regionX) ^ regionY);
        if (regionY == 0U)
        {
            if (regionX == 1U)
            {
                posX = uint((XE_HILBERT_WIDTH - 1U)) - posX;
                posY = uint((XE_HILBERT_WIDTH - 1U)) - posY;
            }
            uint temp = posX;
            posX = posY;
            posY = temp;
        }
    }
    return index;
}

// Hilbert curve driving R2 (see https://www.shadertoy.com/view/3tB3z3); without TAA, temporalIndex is always 0.
public float2 SpatioTemporalNoise(uint2 pixCoord, uint temporalIndex)
{
    uint index = HilbertIndex(pixCoord.x % XE_HILBERT_WIDTH, pixCoord.y % XE_HILBERT_WIDTH);
    index += 288 * (temporalIndex % 64); // why 288? tried out a few and that's the best so far (with XE_HILBERT_LEVEL 6U) - but there's probably better :)
    // R2 sequence - see http://extremelearning.com.au/unreasonable-effectiveness-of-quasirandom-sequences/
    return float2(frac(0.5 + index * float2(0.75487766624669276005, 0.5698402909980532659114)));
}

// Inputs are screen XY and viewspace depth, output is viewspace position
public float3 XeGTAO_ComputeViewspacePosition(const float2 screenPos, const float viewspaceDepth, const GTAOConstants consts)
{
    float3 ret;
    ret.xy = (consts.NDCToViewMul * screenPos.xy + consts.NDCToViewAdd) * viewspaceDepth;
    ret.z = viewspaceDepth;
    return ret;
}

// Changed for Sundex: reversed-Z with an infinite far plane, so the view depth is near / depth and
// DepthUnpackConsts.x is the near plane. The sky (0) comes out huge, for XeGTAO_ClampDepth.
public float XeGTAO_ScreenSpaceToViewSpaceDepth(const float screenDepth, const GTAOConstants consts)
{
    return consts.DepthUnpackConsts.x / max(screenDepth, 1e-20);
}

public float4 XeGTAO_CalculateEdges(const float centerZ, const float leftZ, const float rightZ, const float topZ, const float bottomZ)
{
    float4 edgesLRTB = float4(leftZ, rightZ, topZ, bottomZ) - (float)centerZ;

    float slopeLR = (edgesLRTB.y - edgesLRTB.x) * 0.5;
    float slopeTB = (edgesLRTB.w - edgesLRTB.z) * 0.5;
    float4 edgesLRTBSlopeAdjusted = edgesLRTB + float4(slopeLR, -slopeLR, slopeTB, -slopeTB);
    edgesLRTB = min(abs(edgesLRTB), abs(edgesLRTBSlopeAdjusted));
    return float4(saturate((1.25 - edgesLRTB / (centerZ * 0.011))));
}

// packing/unpacking for edges; 2 bits per edge mean 4 gradient values (0, 0.33, 0.66, 1) for smoother transitions!
public float XeGTAO_PackEdges(float4 edgesLRTB)
{
    edgesLRTB = round(saturate(edgesLRTB) * 2.9);
    return dot(edgesLRTB, float4(64.0 / 255.0, 16.0 / 255.0, 4.0 / 255.0, 1.0 / 255.0));
}

public float4 XeGTAO_UnpackEdges(float _packedVal)
{
    uint packedVal = (uint)(_packedVal * 255.5);
    float4 edgesLRTB;
    edgesLRTB.x = float((packedVal >> 6) & 0x03) / 3.0;          // there's really no need for mask (as it's an 8 bit input) but I'll leave it in so it doesn't cause any trouble in the future
    edgesLRTB.y = float((packedVal >> 4) & 0x03) / 3.0;
    edgesLRTB.z = float((packedVal >> 2) & 0x03) / 3.0;
    edgesLRTB.w = float((packedVal >> 0) & 0x03) / 3.0;

    return saturate(edgesLRTB);
}

public float3 XeGTAO_CalculateNormal(const float4 edgesLRTB, float3 pixCenterPos, float3 pixLPos, float3 pixRPos, float3 pixTPos, float3 pixBPos)
{
    // Get this pixel's viewspace normal
    float4 acceptedNormals = saturate(float4(edgesLRTB.x * edgesLRTB.z, edgesLRTB.z * edgesLRTB.y, edgesLRTB.y * edgesLRTB.w, edgesLRTB.w * edgesLRTB.x) + 0.01);

    pixLPos = normalize(pixLPos - pixCenterPos);
    pixRPos = normalize(pixRPos - pixCenterPos);
    pixTPos = normalize(pixTPos - pixCenterPos);
    pixBPos = normalize(pixBPos - pixCenterPos);

    float3 pixelNormal = acceptedNormals.x * cross(pixLPos, pixTPos) +
                       + acceptedNormals.y * cross(pixTPos, pixRPos) +
                       + acceptedNormals.z * cross(pixRPos, pixBPos) +
                       + acceptedNormals.w * cross(pixBPos, pixLPos);
    pixelNormal = normalize(pixelNormal);

    return pixelNormal;
}

// http://h14s.p5r.org/2012/09/0x5f3759df.html, [Drobot2014a] Low Level Optimizations for GCN, https://blog.selfshadow.com/publications/s2016-shading-course/activision/s2016_pbs_activision_occlusion.pdf slide 63
public float XeGTAO_FastSqrt(float x)
{
    return (float)(asfloat(0x1fbd1df5 + (asint(x) >> 1)));
}

// input [-1, 1] and output [0, PI], from https://seblagarde.wordpress.com/2014/12/01/inverse-trigonometric-functions-gpu-optimization-for-amd-gcn-architecture/
public float XeGTAO_FastACos(float inX)
{
    const float PI = 3.141593;
    const float HALF_PI = 1.570796;
    float x = abs(inX);
    float res = -0.156583 * x + HALF_PI;
    res *= XeGTAO_FastSqrt(1.0 - x);
    return (inX >= 0) ? res : PI - res;
}

// weighted average depth filter
public float XeGTAO_DepthMIPFilter(float depth0, float depth1, float depth2, float depth3, const GTAOConstants consts)
{
    float maxDepth = max(max(depth0, depth1), max(depth2, depth3));

    const float depthRangeScaleFactor = 0.75; // found empirically :)
    const float effectRadius = depthRangeScaleFactor * (float)consts.EffectRadius * (float)XE_GTAO_DEFAULT_RADIUS_MULTIPLIER;
    const float falloffRange = (float)XE_GTAO_DEFAULT_FALLOFF_RANGE * effectRadius;
    const float falloffFrom = effectRadius * ((float)1 - (float)consts.EffectFalloffRange);
    // fadeout precompute optimisation
    const float falloffMul = (float)-1.0 / (falloffRange);
    const float falloffAdd = falloffFrom / (falloffRange) + (float)1.0;

    float weight0 = saturate((maxDepth - depth0) * falloffMul + falloffAdd);
    float weight1 = saturate((maxDepth - depth1) * falloffMul + falloffAdd);
    float weight2 = saturate((maxDepth - depth2) * falloffMul + falloffAdd);
    float weight3 = saturate((maxDepth - depth3) * falloffMul + falloffAdd);

    float weightSum = weight0 + weight1 + weight2 + weight3;
    return (weight0 * depth0 + weight1 * depth1 + weight2 * depth2 + weight3 * depth3) / weightSum;
}

// Changed for Sundex: the sky (an infinite view depth under reversed-Z) is clamped to 100 km rather than to the
// float range, so the filters and positions built from it stay finite.
public float XeGTAO_ClampDepth(float depth)
{
    return clamp(depth, 0.0, 1.0e5);
}
