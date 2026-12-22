// Roads and tracks far away: depth, with the normal and roughness for the final gather unless DEPTH_ONLY.
import sundex;
import r3d_common;
import road_far_common;

struct FarRoadDepthVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
};

[shader("vertex")]
FarRoadDepthVertex vertexMain(FarRoadVertexIn v)
{
    FarRoadDepthVertex o;
    o.Pos = farRoadClipPosition(v.PositionTexture.xyz);
    o.WorldPos = v.PositionTexture.xyz;
    return o;
}

#ifdef DEPTH_ONLY
[shader("fragment")]
void fragmentMain(FarRoadDepthVertex i) { hideNear(i.WorldPos); }
#else
[shader("fragment")]
float4 fragmentMain(FarRoadDepthVertex i) : SV_Target0
{
    hideNear(i.WorldPos);
    return float4(0.0, 1.0, 0.0, 0.85);
}
#endif
