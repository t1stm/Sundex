// AMD GPUOpen procedural mesh-shader grass — LOD0 Opaque Forward pass.
// 32 blades/patch, 8 vertices & 6 triangles/blade (256 verts / 192 tris), one thread per blade.
import sundex;
import r3d_common;
import foliage_lighting;
import r3d_forward;
import wind_field;
import grass_common;
import distant_lighting;

[[vk::binding(10, 0)]] StructuredBuffer<GrassPatch> Patches;
[[vk::binding(11, 0)]] ConstantBuffer<GrassDrawUniforms> GrassDraw;
[[vk::binding(12, 0)]] ConstantBuffer<WindFieldParams> Wind;
[[vk::binding(13, 0)]] Sampler2D WindTex0;
[[vk::binding(14, 0)]] Sampler2D WindTex1;
[[vk::binding(15, 0)]] Sampler2DArray TerrainSplat;
[[vk::binding(16, 0)]] Sampler2DArray WorldHeight;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;
// Last frame's wind, for motion vectors.
[[vk::binding(17, 0)]] ConstantBuffer<WindFieldParams> PrevWind;
[[vk::binding(18, 0)]] Sampler2D PrevWindTex0;
[[vk::binding(20, 0)]] Sampler2D PrevWindTex1;

struct GrassForwardVertex
{
    float4 Pos : SV_Position;
    centroid float3 WorldPos : TEXCOORD0;
    centroid float3 Normal : TEXCOORD1;
    centroid float2 Uv : TEXCOORD2;
    float4 CurrClip : TEXCOORD3;
    float4 PrevClip : TEXCOORD4;
    nointerpolation float4 Meta : TEXCOORD5;  // x = lushness, y = bladeHash, z = trample, w = camDist
    nointerpolation float4 Meta2 : TEXCOORD6; // x = dryness, y = clumpAo, z = biome, w = heightRatio
};

groupshared uint sAlive;

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(32, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<GrassForwardVertex, 256> verts,
    OutputIndices<uint3, 192> tris)
{
    uint patchIdx = groupId.x + groupId.y * GrassDraw.counts.y;
    if (patchIdx >= GrassDraw.counts.x)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }

    GrassPatch patch = Patches[patchIdx];

    GrassBlade b = evaluateGrassBlade(
        patch, gtid, Frame.CameraPosNear.xyz,
        GrassDraw, Wind, WindTex0, WindTex1, TerrainSplat, WorldHeight, VistaAtlas,
        PrevWind, PrevWindTex0, PrevWindTex1, true);

    // Only living blades are emitted: dead ones would still cost vertex and primitive exports.
    if (gtid == 0u) sAlive = 0u;
    GroupMemoryBarrierWithGroupSync();
    if (b.alive) InterlockedOr(sAlive, 1u << gtid);
    GroupMemoryBarrierWithGroupSync();
    uint alive = countbits(sAlive);
    SetMeshOutputCounts(alive * 8u, alive * 6u);
    if (!b.alive) return;
    uint slot = countbits(sAlive & ((1u << gtid) - 1u));

    for (uint localV = 0u; localV < 8u; ++localV)
    {
        uint row = localV >> 1u;
        float sideSign = (localV & 1u) == 0u ? -1.0 : 1.0;

        float3 worldPos = b.P0;
        float3 prevWorldPos = b.P0;
        float3 worldNormal = b.groundNormal;
        float t = float(row) * (1.0 / 3.0);

        if (b.alive)
        {
            float3 center, tanDir;
            evalGrassBezier(b.P0, b.P1, b.P2, t, center, tanDir);
            float halfW = grassBladeHalfWidth(b, t);
            worldPos = center + b.side * (sideSign * halfW);
            float3 prevCenter, prevTanDir;
            evalGrassBezier(b.P0, b.prevP1, b.prevP2, t, prevCenter, prevTanDir);
            prevWorldPos = prevCenter + b.side * (sideSign * halfW);

            float3 rawFace = cross(b.side, tanDir);
            float rawFaceLenSq = dot(rawFace, rawFace);
            float3 faceN = rawFaceLenSq > 1e-8 ? rawFace * rsqrt(rawFaceLenSq) : float3(0.0, 1.0, 0.0);
            faceN.y = abs(faceN.y);
            // Smoothly blend normal from V-fold blade near camera toward ground+lean normal as blades go sub-pixel.
            float bladeSubpixel = 1.0 - smoothstep(0.75, 2.2, b.baseWidth * grassPixelsPerMeter(b.camDist));
            float farNormalBlend = max(smoothstep(18.0, 55.0, b.camDist), bladeSubpixel);
            float3 nearN = normalize(lerp(b.groundNormal, faceN, 0.22 + 0.28 * t) + b.side * (sideSign * 0.28 * (1.0 - bladeSubpixel)));
            float3 leanDir = normalize(b.P2 - b.P0 + float3(0.0, 0.01, 0.0));
            float3 farN = normalize(lerp(b.groundNormal, leanDir, 0.30 * t));
            worldNormal = normalize(lerp(nearN, farN, farNormalBlend));
        }

        GrassForwardVertex o;
        o.Pos = mul(float4(worldPos, 1.0), View.ViewProjection);
        o.WorldPos = worldPos;
        o.Normal = worldNormal;
        o.Uv = float2(sideSign, t);
        o.CurrClip = mul(float4(worldPos, 1.0), Frame.ViewProjNoJitter);
        o.PrevClip = mul(float4(prevWorldPos, 1.0), Frame.PrevViewProj);
        o.Meta = float4(b.lushness, b.bladeHash, b.trample, b.camDist);
        o.Meta2 = float4(b.dryness, b.clumpAo, b.biome, b.heightRatio);
        verts[slot * 8u + localV] = o;
    }

    for (uint seg = 0u; seg < 3u; ++seg)
    {
        uint vBase = slot * 8u + seg * 2u;
        tris[slot * 6u + seg * 2u] = uint3(vBase, vBase + 1u, vBase + 3u);
        tris[slot * 6u + seg * 2u + 1u] = uint3(vBase, vBase + 3u, vBase + 2u);
    }
}

[shader("fragment")]
ForwardOutput fragmentMain(GrassForwardVertex i, bool isFrontFace : SV_IsFrontFace)
{
    float3 n = normalize(i.Normal);
    float backfaceFade = 1.0 - smoothstep(10.0, 26.0, i.Meta.w);
    if (!isFrontFace && backfaceFade > 0.0) n = normalize(lerp(n, float3(0.0, 1.0, 0.0), 0.28 * backfaceFade));

    float distantSun = distantGroundSun(WorldHeight, VistaAtlas, i.WorldPos, GrassDraw.terrainSeed, GrassDraw.vistaFeatures);
    float3 lit = ShadeGrass(n, i.Uv, i.Meta, i.Meta2, i.WorldPos, i.Pos, GrassDraw.counts.w, distantSun, GrassDraw.seasonParams.x);

    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    ForwardOutput o;
    o.Color = float4(lit, 1.0);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}
