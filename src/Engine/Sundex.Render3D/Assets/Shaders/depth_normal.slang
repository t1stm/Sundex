// Depth + world-normal/roughness prepass (Phase 6 Final Gather active).
// Outputs unit 3D world normal in .rgb (clean 4x MSAA hardware average) and roughness in .a.
import sundex;
import sundex_bindless;
import r3d_common;

[SpecializationConstant] const bool AlphaMask = false;

struct DepthNormalVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    nointerpolation uint Material : TEXCOORD2;
    float4 Tangent : TEXCOORD3;
    float3 WorldPos : TEXCOORD4;
};

[shader("vertex")]
DepthNormalVertex vertexMain(uint vid : SV_VertexID, uint iid : SV_InstanceID,
    uint baseVertex : SV_StartVertexLocation, uint baseInstance : SV_StartInstanceLocation)
{
    uint vertex = vid + baseVertex;
    uint instance = LoadInstanceId(baseInstance + iid);
    float4x4 world = LoadTransform(instance);
    VertexAttributes attr = LoadAttributes(vertex);
    float3 worldPos = mul(float4(LoadPosition(vertex), 1.0), world).xyz;
    DepthNormalVertex o;
    o.Pos = CurrentClip(worldPos);
    o.Uv = attr.Uv;
    o.Tangent = TransformTangent(attr.Tangent, world);
    o.Normal = TransformNormal(attr.Normal, world);
    o.Material = LoadMaterialIndex(instance, vertex);
    o.WorldPos = worldPos;
    return o;
}

[shader("fragment")]
float4 fragmentMain(DepthNormalVertex i, bool isFrontFace : SV_IsFrontFace) : SV_Target0
{
    MaterialRecord mat = Materials[i.Material];
    if (AlphaMask && (MaterialAlpha(mat, i.Uv) < mat.AlphaCutoff || ShouldDitherDiscard(mat.DitherFade, i.Pos.xy))) discard;
    float3 n = MappedNormal(mat, i.Uv, i.Normal, i.Tangent);
    if (AlphaMask && !isFrontFace) n = -n;
    float roughness = mat.EmissiveAndRoughness.w;
    float metallic = mat.MetallicFactor;
    float materialAo = 1.0;
    if (mat.MrTex != NoTexture)
    {
        float4 mr = SampleBindless(mat.MrTex, i.Uv);
        roughness *= mr.g;
        metallic *= mr.b;
        float meanAo = sxTextures[NonUniformResourceIndex(mat.MrTex - 1u)]
            .SampleLevel(sxSamplers[RepeatSampler], float2(0.5), 16.0).r;
        if (meanAo > 0.02)
            materialAo = saturate(mr.r);
    }
    roughness = WeatheredRoughness(clamp(roughness, 0.045, 1.0), saturate(metallic), mat.AlphaMode, n, i.WorldPos, materialAo);
    return float4(n, clamp(roughness, 0.045, 1.0));
}
