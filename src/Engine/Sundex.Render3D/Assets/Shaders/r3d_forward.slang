// The opaque forward pass's vertex and fragment work, shared by its vertex and mesh shader variants.
module r3d_forward;

import sundex;
import r3d_common;
import r3d_lighting;

public struct ForwardVertex
{
    public float4 Pos : SV_Position;
    public float3 WorldPos : TEXCOORD0;
    public float3 Normal : TEXCOORD1;
    public float4 Tangent : TEXCOORD2;
    public float2 Uv : TEXCOORD3;
    public float4 CurrClip : TEXCOORD4;
    public float4 PrevClip : TEXCOORD5;
    public nointerpolation uint Material : TEXCOORD6;
};

public ForwardVertex BuildForwardVertex(uint vertex, uint instance)
{
    ForwardVertex o = BuildForwardVertex(WholeVertex(vertex), instance);
    o.Material = LoadMaterialIndex(instance, vertex);
    return o;
}

public ForwardVertex BuildForwardVertex(MorphVertex vertex, uint instance)
{
    float3 local = vertex.Position();
    float3 prevLocal = vertex.PrevPosition();
    VertexAttributes a = vertex.Attributes();
    float4x4 world = LoadTransform(instance);
    float4 worldPos = mul(float4(local, 1.0), world);
    float4 prevWorld = mul(float4(prevLocal, 1.0), LoadPrevTransform(instance));

    ForwardVertex o;
    o.Pos = ViewClip(worldPos.xyz);
    o.WorldPos = worldPos.xyz;
    o.Normal = TransformNormal(a.Normal, world);
    // Simple shading has no normal maps. An output that is always 0 costs nothing.
    o.Tangent = SimpleShading ? float4(0.0) : float4(TransformDirection(a.Tangent.xyz, world), a.Tangent.w);
    o.Uv = a.Uv;
    o.CurrClip = ViewClipNoJitter(worldPos.xyz);
    o.PrevClip = PrevViewClip(prevWorld.xyz);
    o.Material = LoadMaterialIndex(instance);
    return o;
}

public struct ForwardOutput
{
    public float4 Color : SV_Target0;
    public float2 Velocity : SV_Target1;
};

public ForwardOutput ShadeForward(ForwardVertex i, bool alphaMask)
{
    float3 dpdxW = ddx(i.WorldPos);
    float3 dpdyW = ddy(i.WorldPos);
    MaterialRecord mat = Materials[i.Material];
    Surface s = LoadSurface(mat, i.Uv, i.Normal, i.Tangent);
    if (alphaMask && (s.Alpha < mat.AlphaCutoff || ShouldDitherDiscard(mat.DitherFade, i.Pos.xy))) discard;
    ApplyClusteredDecals(s, i.WorldPos, i.Pos, dpdxW, dpdyW);

    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    ForwardOutput o;
    o.Color = float4(Shade(s, i.WorldPos, i.Pos), 1.0);
    // Texel row 0 holds NDC y = +1, so the motion's v runs opposite to NDC y.
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}
