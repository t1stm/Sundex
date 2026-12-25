// Depth only, for the camera's prepass (when Phase 6 normal prepass is off) and the shadow cascades.
import sundex;
import r3d_common;

[SpecializationConstant] const bool AlphaMask = false;

struct DepthVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint Material : TEXCOORD1;
};

[shader("vertex")]
DepthVertex vertexMain(uint vid : SV_VertexID, uint iid : SV_InstanceID,
    uint baseVertex : SV_StartVertexLocation, uint baseInstance : SV_StartInstanceLocation)
{
    uint vertex = vid + baseVertex;
    uint instance = LoadInstanceId(baseInstance + iid);
    DepthVertex o;
    o.Pos = CurrentClip(mul(float4(LoadPosition(vertex), 1.0), LoadTransform(instance)).xyz);
    o.Uv = AlphaMask ? LoadAttributes(vertex).Uv : float2(0.0);
    o.Material = AlphaMask ? LoadMaterialIndex(instance, vertex) : 0u;
    return o;
}

[shader("fragment")]
void fragmentMain(DepthVertex i)
{
    if (!AlphaMask) return;
    MaterialRecord mat = Materials[i.Material];
    if (MaterialAlpha(mat, i.Uv) < mat.AlphaCutoff || ShouldDitherDiscard(mat.DitherFade, i.Pos.xy)) discard;
}
