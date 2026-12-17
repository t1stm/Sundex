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
// in full precision, with writes outside each MIP skipped.
import r3d_xegtao;

[[vk::binding(2, 0)]] Sampler2D SourceNDCDepth;   // reversed-Z depth
[[vk::binding(3, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDepth0;
[[vk::binding(4, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDepth1;
[[vk::binding(5, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDepth2;
[[vk::binding(6, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDepth3;
[[vk::binding(7, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDepth4;
[[vk::push_constant]] ConstantBuffer<GTAOConstants> Consts;

void StoreDepth(RWTexture2D<float> target, uint2 coord, float value)
{
    uint w, h;
    target.GetDimensions(w, h);
    if (all(coord < uint2(w, h))) target[coord] = value;
}

groupshared float g_scratchDepths[8][8];

// hard coded to 8x8; each thread computes 2x2 blocks so processing 16x16 block: Dispatch needs to be called with (width + 16-1) / 16, (height + 16-1) / 16
[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 dispatchThreadID3 : SV_DispatchThreadID, uint3 groupThreadID3 : SV_GroupThreadID)
{
    const GTAOConstants consts = Consts;
    const uint2 dispatchThreadID = dispatchThreadID3.xy;
    const uint2 groupThreadID = groupThreadID3.xy;

    // MIP 0
    const uint2 baseCoord = dispatchThreadID;
    const uint2 pixCoord = baseCoord * 2;
    float4 depths4 = SourceNDCDepth.GatherRed(float2(pixCoord * consts.ViewportPixelSize), int2(1, 1));
    float depth0 = XeGTAO_ClampDepth(XeGTAO_ScreenSpaceToViewSpaceDepth(depths4.w, consts));
    float depth1 = XeGTAO_ClampDepth(XeGTAO_ScreenSpaceToViewSpaceDepth(depths4.z, consts));
    float depth2 = XeGTAO_ClampDepth(XeGTAO_ScreenSpaceToViewSpaceDepth(depths4.x, consts));
    float depth3 = XeGTAO_ClampDepth(XeGTAO_ScreenSpaceToViewSpaceDepth(depths4.y, consts));
    StoreDepth(OutDepth0, pixCoord + uint2(0, 0), depth0);
    StoreDepth(OutDepth0, pixCoord + uint2(1, 0), depth1);
    StoreDepth(OutDepth0, pixCoord + uint2(0, 1), depth2);
    StoreDepth(OutDepth0, pixCoord + uint2(1, 1), depth3);

    // MIP 1
    float dm1 = XeGTAO_DepthMIPFilter(depth0, depth1, depth2, depth3, consts);
    StoreDepth(OutDepth1, baseCoord, dm1);
    g_scratchDepths[groupThreadID.x][groupThreadID.y] = dm1;

    GroupMemoryBarrierWithGroupSync();

    // MIP 2
    [branch]
    if (all((groupThreadID.xy % 2) == 0))
    {
        float inTL = g_scratchDepths[groupThreadID.x + 0][groupThreadID.y + 0];
        float inTR = g_scratchDepths[groupThreadID.x + 1][groupThreadID.y + 0];
        float inBL = g_scratchDepths[groupThreadID.x + 0][groupThreadID.y + 1];
        float inBR = g_scratchDepths[groupThreadID.x + 1][groupThreadID.y + 1];

        float dm2 = XeGTAO_DepthMIPFilter(inTL, inTR, inBL, inBR, consts);
        StoreDepth(OutDepth2, baseCoord / 2, dm2);
        g_scratchDepths[groupThreadID.x][groupThreadID.y] = dm2;
    }

    GroupMemoryBarrierWithGroupSync();

    // MIP 3
    [branch]
    if (all((groupThreadID.xy % 4) == 0))
    {
        float inTL = g_scratchDepths[groupThreadID.x + 0][groupThreadID.y + 0];
        float inTR = g_scratchDepths[groupThreadID.x + 2][groupThreadID.y + 0];
        float inBL = g_scratchDepths[groupThreadID.x + 0][groupThreadID.y + 2];
        float inBR = g_scratchDepths[groupThreadID.x + 2][groupThreadID.y + 2];

        float dm3 = XeGTAO_DepthMIPFilter(inTL, inTR, inBL, inBR, consts);
        StoreDepth(OutDepth3, baseCoord / 4, dm3);
        g_scratchDepths[groupThreadID.x][groupThreadID.y] = dm3;
    }

    GroupMemoryBarrierWithGroupSync();

    // MIP 4
    [branch]
    if (all((groupThreadID.xy % 8) == 0))
    {
        float inTL = g_scratchDepths[groupThreadID.x + 0][groupThreadID.y + 0];
        float inTR = g_scratchDepths[groupThreadID.x + 4][groupThreadID.y + 0];
        float inBL = g_scratchDepths[groupThreadID.x + 0][groupThreadID.y + 4];
        float inBR = g_scratchDepths[groupThreadID.x + 4][groupThreadID.y + 4];

        float dm4 = XeGTAO_DepthMIPFilter(inTL, inTR, inBL, inBR, consts);
        StoreDepth(OutDepth4, baseCoord / 8, dm4);
    }
}
