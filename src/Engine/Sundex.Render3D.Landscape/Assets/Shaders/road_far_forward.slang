// Roads and tracks far away, in the average colour of their surface.
import sundex;
import sundex_bindless;
import r3d_common;
import r3d_lighting;
import r3d_forward;
import road_far_common;
import seasons;
import world_terrain;
import distant_lighting;

struct FarRoadUniforms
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

[[vk::binding(11, 0)]] ConstantBuffer<FarRoadUniforms> Info;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;

struct FarRoadVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    nointerpolation float3 Color : TEXCOORD1;
    nointerpolation float Roughness : TEXCOORD2;
    float4 CurrClip : TEXCOORD3;
    float4 PrevClip : TEXCOORD4;
};

[shader("vertex")]
FarRoadVertex vertexMain(FarRoadVertexIn v)
{
    FarRoadVertex o;
    float3 world = v.PositionTexture.xyz;
    o.Pos = farRoadClipPosition(world);
    o.WorldPos = world;
    o.Color = v.TintRoughness.rgb;
    uint texture = uint(v.PositionTexture.w + 0.5);
    // Its smallest mip is the average of all of it.
    if (texture != 0u) o.Color *= sxTextures[NonUniformResourceIndex(texture - 1u)].SampleLevel(sxSamplers[RepeatSampler], float2(0.5), 14.0).rgb;
    o.Roughness = v.TintRoughness.w;
    o.CurrClip = ViewClipNoJitter(world);
    o.PrevClip = PrevViewClip(world);
    return o;
}

[shader("fragment")]
ForwardOutput fragmentMain(FarRoadVertex i)
{
    hideNear(i.WorldPos);
    float3 up = float3(0.0, 1.0, 0.0);
    Surface s;
    s.Alpha = 1.0;
    s.Emissive = float3(0.0);
    s.Metallic = 0.0;
    s.BaseColor = max(i.Color, float3(0.004)) * lerp(1.0, 0.55, Info.Wet);
    s.Roughness = clamp(i.Roughness - 0.45 * Info.Wet, 0.28, 1.0);
    s.Normal = up;
    float snow = 0.6 * seasonGroundSnowCover(Info.Season, i.WorldPos.y, 1.0, 0.0, 0.5, Info.SnowLine);
    s.BaseColor = lerp(s.BaseColor, SnowAlbedo * 0.85, snow);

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
