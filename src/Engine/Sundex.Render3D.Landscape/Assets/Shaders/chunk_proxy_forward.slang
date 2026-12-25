// Distant chunk aggregate proxy — Opaque Forward pass.
// Samples on-device-baked 64x64 macro grass proxy tiles streamed into an LRU VRAM Texture2DArray
// and blends scrolling WindField macro wind waves seamlessly past the LOD2 grass cutoff.
import sundex;
import r3d_common;
import r3d_lighting;
import r3d_forward;
import wind_field;
import world_terrain;
import grass_common;
import meadow_surface;
import distant_lighting;
import meadow_lighting;
import forest_crown;
import seasons;

public struct ChunkProxyDraw
{
    public float4 originAndLayer; // xy = chunk origin XZ, z = chunkSize (32), w = VRAM array layer
    public float4 params;         // x = lod2StartFade, y = lod2Cutoff, z = canopyOccupancy, w = unused
};

[[vk::binding(10, 0)]] StructuredBuffer<ChunkProxyDraw> Proxies;
[[vk::binding(11, 0)]] ConstantBuffer<GrassDrawUniforms> DrawInfo;
[[vk::binding(12, 0)]] ConstantBuffer<WindFieldParams> Wind;
[[vk::binding(13, 0)]] Sampler2D WindTex0;
[[vk::binding(14, 0)]] Sampler2D WindTex1;
[[vk::binding(15, 0)]] Sampler2DArray SplatAtlas;
[[vk::binding(16, 0)]] Sampler2DArray WorldHeight;
[[vk::binding(17, 0)]] Sampler2DArray ProxyAtlas;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;

struct ProxyForwardVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float2 ChunkUv : TEXCOORD2;
    float4 CurrClip : TEXCOORD3;
    float4 PrevClip : TEXCOORD4;
    nointerpolation float Layer : TEXCOORD5;
    float Cover : TEXCOORD6;
    float2 GroundXZ : TEXCOORD7;
};

static const uint TileCells = 8u;
static const uint TileVertsSide = 9u;

ProxyForwardVertex proxyVertex(uint group, uint lane)
{
    uint subTile = group & 15u;
    ChunkProxyDraw p = Proxies[group >> 4u];
    float chunkSize = p.originAndLayer.z;
    float layer = p.originAndLayer.w;
    uint tileOx = (subTile & 3u) * TileCells;
    uint tileOz = (subTile >> 2u) * TileCells;

    uint lx = lane % TileVertsSide;
    uint lz = lane / TileVertsSide;
    float2 uv = float2(float(tileOx + lx), float(tileOz + lz)) * (1.0 / 32.0);
    float2 worldXZ = p.originAndLayer.xy + uv * chunkSize;

    float3 n;
    float cover;
    float3 worldPos = groundedProxyVertex(worldXZ, Frame.CameraPosNear.xyz, uv, layer, p.params.xy,
        DrawInfo, WorldHeight, SplatAtlas, VistaAtlas, ProxyAtlas, n, cover);

    ProxyForwardVertex o;
    o.Pos = ViewClip(worldPos);
    o.WorldPos = worldPos;
    o.Normal = n;
    o.ChunkUv = uv;
    o.CurrClip = ViewClipNoJitter(worldPos);
    o.PrevClip = PrevViewClip(worldPos);
    o.Layer = layer;
    o.Cover = cover;
    o.GroundXZ = worldXZ;
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(128, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<ProxyForwardVertex, 81> verts,
    OutputIndices<uint3, 128> tris)
{
    uint chunkIdx = groupId.x >> 4u;
    if (chunkIdx >= DrawInfo.counts.x)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }

    SetMeshOutputCounts(81u, 128u);
    if (gtid < 81u) verts[gtid] = proxyVertex(groupId.x, gtid);

    uint quad = gtid >> 1u;
    uint qx = quad & 7u;
    uint qz = quad >> 3u;
    uint a = qz * TileVertsSide + qx;
    uint b = a + 1u;
    uint c = a + TileVertsSide;
    uint d = c + 1u;
    tris[gtid] = (gtid & 1u) == 0u ? uint3(c, d, b) : uint3(c, b, a);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
ProxyForwardVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    return proxyVertex(group, vertex);
}

