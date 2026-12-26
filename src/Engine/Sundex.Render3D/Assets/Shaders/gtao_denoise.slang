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
// Changed for Sundex: XeGTAO_Denoise and vaGTAO.hlsl's CSDenoisePass / CSDenoiseLastPass as one compute shader
// (FinalApply picks), with bent normals. The last pass packs the AO into the low 8 bits
// of the reversed-Z depth it belongs to, which r3d_lighting unpacks (as with contact_shadows), and writes the bent
// normal to its own texture.
import r3d_xegtao;

[[vk::binding(2, 0)]] Sampler2D SourceAOTerm;
[[vk::binding(3, 0)]] Sampler2D SourceEdges;
[[vk::binding(4, 0)]] [[vk::image_format("unknown")]] RWTexture2D<float4> OutputTexture; // r8, rgba8 with bent normals, or r32f for the last pass
[[vk::binding(5, 0)]] Sampler2D SourceNDCDepth;
[[vk::binding(6, 0)]] [[vk::image_format("unknown")]] RWTexture2D<float4> OutBentNormal; // rgba8, written by the last pass with BentNormals

[SpecializationConstant] const bool BentNormals = false; // the working terms hold bent normals too, which are filtered along

struct DenoisePush
{
    GTAOConstants Consts;
    uint FinalApply;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};
[[vk::push_constant]] ConstantBuffer<DenoisePush> Push;

typealias AOTermType = float4;            // .xyz is the view-space bent normal, .w the visibility term

void XeGTAO_AddSample(AOTermType ssaoValue, float edgeValue, inout AOTermType sum, inout float sumWeight)
{
    float weight = edgeValue;

    sum += (weight * ssaoValue);
    sumWeight += weight;
}

void XeGTAO_Output(int2 pixCoord, AOTermType outputValue, const bool finalApply)
{
    if (any(pixCoord >= Push.Consts.ViewportSize)) return;
    float3 bentNormal = 0.0;
    if (BentNormals)
    {
        // Two opposite neighbours can cancel out, which leaves no direction to normalize.
        float bentLength = length(outputValue.xyz);
        bentNormal = (bentLength > 1e-3 ? outputValue.xyz / bentLength : float3(0.0, 0.0, -1.0)) * 0.5 + 0.5;
    }
    if (finalApply)
    {
        if (BentNormals) OutBentNormal[pixCoord] = float4(bentNormal, 1.0);
        outputValue.w *= (float)XE_GTAO_OCCLUSION_TERM_SCALE;
        float depth = SourceNDCDepth.Load(int3(pixCoord, 0)).r;
        OutputTexture[pixCoord] = asfloat((asuint(depth) & ~0xFFu) | uint(round(saturate(outputValue.w) * 255.0)));
    }
    else
    {
        OutputTexture[pixCoord] = float4(outputValue.w, bentNormal);
    }
}

// Changed for Sundex: bent normals take four channels, so those working terms are loaded one by one instead of gathered.
AOTermType LoadTerm(int2 pixel)
{
    float4 packed = SourceAOTerm.Load(int3(clamp(pixel, int2(0), Push.Consts.ViewportSize - 1), 0));
    return float4(packed.yzw * 2.0 - 1.0, packed.x);
}

