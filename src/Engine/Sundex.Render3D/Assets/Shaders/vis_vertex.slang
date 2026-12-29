// The visibility buffer without mesh shaders. It needs MeshPool.IndexBuffer: DepthIndexBuffer joins vertices that differ
// in their attributes.
import sundex;
import r3d_common;
import vis_common;

[SpecializationConstant] const bool AlphaMask = false;

struct VisVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint Material : TEXCOORD1;
    nointerpolation uint Instance : TEXCOORD2;
};

[shader("vertex")]
VisVertex vertexMain(uint vid : SV_VertexID, uint iid : SV_InstanceID,
    uint baseVertex : SV_StartVertexLocation, uint baseInstance : SV_StartInstanceLocation)
{
    uint vertex = vid + baseVertex;
    uint instance = LoadInstanceId(baseInstance + iid);
    VisVertex o;
    o.Pos = CurrentClip(mul(float4(LoadPosition(vertex), 1.0), LoadTransform(instance)).xyz);
    o.Uv = AlphaMask ? LoadAttributes(vertex).Uv : float2(0.0);
    o.Material = AlphaMask ? LoadMaterialIndex(instance, vertex) : 0u;
    o.Instance = instance;
    return o;
}

[shader("fragment")]
uint2 fragmentMain(VisVertex i, uint triangle : SV_PrimitiveID, bool front : SV_IsFrontFace) : SV_Target0
{
    if (!AlphaMask) return uint2(VisGltfOpaque << 28u | i.Instance, triangle);
    MaterialRecord mat = Materials[i.Material];
    if (MaterialAlpha(mat, i.Uv) < mat.AlphaCutoff || ShouldDitherDiscard(mat.DitherFade, i.Pos.xy)) discard;
    return uint2(VisGltfAlphaMask << 28u | (front ? VisFrontFace : 0u) | i.Instance, triangle);
}
