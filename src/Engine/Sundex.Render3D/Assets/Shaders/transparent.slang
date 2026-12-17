// Alpha-blended geometry, lit like the opaque pass.
import sundex;
import r3d_common;
import r3d_lighting;
import r3d_forward;

[shader("vertex")]
ForwardVertex vertexMain(uint vid : SV_VertexID, uint iid : SV_InstanceID,
    uint baseVertex : SV_StartVertexLocation, uint baseInstance : SV_StartInstanceLocation)
{
    return BuildForwardVertex(vid + baseVertex, LoadInstanceId(baseInstance + iid));
}

[shader("fragment")]
float4 fragmentMain(ForwardVertex i) : SV_Target0
{
    MaterialRecord mat = Materials[i.Material];
    Surface s = LoadSurface(mat, i.Uv, i.Normal, i.Tangent);
    return float4(Shade(s, i.WorldPos, i.Pos), s.Alpha);
}
