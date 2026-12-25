import sundex;
import r3d_common;
import r3d_forward;
import r3d_lighting;
import perimeter_shrubs;
import distant_lighting;
import world_terrain;
import seasons;

[[vk::binding(10, 0)]] StructuredBuffer<ShrubInstance> Shrubs;
struct ShrubDraw { int Seed; uint Features; float Season; float Pad; };
[[vk::binding(11, 0)]] ConstantBuffer<ShrubDraw> DrawInfo;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;

struct ShrubForwardVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float4 CurrClip : TEXCOORD2;
    float4 PrevClip : TEXCOORD3;
    float Height : TEXCOORD4;
    nointerpolation float Tint : TEXCOORD5;
};

float groupScale(ShrubInstance shrub)
{
    return shrubScale(shrub) * lerp(1.0, 0.72, seasonSnowWeight(DrawInfo.Season));
}

ShrubForwardVertex groupVertex(ShrubInstance shrub, float scale, uint lane)
{
    ShrubForwardVertex o;
    o.WorldPos = shrubVertex(shrub, scale, lane, o.Normal, o.Height);
    o.Pos = ViewClip(o.WorldPos);
    o.CurrClip = ViewClipNoJitter(o.WorldPos);
    o.PrevClip = PrevViewClip(o.WorldPos);
    o.Tint = float((shrub.Seed >> 24u) & 255u) * (1.0 / 255.0);
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 group : SV_GroupID, uint lane : SV_GroupIndex,
    OutputVertices<ShrubForwardVertex, ShrubVertices> vertices, OutputIndices<uint3, ShrubTriangles> triangles)
{
    ShrubInstance shrub = Shrubs[group.x];
    float scale = groupScale(shrub);
    if (scale < 0.015)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    SetMeshOutputCounts(ShrubVertices, ShrubTriangles);
    if (lane < ShrubVertices) vertices[lane] = groupVertex(shrub, scale, lane);
    if (lane < ShrubTriangles) triangles[lane] = shrubTriangle(lane);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
ShrubForwardVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    ShrubInstance shrub = Shrubs[group];
    float scale = groupScale(shrub);
    if (scale >= 0.015) return groupVertex(shrub, scale, shrubTriangle(vertex / 3u)[vertex % 3u]);
    ShrubForwardVertex o = (ShrubForwardVertex)0;
    o.Pos = OutsideClip;
    return o;
}

[shader("fragment")]
ForwardOutput fragmentMain(ShrubForwardVertex i)
{
    Surface s = (Surface)0;
    float season = DrawInfo.Season;
    float springW = seasonSpringWeight(season);
    float autumnW = seasonAutumnWeight(season);
    float snowW = seasonSnowWeight(season);

    float3 low = lerp(float3(0.033, 0.072, 0.021), float3(0.056, 0.095, 0.023), i.Tint);
    float3 high = lerp(float3(0.078, 0.139, 0.039), float3(0.129, 0.161, 0.041), i.Tint);
    float3 p = i.WorldPos * 13.0;
    float textureWeight = 1.0 - smoothstep(0.25, 1.5, max(length(ddx(p)), length(ddy(p))));
    float sprigs = sin(p.x + sin(p.z * 1.13)) * cos(p.y - p.z * 0.78);
    float3 col = lerp(low, high, i.Height) * (1.0 + 0.16 * textureWeight * sprigs);

    // Spring fresh green, autumn rust/gold, winter dormant twigs + upward snow cover.
    col = lerp(col, col * float3(1.06, 1.24, 0.86), springW * 0.75);
    float3 autumnShrub = lerp(float3(0.22, 0.10, 0.025), float3(0.30, 0.17, 0.032), i.Tint) * (0.75 + 0.45 * i.Height);
    col = lerp(col, autumnShrub, autumnW * 0.85);
    float3 winterTwig = lerp(float3(0.085, 0.064, 0.042), float3(0.120, 0.092, 0.058), i.Tint);
    col = lerp(col, winterTwig, snowW * 0.88);

    s.Normal = normalize(i.Normal);
    float snowCap = smoothstep(0.24, 0.70, s.Normal.y) * smoothstep(0.12, 0.55, i.Height) * snowW;
    s.BaseColor = lerp(col, SnowAlbedo * (0.94 + 0.08 * sprigs * textureWeight), snowCap * 0.92);
    s.Roughness = lerp(0.87, 0.65, snowCap);
    s.Alpha = 1.0;

    float distantSun = distantGroundSun(HeightAtlas, VistaAtlas, i.WorldPos, DrawInfo.Seed, DrawInfo.Features);
    float ao = lerp(0.47, 1.0, smoothstep(0.02, 0.79, i.Height));
    ForwardOutput o;
    o.Color = float4(Shade(s, i.WorldPos, i.Pos, ao, 1.0, distantSun), 1.0);
    o.Velocity = (i.CurrClip.xy / max(i.CurrClip.w, 1e-4) - i.PrevClip.xy / max(i.PrevClip.w, 1e-4)) * float2(0.5, -0.5);
    return o;
}