// we're computing 2 horizontal pixels at a time (performance optimization)
[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 dispatchThreadID : SV_DispatchThreadID)
{
    const GTAOConstants consts = Push.Consts;
    const bool finalApply = Push.FinalApply != 0u;
    const uint2 pixCoordBase = dispatchThreadID.xy * uint2(2, 1);

    const float blurAmount = (finalApply) ? ((float)consts.DenoiseBlurBeta) : ((float)consts.DenoiseBlurBeta / (float)5.0);
    const float diagWeight = 0.85 * 0.5;

    AOTermType aoTerm[2];   // pixel pixCoordBase and pixel pixCoordBase + int2( 1, 0 )
    float4 edgesC_LRTB[2];
    float weightTL[2];
    float weightTR[2];
    float weightBL[2];
    float weightBR[2];

    // gather edge and visibility quads, used later
    const float2 gatherCenter = float2(pixCoordBase.x, pixCoordBase.y) * consts.ViewportPixelSize;
    float4 edgesQ0 = SourceEdges.GatherRed(gatherCenter, int2(0, 0));
    float4 edgesQ1 = SourceEdges.GatherRed(gatherCenter, int2(2, 0));
    float4 edgesQ2 = SourceEdges.GatherRed(gatherCenter, int2(1, 2));

    // The rows above, at and below the two pixels, from the column left of them to the one right of them.
    AOTermType above[4], middle[4], below[4];
    if (BentNormals)
    {
        [unroll]
        for (int column = 0; column < 4; column++)
        {
            int2 pixel = int2(pixCoordBase) + int2(column - 1, 0);
            above[column] = LoadTerm(pixel + int2(0, -1));
            middle[column] = LoadTerm(pixel);
            below[column] = LoadTerm(pixel + int2(0, 1));
        }
    }
    else
    {
        // A gather returns the texels at (0, 1), (1, 1), (1, 0) and (0, 0) of its quad, in that order.
        [unroll]
        for (int first = 0; first < 4; first += 2)
        {
            float4 upper = first == 0 ? SourceAOTerm.GatherRed(gatherCenter, int2(0, 0)) : SourceAOTerm.GatherRed(gatherCenter, int2(2, 0));
            float4 lower = first == 0 ? SourceAOTerm.GatherRed(gatherCenter, int2(0, 2)) : SourceAOTerm.GatherRed(gatherCenter, int2(2, 2));
            above[first] = float4(0.0, 0.0, 0.0, upper.w);
            above[first + 1] = float4(0.0, 0.0, 0.0, upper.z);
            middle[first] = float4(0.0, 0.0, 0.0, upper.x);
            middle[first + 1] = float4(0.0, 0.0, 0.0, upper.y);
            below[first] = float4(0.0, 0.0, 0.0, lower.w);
            below[first + 1] = float4(0.0, 0.0, 0.0, lower.z);
        }
    }

    for (int side = 0; side < 2; side++)
    {
        const int2 pixCoord = int2(pixCoordBase.x + side, pixCoordBase.y);

        float4 edgesL_LRTB = XeGTAO_UnpackEdges((side == 0) ? (edgesQ0.x) : (edgesQ0.y));
        float4 edgesT_LRTB = XeGTAO_UnpackEdges((side == 0) ? (edgesQ0.z) : (edgesQ1.w));
        float4 edgesR_LRTB = XeGTAO_UnpackEdges((side == 0) ? (edgesQ1.x) : (edgesQ1.y));
        float4 edgesB_LRTB = XeGTAO_UnpackEdges((side == 0) ? (edgesQ2.w) : (edgesQ2.z));

        edgesC_LRTB[side] = XeGTAO_UnpackEdges((side == 0) ? (edgesQ0.y) : (edgesQ1.x));

        // Edges aren't perfectly symmetrical: edge detection algorithm does not guarantee that a left edge on the right pixel will match the right edge on the left pixel (although
        // they will match in majority of cases). This line further enforces the symmetricity, creating a slightly sharper blur. Works real nice with TAA.
        edgesC_LRTB[side] *= float4(edgesL_LRTB.y, edgesR_LRTB.x, edgesT_LRTB.w, edgesB_LRTB.z);

        // this allows some small amount of AO leaking from neighbours if there are 3 or 4 edges; this reduces both spatial and temporal aliasing
        const float leak_threshold = 2.5; const float leak_strength = 0.5;
        float edginess = (saturate(4.0 - leak_threshold - dot(edgesC_LRTB[side], 1.0)) / (4 - leak_threshold)) * leak_strength;
        edgesC_LRTB[side] = saturate(edgesC_LRTB[side] + edginess);

        // for diagonals; used by first and second pass
        weightTL[side] = diagWeight * (edgesC_LRTB[side].x * edgesL_LRTB.z + edgesC_LRTB[side].z * edgesT_LRTB.x);
        weightTR[side] = diagWeight * (edgesC_LRTB[side].z * edgesT_LRTB.y + edgesC_LRTB[side].y * edgesR_LRTB.z);
        weightBL[side] = diagWeight * (edgesC_LRTB[side].w * edgesB_LRTB.x + edgesC_LRTB[side].x * edgesL_LRTB.w);
        weightBR[side] = diagWeight * (edgesC_LRTB[side].y * edgesR_LRTB.w + edgesC_LRTB[side].w * edgesB_LRTB.y);

        // first pass
        AOTermType ssaoValue = middle[side + 1];
        AOTermType ssaoValueL = middle[side];
        AOTermType ssaoValueT = above[side + 1];
        AOTermType ssaoValueR = middle[side + 2];
        AOTermType ssaoValueB = below[side + 1];
        AOTermType ssaoValueTL = above[side];
        AOTermType ssaoValueBR = below[side + 2];
        AOTermType ssaoValueTR = above[side + 2];
        AOTermType ssaoValueBL = below[side];

        float sumWeight = blurAmount;
        AOTermType sum = ssaoValue * sumWeight;

        XeGTAO_AddSample(ssaoValueL, edgesC_LRTB[side].x, sum, sumWeight);
        XeGTAO_AddSample(ssaoValueR, edgesC_LRTB[side].y, sum, sumWeight);
        XeGTAO_AddSample(ssaoValueT, edgesC_LRTB[side].z, sum, sumWeight);
        XeGTAO_AddSample(ssaoValueB, edgesC_LRTB[side].w, sum, sumWeight);

        XeGTAO_AddSample(ssaoValueTL, weightTL[side], sum, sumWeight);
        XeGTAO_AddSample(ssaoValueTR, weightTR[side], sum, sumWeight);
        XeGTAO_AddSample(ssaoValueBL, weightBL[side], sum, sumWeight);
        XeGTAO_AddSample(ssaoValueBR, weightBR[side], sum, sumWeight);

        aoTerm[side] = sum / sumWeight;

        XeGTAO_Output(pixCoord, aoTerm[side], finalApply);
    }
}
