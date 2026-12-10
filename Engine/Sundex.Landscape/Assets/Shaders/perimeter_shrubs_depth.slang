import sundex;
import r3d_common;
import perimeter_shrubs;
import seasons;

[[vk::binding(10, 0)]] StructuredBuffer<ShrubInstance> Shrubs;
struct ShrubDraw { int Seed; uint Features; float Season; float Pad; };
[[vk::binding(11, 0)]] ConstantBuffer<ShrubDraw> DrawInfo;

struct DepthVertex
{
    float4 Pos : SV_Position;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD0;
#endif
};

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 group : SV_GroupID, uint lane : SV_GroupIndex,
    OutputVertices<DepthVertex, ShrubVertices> vertices, OutputIndices<uint3, ShrubTriangles> triangles)
{
    ShrubInstance shrub = Shrubs[group.x];
    float scale = shrubScale(shrub) * lerp(1.0, 0.72, seasonSnowWeight(DrawInfo.Season));
    if (scale < 0.015)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    SetMeshOutputCounts(ShrubVertices, ShrubTriangles);
    if (lane < ShrubVertices)
    {
        float3 normal;
        float height;
        DepthVertex o;
        o.Pos = mul(float4(shrubVertex(shrub, scale, lane, normal, height), 1.0), View.ViewProjection);
#ifndef DEPTH_ONLY
        o.Normal = normal;
#endif
        vertices[lane] = o;
    }
    if (lane < ShrubTriangles) triangles[lane] = shrubTriangle(lane);
}

#ifdef DEPTH_ONLY
[shader("fragment")]
void fragmentMain() { }
#else
[shader("fragment")]
float4 fragmentMain(DepthVertex i) : SV_Target0
{
    float3 n = normalize(i.Normal);
    float snowCap = smoothstep(0.28, 0.72, n.y) * seasonSnowWeight(DrawInfo.Season);
    return float4(n, 2.0 + lerp(0.85, 0.65, snowCap)); // +2.0 tags wind-animated foliage
}
#endif
