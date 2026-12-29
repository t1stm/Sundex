// How custom geometry that the forward pass shades hands its normal over in the visibility buffer (vis_common), from
// ICustomGeometry3D.DrawVisFallbackDepth.
module vis_forward;

import r3d_common;

public static const uint VisForwardFallback = 15u; // the kind of pixel, next to vis_common's

// word 0: [31:28] VisForwardFallback, [27] whether the wind moves it, [23:16] the roughness, [15:0] the depth as a half
// word 1: the normal (EncodeOctahedral)
public uint2 VisForwardPixel(float3 normal, float roughness, bool foliage, float depth)
{
    return uint2(VisForwardFallback << 28u | (foliage ? 1u << 27u : 0u) | uint(saturate(roughness) * 255.0 + 0.5) << 16u | f32tof16(depth),
        EncodeOctahedral(normal));
}

public bool IsForwardPixel(uint2 vis) { return vis.x >> 28u == VisForwardFallback; }

// Whether a sample at this depth still shows it. Geometry of a late depth prepass can be in front, which only writes depth.
// The margin is for the half's precision and for what the depth changes from the pixel's center to a sample.
public bool ShowsForwardPixel(uint2 vis, float depth) { return depth <= HalfToFloat(vis.x & 0xFFFFu) * 1.02; }

// As depth_normal writes it: the normal, and the roughness with 2 added if the wind moves it.
public float4 ForwardPixelNormalRoughness(uint2 vis)
{
    return float4(DecodeOctahedral(vis.y), float((vis.x >> 16u) & 0xFFu) / 255.0 + float((vis.x >> 27u) & 1u) * 2.0);
}
