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
// (FinalApply picks), without bent normals. The last pass packs the AO into the low 8 bits
// of the reversed-Z depth it belongs to, which r3d_lighting unpacks (as with contact_shadows).
import r3d_xegtao;

[[vk::binding(2, 0)]] Sampler2D SourceAOTerm;
[[vk::binding(3, 0)]] Sampler2D SourceEdges;
[[vk::binding(4, 0)]] [[vk::image_format("unknown")]] RWTexture2D<float> OutputTexture; // r8, or r32f for the last pass
[[vk::binding(5, 0)]] Sampler2D SourceNDCDepth;

struct DenoisePush
{
    GTAOConstants Consts;
    uint FinalApply;
    uint3 Pad;
};
[[vk::push_constant]] ConstantBuffer<DenoisePush> Push;

typealias AOTermType = float;             // .x is visibility term

void XeGTAO_AddSample(AOTermType ssaoValue, float edgeValue, inout AOTermType sum, inout float sumWeight)
{
    float weight = edgeValue;

    sum += (weight * ssaoValue);
    sumWeight += weight;
}

void XeGTAO_Output(int2 pixCoord, AOTermType outputValue, const bool finalApply)
{
    if (any(pixCoord >= Push.Consts.ViewportSize)) return;
    if (finalApply)
    {
        outputValue *= (float)XE_GTAO_OCCLUSION_TERM_SCALE;
        float depth = SourceNDCDepth.Load(int3(pixCoord, 0)).r;
        OutputTexture[pixCoord] = asfloat((asuint(depth) & ~0xFFu) | uint(round(saturate(outputValue) * 255.0)));
    }
    else
    {
        OutputTexture[pixCoord] = outputValue;
    }
}

void XeGTAO_DecodeGatherPartial(const float4 packedValue, out AOTermType outDecoded[4])
{
    for (int i = 0; i < 4; i++)
        outDecoded[i] = packedValue[i];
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

    AOTermType visQ0[4];    XeGTAO_DecodeGatherPartial(SourceAOTerm.GatherRed(gatherCenter, int2(0, 0)), visQ0);
    AOTermType visQ1[4];    XeGTAO_DecodeGatherPartial(SourceAOTerm.GatherRed(gatherCenter, int2(2, 0)), visQ1);
    AOTermType visQ2[4];    XeGTAO_DecodeGatherPartial(SourceAOTerm.GatherRed(gatherCenter, int2(0, 2)), visQ2);
    AOTermType visQ3[4];    XeGTAO_DecodeGatherPartial(SourceAOTerm.GatherRed(gatherCenter, int2(2, 2)), visQ3);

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
        AOTermType ssaoValue = (side == 0) ? (visQ0[1]) : (visQ1[0]);
        AOTermType ssaoValueL = (side == 0) ? (visQ0[0]) : (visQ0[1]);
        AOTermType ssaoValueT = (side == 0) ? (visQ0[2]) : (visQ1[3]);
        AOTermType ssaoValueR = (side == 0) ? (visQ1[0]) : (visQ1[1]);
        AOTermType ssaoValueB = (side == 0) ? (visQ2[2]) : (visQ3[3]);
        AOTermType ssaoValueTL = (side == 0) ? (visQ0[3]) : (visQ0[2]);
        AOTermType ssaoValueBR = (side == 0) ? (visQ3[3]) : (visQ3[2]);
        AOTermType ssaoValueTR = (side == 0) ? (visQ1[3]) : (visQ1[2]);
        AOTermType ssaoValueBL = (side == 0) ? (visQ2[3]) : (visQ2[2]);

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
