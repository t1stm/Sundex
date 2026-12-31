// Buildings, in plain greys. FAR draws them as boxes.
import sundex;
import r3d_common;
import r3d_lighting;
import r3d_forward;
import building_common;
import seasons;
import world_terrain;
import distant_lighting;

// As FarRoads.UniformsGpu.
struct BuildingUniforms
{
    float4 LevelBounds;
    uint LevelFlags;
    int Seed;
    uint Features;
    float MaxTerrainHeight;
    float Season;
    float Wet;
    float SnowLine;
    float Pad;
};

[[vk::binding(11, 0)]] ConstantBuffer<BuildingUniforms> Info;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;

struct BuildingVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    nointerpolation float3 Normal : TEXCOORD1;
    nointerpolation float3 Color : TEXCOORD2;
    float4 CurrClip : TEXCOORD3;
    float4 PrevClip : TEXCOORD4;
};

#ifdef FAR
struct BuildingPush { uint First; };
[[vk::push_constant]] ConstantBuffer<BuildingPush> Draw;
[[vk::binding(10, 0)]] StructuredBuffer<BuildingBox> Boxes;

[shader("vertex")]
BuildingVertex vertexMain(uint vid : SV_VertexID)
{
    BuildingPoint p = buildingBoxPoint(Boxes[Draw.First + vid / 30u], vid % 30u);
#else
[shader("vertex")]
BuildingVertex vertexMain(BuildingVertexIn v)
{
    BuildingPoint p = buildingPoint(v);
#endif
    BuildingVertex o;
    o.Pos = ViewClip(p.Position);
    o.WorldPos = p.Position;
    o.Normal = p.Normal;
    o.Color = p.Color;
    o.CurrClip = ViewClipNoJitter(p.Position);
    o.PrevClip = PrevViewClip(p.Position);
    return o;
}

[shader("fragment")]
ForwardOutput fragmentMain(BuildingVertex i)
{
    Surface s;
    s.Alpha = 1.0;
    s.Emissive = float3(0.0);
    s.Metallic = 0.0;
    s.Normal = normalize(i.Normal);
    bool isRoof = s.Normal.y > 0.5;
    s.BaseColor = i.Color * lerp(1.0, isRoof ? 0.6 : 0.85, Info.Wet);
    s.Roughness = WeatheredRoughness(isRoof ? 0.85 - 0.4 * Info.Wet : 0.85, 0.0, 0u, s.Normal, i.WorldPos, 1.0);
    float snow = 0.9 * seasonGroundSnowCover(Info.Season, i.WorldPos.y, s.Normal.y, 0.0, 0.5, Info.SnowLine);
    s.BaseColor = lerp(s.BaseColor, SnowAlbedo, snow);

    float3 up = float3(0.0, 1.0, 0.0);
    float ao = terrainSkyVisibility(HeightAtlas, i.WorldPos, up, Info.Seed, Info.LevelFlags, Info.LevelBounds);
    float distantSun = distantGroundSun(HeightAtlas, VistaAtlas, i.WorldPos, Info.Seed, Info.Features,
        Info.LevelFlags, Info.LevelBounds, Info.MaxTerrainHeight);
    ForwardOutput o;
    o.Color = float4(Shade(s, i.WorldPos, i.Pos, ao, 1.0, distantSun), 1.0);
    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}
