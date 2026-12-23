// Sun shadow cascades of the nearby buildings.
import sundex;
import r3d_common;
import building_common;

struct BuildingShadowPush { uint Cascade; };
[[vk::push_constant]] ConstantBuffer<BuildingShadowPush> Shadow;

[shader("vertex")]
float4 vertexMain(BuildingVertexIn v) : SV_Position
{
    return mul(float4(v.Position, 1.0), Frame.CascadeVP[Shadow.Cascade]);
}

[shader("fragment")]
void fragmentMain() {}
