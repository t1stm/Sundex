// Sun shadow cascades of the bridges among the paved roads.
import sundex;
import r3d_common;
import road_common;

struct RoadShadowPush { uint Cascade; };
[[vk::push_constant]] ConstantBuffer<RoadShadowPush> Shadow;

[shader("vertex")]
float4 vertexMain(RoadVertexIn v) : SV_Position
{
    return mul(float4(v.PositionAlong.xyz, 1.0), Frame.CascadeVP[Shadow.Cascade]);
}

[shader("fragment")]
void fragmentMain() {}
