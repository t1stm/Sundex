// Opaque and alpha-tested geometry, drawn from the culled instance lists with vertex pulling.
import sundex;
import r3d_common;
import r3d_forward;

[SpecializationConstant] const bool AlphaMask = false;

[shader("vertex")]
ForwardVertex vertexMain(uint vid : SV_VertexID, uint iid : SV_InstanceID,
    uint baseVertex : SV_StartVertexLocation, uint baseInstance : SV_StartInstanceLocation)
{
    return BuildForwardVertex(vid + baseVertex, LoadInstanceId(baseInstance + iid));
}

[shader("fragment")]
ForwardOutput fragmentMain(ForwardVertex i)
{
    return ShadeForward(i, AlphaMask);
}