[shader("fragment")]
ForwardOutput fragmentMain(ProxyForwardVertex i)
{
    if (!proxyCoversPixel(i.Pos.xy, i.Cover, DrawInfo.vistaFeatures)) discard;

    // Sample on-device-baked 64x64 macro grass albedo + density from the streamed VRAM array layer.
    float4 baked = ProxyAtlas.SampleLevel(float3(i.ChunkUv, i.Layer), 0.0);
    // Decode gamma-2.0 baked proxy albedo to linear, modulated analytically by season (zero CPU re-bake).
    float season = DrawInfo.seasonParams.x;
    float3 proxyAlbedo = baked.rgb * baked.rgb * seasonMeadowProxyTint(season);

    // Multi-scale distance-filtered procedural macro grass-tuft & meadow-patch grain
    // so distant hills keep rich organic grass texture instead of reading as smooth surfaces.
    float2 p0 = i.WorldPos.xz * 1.45;
    float2 p0i = floor(p0), p0f = frac(p0);
    float2 p0u = p0f * p0f * (3.0 - 2.0 * p0f);
    float g00 = frac(sin(dot(p0i, float2(127.1, 311.7))) * 43758.5453);
    float g10 = frac(sin(dot(p0i + float2(1.0, 0.0), float2(127.1, 311.7))) * 43758.5453);
    float g01 = frac(sin(dot(p0i + float2(0.0, 1.0), float2(127.1, 311.7))) * 43758.5453);
    float g11 = frac(sin(dot(p0i + float2(1.0, 1.0), float2(127.1, 311.7))) * 43758.5453);
    float fineGrain = lerp(lerp(g00, g10, p0u.x), lerp(g01, g11, p0u.x), p0u.y);
    float fineFade = 1.0 - smoothstep(0.4, 1.8, length(fwidth(p0)));

    float2 p1 = i.WorldPos.xz * 0.22;
    float2 p1i = floor(p1), p1f = frac(p1);
    float2 p1u = p1f * p1f * (3.0 - 2.0 * p1f);
    float m00 = frac(sin(dot(p1i, float2(269.5, 183.3))) * 43758.5453);
    float m10 = frac(sin(dot(p1i + float2(1.0, 0.0), float2(269.5, 183.3))) * 43758.5453);
    float m01 = frac(sin(dot(p1i + float2(0.0, 1.0), float2(269.5, 183.3))) * 43758.5453);
    float m11 = frac(sin(dot(p1i + float2(1.0, 1.0), float2(269.5, 183.3))) * 43758.5453);
    float macroPatch = lerp(lerp(m00, m10, p1u.x), lerp(m01, m11, p1u.x), p1u.y);

    float patchFade = 1.0 - smoothstep(0.35, 1.05, length(fwidth(p1)));
    float tuftMod = lerp(1.0, 0.80 + 0.40 * fineGrain, fineFade * 0.85) * lerp(1.0, 0.86 + 0.28 * macroPatch, patchFade);

    // Matte roughness (0.90..0.96 eliminates bright Fresnel hill sheen!).
    float3 baseColor = proxyAlbedo * tuftMod * 1.01;

    Surface s;
    s.BaseColor = baseColor;
    s.Alpha = 1.0;
    s.Normal = i.Normal;
    s.Metallic = 0.0;
    s.Roughness = 0.93;
    s.Emissive = 0.0;

    uint features = DrawInfo.vistaFeatures;
    float ao = 1.0;
    float sunVisibility = 1.0;
    bool match = (features & MeadowColorMatch) != 0u;
    bool detailEnabled = (features & MeadowDetail) != 0u;
    float4 vista = float4(0.0);
    float moisture = 0.5;
    float uncovered = 0.0;
    float footprint = max(length(ddx(i.GroundXZ)), length(ddy(i.GroundXZ)));
    float2 ringOrigin;
    uint level = proxyClipLevel(i.GroundXZ, Frame.CameraPosNear.xz, features, ringOrigin);
    float morph = (features & (VistaPlacement | L2Feathering)) != 0u
        ? terrainRingMorph(i.GroundXZ, ringOrigin, 112.0 * float(1u << level), level) : 0.0;
    float4 splat = sampleClipmapSplat(SplatAtlas, i.GroundXZ, level, morph);
    if ((features & VistaPlacement) != 0u)
    {
        vista = sampleVistaSurface(VistaAtlas, i.GroundXZ, level, morph);
        splat = applyVistaGrassSplat(splat, vista, features);
    }
    moisture = (features & GeologicalMaterials) != 0u ? vista.b : splat.b;
    if (match)
    {
        float3 matched = integratedMeadowColor(splat.b, splat.a, season);
        s.BaseColor = lerp(matched, proxyAlbedo * 1.18, 0.28) * lerp(1.0, tuftMod, 0.78)
                    * 1.01;
        s.Normal = normalize(i.Normal);
        s.Roughness = 0.83;
        ao = 0.96;
        sunVisibility = 0.93;
    }
    float dist = length(i.WorldPos - Frame.CameraPosNear.xyz);
    float4 handoff = float4(DrawInfo.lodDistances.zw, DrawInfo.minPatchPixels, DrawInfo.patchPixelScale);
    uncovered = max(1.0 - meadowGrassCoverage(dist, handoff, features), distantMeadowWeight(dist));
    float3 normal = normalize(i.Normal);
    float snowNoise = 0.65 * macroPatch + 0.35 * fineGrain;
    float snowCover = seasonGroundSnowCover(season, i.WorldPos.y, normal.y, vista.a, snowNoise, DrawInfo.seasonParams.w);
    if (detailEnabled)
    {
        MeadowDetailSample detail = sampleMeadowDetail(i.GroundXZ, footprint);
        float detailW = uncovered * (1.0 - snowCover * 0.85);
        s.BaseColor *= lerp(float3(1.0), detail.Tint, detailW);
        s.Normal = normalize(s.Normal + detail.NormalOffset * detailW);
    }

    if (snowCover > 0.001)
    {
        float3 snowCol = SnowAlbedo * lerp(0.94, 1.05, fineGrain * fineFade + 0.5 * (1.0 - fineFade));
        s.BaseColor = lerp(s.BaseColor, snowCol, snowCover);
        s.Roughness = lerp(s.Roughness, 0.65, snowCover);
    }

    ao *= lerp(understorySkyVisibility(vista.a), 1.0, seasonSnowWeight(season) * 0.35);
    ao *= terrainSkyVisibility(WorldHeight, i.WorldPos, normal, DrawInfo.terrainSeed);
    float distantSun = distantGroundSun(WorldHeight, VistaAtlas, i.WorldPos, DrawInfo.terrainSeed, features);
    float3 v = normalize(Frame.CameraPosNear.xyz - i.WorldPos);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    applyDistantMeadow(s, direct, sunVisibility, i.GroundXZ, normal, v, sunL, footprint,
        uncovered * (1.0 - snowCover), moisture, vista.a, Wind, WindTex0, WindTex1);
    float3 lit = ShadeWithDirectLighting(s, i.WorldPos, i.Pos, v, sunL, direct, ao, 1.0, sunVisibility, distantSun);
    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    ForwardOutput o;
    o.Color = float4(lit, 1.0);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}
