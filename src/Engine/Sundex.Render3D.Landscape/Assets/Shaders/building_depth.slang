// Buildings: depth, with the normal and roughness for the final gather unless DEPTH_ONLY. FAR draws them as boxes.
import sundex;
import r3d_common;
import building_common;

struct BuildingDepthVertex
{
    float4 Pos : SV_Position;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD0;
#endif
};

#ifdef FAR
struct BuildingPush { uint First; };
[[vk::push_constant]] ConstantBuffer<BuildingPush> Draw;
[[vk::binding(10, 0)]] StructuredBuffer<BuildingBox> Boxes;

[shader("vertex")]
BuildingDepthVertex vertexMain(uint vid : SV_VertexID)
{
    BuildingPoint p = buildingBoxPoint(Boxes[Draw.First + vid / 30u], vid % 30u);
#else
[shader("vertex")]
BuildingDepthVertex vertexMain(BuildingVertexIn v)
{
    BuildingPoint p = buildingPoint(v);
#endif
    BuildingDepthVertex o;
    o.Pos = ViewClip(p.Position);
#ifndef DEPTH_ONLY
    o.Normal = p.Normal;
#endif
    return o;
}

#ifdef DEPTH_ONLY
[shader("fragment")]
void fragmentMain(BuildingDepthVertex i) {}
#else
[shader("fragment")]
float4 fragmentMain(BuildingDepthVertex i) : SV_Target0
{
    return float4(normalize(i.Normal), 0.85);
}
#endif
