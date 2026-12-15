// Depth + world-normal/roughness prepass (Phase 6 Final Gather active).
// Outputs unit 3D world normal in .rgb (clean 4x MSAA hardware average) and roughness in .a.
import sundex;
import r3d_common;

[SpecializationConstant] const bool AlphaMask = false;

struct DepthNormalVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    nointerpolation uint Material : TEXCOORD2;
};

[shader("vertex")]
DepthNormalVertex vertexMain(uint vid : SV_VertexID, uint iid : SV_InstanceID,
    uint baseVertex : SV_StartVertexLocation, uint baseInstance : SV_StartInstanceLocation)
{
    uint vertex = vid + baseVertex;
    uint instance = LoadInstanceId(baseInstance + iid);
    float4x4 world = LoadTransform(instance);
    VertexAttributes attr = LoadAttributes(vertex);
    DepthNormalVertex o;
    o.Pos = mul(mul(float4(LoadPosition(vertex), 1.0), world), CurrentViewProj());
    o.Uv = AlphaMask ? attr.Uv : float2(0.0);
    o.Normal = TransformNormal(attr.Normal, world);
    o.Material = LoadMaterialIndex(instance);
    return o;
}

[shader("fragment")]
float4 fragmentMain(DepthNormalVertex i, bool isFrontFace : SV_IsFrontFace) : SV_Target0
{
    MaterialRecord mat = Materials[i.Material];
    if (AlphaMask && (MaterialAlpha(mat, i.Uv) < mat.AlphaCutoff || ShouldDitherDiscard(mat.DitherFade, i.Pos.xy))) discard;
    float3 n = normalize(i.Normal);
    if (AlphaMask && !isFrontFace) n = -n;
    return float4(n, clamp(mat.EmissiveAndRoughness.w, 0.045, 1.0));
}
