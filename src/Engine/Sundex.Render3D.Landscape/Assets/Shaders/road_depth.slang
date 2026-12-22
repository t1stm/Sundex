// Paved roads: depth, with the normal and roughness for the final gather unless DEPTH_ONLY.
import sundex;
import r3d_common;
import road_common;

struct RoadDepthVertex
{
    float4 Pos : SV_Position;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD0;
#endif
};

[shader("vertex")]
RoadDepthVertex vertexMain(RoadVertexIn v)
{
    RoadDepthVertex o;
    o.Pos = roadClipPosition(v.PositionAlong.xyz);
#ifndef DEPTH_ONLY
    o.Normal = v.NormalSide.xyz;
#endif
    return o;
}

#ifdef DEPTH_ONLY
[shader("fragment")]
void fragmentMain(RoadDepthVertex i) {}
#else
[shader("fragment")]
float4 fragmentMain(RoadDepthVertex i) : SV_Target0
{
    return float4(normalize(i.Normal), 0.85);
}
#endif
