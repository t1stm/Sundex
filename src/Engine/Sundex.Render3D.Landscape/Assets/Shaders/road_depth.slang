// Paved roads: depth, with the normal and roughness for the final gather unless DEPTH_ONLY.
import sundex;
import sundex_bindless;
import r3d_common;
import road_common;
import surface_noise;

#ifndef DEPTH_ONLY
struct RoadDepthTextures
{
    uint Color, Normal, Orm, Height;
    float Tile, HeightDepth, NormalScale, Roughness;
    float3 Tint;
    float Pad;
};

struct RoadDepthUniforms
{
    float Length;
    uint LaneCount, Flags;
    float RailGauge;
    float Wear, Season, Wet, SnowLine;
    RoadDepthTextures Road, Sidewalk, Curb, Gravel, Manhole, Drain;
};

static const uint DepthFlagCracks = 4u;
[[vk::binding(11, 0)]] ConstantBuffer<RoadDepthUniforms> Info;
#endif

struct RoadDepthVertex
{
    float4 Pos : SV_Position;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD0;
    float2 At : TEXCOORD1;
    float2 Direction : TEXCOORD2;
    float Extra : TEXCOORD3;
    nointerpolation uint Part : TEXCOORD4;
    float EdgeX : TEXCOORD5;
#endif
};

[shader("vertex")]
RoadDepthVertex vertexMain(RoadVertexIn v)
{
    RoadDepthVertex o;
    o.Pos = roadClipPosition(v.PositionAlong.xyz);
#ifndef DEPTH_ONLY
    o.Normal = v.NormalSide.xyz;
    o.At = float2(v.NormalSide.w, v.PositionAlong.w);
    o.Direction = v.DirectionPartExtra.xy;
    o.Extra = v.DirectionPartExtra.w;
    o.Part = uint(v.DirectionPartExtra.z + 0.5);
    o.EdgeX = v.EdgeLines.x;
#endif
    return o;
}

#ifdef DEPTH_ONLY
[shader("fragment")]
void fragmentMain(RoadDepthVertex i) {}
#else
[shader("fragment")]
float4 fragmentMain(RoadDepthVertex i) : SV_Target0
{
    float3 n = normalize(i.Normal);
    bool isRoadway = i.Part == PartRoadway || i.Part == PartYieldingRoadway;
    if (!isRoadway && i.Part != PartSidewalk)
        return float4(n, 0.85);

    RoadDepthTextures t = i.Part == PartSidewalk ? Info.Sidewalk
        : (i.Extra > 0.5 || i.EdgeX > 0.0) ? Info.Road : Info.Gravel;
    float2 at = isRoadway ? i.At : float2(i.Extra, i.At.y);
    float scale = 1.0 / max(t.Tile, 0.05);
    float2 uv = at * scale;

    float rough = t.Roughness;
    if (t.Orm != NoTexture)
        rough = clamp(rough * sxTextures[NonUniformResourceIndex(t.Orm - 1u)].Sample(sxSamplers[RepeatSampler], uv).g, 0.05, 1.0);

    if (t.Normal != NoTexture)
    {
        float3 along = normalize(float3(i.Direction.x, 0.0, i.Direction.y));
        along = normalize(along - n * dot(along, n));
        float3 side = cross(along, n);
        float2 nt = (sxTextures[NonUniformResourceIndex(t.Normal - 1u)].Sample(sxSamplers[RepeatSampler], uv).xy * 2.0 - 1.0) * max(t.NormalScale, 0.01);
        float2 tilt = float2(nt.x, -nt.y);
        float up = sqrt(saturate(1.0 - dot(tilt, tilt)));
        n = normalize(side * tilt.x + along * tilt.y + n * max(up, 0.2));
    }

    if (isRoadway && (Info.Flags & DepthFlagCracks) == 0u && (i.Extra > 0.5 || i.EdgeX > 0.0))
    {
        float sheenEligible = smoothstep(0.92, 0.65, rough);
        if (sheenEligible > 0.001)
        {
            float heightVal = t.Height != NoTexture
                ? sxTextures[NonUniformResourceIndex(t.Height - 1u)].Sample(sxSamplers[RepeatSampler], uv).r
                : (t.Color != NoTexture ? sxTextures[NonUniformResourceIndex(t.Color - 1u)].Sample(sxSamplers[RepeatSampler], uv).a : 0.5);
            float broad = surfacePerlinSlope(at * 0.17 + 3.1).x * 2.0 - 1.0;
            float medium = surfacePerlinSlope(at * 0.9 - 11.7).x * 2.0 - 1.0;
            float damp = smoothstep(0.10, 0.72, broad * 0.62 + medium * 0.38);
            float crown = smoothstep(0.38, 0.78, heightVal);
            float polished = max(rough * lerp(0.70, 0.48, damp), 0.26);
            rough = lerp(rough, polished, crown * sheenEligible);
            rough = lerp(rough, min(rough + 0.12, 0.98), (1.0 - crown) * sheenEligible * 0.7);
        }
    }

    if (Info.Wet > 0.001)
        rough = lerp(rough, max(0.28, rough - 0.45), Info.Wet * smoothstep(0.3, 0.9, n.y));

    return float4(n, clamp(rough, 0.05, 1.0));
}
#endif
