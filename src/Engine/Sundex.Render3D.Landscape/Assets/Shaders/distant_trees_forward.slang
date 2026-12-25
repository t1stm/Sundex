// GPU procedural distant tree impostors — Opaque Forward pass (440 m .. 3,800 m).
// Analytic species-accurate Oak/Birch/Spruce silhouettes + volumetric hemispherical/conical
// crown normals, canopy self-AO, cloud shadows, and physical aerial perspective.
import sundex;
import r3d_common;
import r3d_lighting;
import tree_common;
import distant_tree_scatter;
import distant_lighting;
import forest_crown;
import foliage_lighting;
import level_data;
import seasons;

[[vk::binding(10, 0)]] StructuredBuffer<DistantTreeSurvivorGpu> Survivors;
[[vk::binding(11, 0)]] ConstantBuffer<DistantTreeUniforms> DrawInfo;
[[vk::binding(12, 0)]] StructuredBuffer<uint> IndirectArgs;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;

struct DistantTreeForwardVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float2 Uv : TEXCOORD1;
    float4 CurrClip : TEXCOORD2;
    float4 PrevClip : TEXCOORD3;
    nointerpolation float3 RightVec : TEXCOORD4;
    nointerpolation float3 ToCamVec : TEXCOORD5;
    nointerpolation float4 Meta : TEXCOORD6; // species, seedHash, stand coverage, mesh coverage
};

groupshared DistantTreeSurvivorGpu sTrees[64];

DistantTreeForwardVertex treeVertex(DistantTreeSurvivorGpu rec, uint corner)
{
    float3 basePos = rec.BaseHeight.xyz;
    float height = rec.BaseHeight.w;
    float2 rightXZ = rec.RightHalfWidth.xy;
    float halfWidth = rec.RightHalfWidth.z;
    float3 right = float3(rightXZ.x, 0.0, rightXZ.y);
    float3 toCam = float3(rightXZ.y, 0.0, -rightXZ.x);

    float sideSign = (corner & 1u) == 0u ? -1.0 : 1.0;
    float topFrac = (corner >= 2u) ? 1.0 : 0.0;

    float3 worldPos = basePos + right * (sideSign * halfWidth) + float3(0.0, topFrac * height, 0.0);

    DistantTreeForwardVertex o;
    o.Pos = ViewClip(worldPos);
    o.WorldPos = worldPos;
    o.Uv = float2(sideSign, topFrac);
    o.CurrClip = ViewClipNoJitter(worldPos);
    o.PrevClip = PrevViewClip(worldPos);
    o.RightVec = right;
    o.ToCamVec = toCam;
    o.Meta = rec.Meta;
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(128, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<DistantTreeForwardVertex, 256> verts,
    OutputIndices<uint3, 128> tris)
{
    uint total = min(IndirectArgs[3], DrawInfo.MaxSurvivors);
    uint baseTree = groupId.x * 64u;
    if (baseTree >= total)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }

    uint treeCount = min(64u, total - baseTree);
    SetMeshOutputCounts(treeCount * 4u, treeCount * 2u);

    if (gtid < treeCount)
        sTrees[gtid] = Survivors[baseTree + gtid];
    GroupMemoryBarrierWithGroupSync();

    uint vertCount = treeCount * 4u;
    for (uint v = gtid; v < vertCount; v += 128u) verts[v] = treeVertex(sTrees[v >> 2u], v & 3u);

    if (gtid < treeCount * 2u)
    {
        uint treeIdxT = gtid >> 1u;
        uint baseV = treeIdxT * 4u;
        tris[gtid] = (gtid & 1u) == 0u
            ? uint3(baseV, baseV + 1u, baseV + 2u)
            : uint3(baseV + 1u, baseV + 3u, baseV + 2u);
    }
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
DistantTreeForwardVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    uint tree = group * 64u + (vertex >> 2u);
    if (tree < min(IndirectArgs[3], DrawInfo.MaxSurvivors)) return treeVertex(Survivors[tree], vertex & 3u);
    DistantTreeForwardVertex o = (DistantTreeForwardVertex)0;
    o.Pos = OutsideClip;
    return o;
}

[shader("fragment")]
TreeCoverageOutput fragmentMain(DistantTreeForwardVertex i)
{
    uint coverage = ImpostorSamples(i.Meta.w, i.Pos.xy, DrawInfo.Samples);
    if (coverage == 0u) discard;
    bool isTrunk;
    uint species = uint(i.Meta.x + 0.5);
    float seedHash = i.Meta.y;
    float edge = edgeCrownWeight(species, i.Meta.z);
    float season = DrawInfo.SeasonParams.x;
    if (evalImpostorMask(i.Uv, species, seedHash, edge, season, isTrunk) < 0.5)
        discard;

    // Integrated species linear canopy colours matching 3D GpuTrees (including interior crown shadow).
    float3 leafCol;
    float3 barkCol;
    float baseFrac;
    float speciesOffset = 0.0;
    if (species == 2u)
    {
        leafCol = float3(0.018, 0.056, 0.024);
        barkCol = float3(0.070, 0.050, 0.035);
        baseFrac = 0.08;
    }
    else if (species == 1u)
    {
        leafCol = float3(0.076, 0.148, 0.024);
        barkCol = float3(0.460, 0.440, 0.395);
        baseFrac = 0.30;
        speciesOffset = -0.18;
    }
    else
    {
        leafCol = float3(0.045, 0.108, 0.020);
        barkCol = float3(0.090, 0.065, 0.045);
        baseFrac = 0.26;
    }

    uint barkId = species == 2u ? DrawInfo.BarkId2 : (species == 1u ? DrawInfo.BarkId1 : DrawInfo.BarkId0);
    if (barkId >= 16u)
    {
        SurfaceMaterialGpu bm = SurfaceMaterials[barkId];
        if ((bm.Flags & MaterialFlagPresent) != 0u)
            barkCol = bm.HighColorGrass.rgb * 0.55;
    }

    float treeJitter = (seedHash - 0.5) * 2.0;
    float effSeason = seasonEffective(season, speciesOffset, treeJitter);
    float snowW = seasonSnowWeight(season);
    float frostW = seasonFrostWeight(season);
    float blossomW = species == 2u ? 0.0 : seasonBlossomWeight(effSeason);
    leafCol = seasonFoliageColor(leafCol, species, effSeason, treeJitter * 0.85);

    // Reconstruct 3D hemispherical/conical crown normal so distant forests catch sun angle & rim light!
    float u = i.Uv.x;
    float height = impostorCrownHeight(i.Uv.y, species, edge);
    float crownT = saturate((height - baseFrac) / max(1.0 - baseFrac, 0.1));
    float ny = lerp(-0.15, 0.78, crownT);
    float nz = sqrt(max(0.08, 1.0 - saturate(u * u * 0.72 + ny * ny * 0.35)));
    float3 N = normalize(i.RightVec * (u * 0.82) + float3(0.0, ny, 0.0) + i.ToCamVec * nz);

    // Subtle interior foliage clump texture + base-to-apex canopy self-AO.
    float phase = seedHash * 6.2831853;
    float clump = 0.80 + 0.38 * sin(u * 11.0 + phase) * cos(height * 15.0 - phase * 1.3);
    float verticalTint = lerp(0.74, 1.08, smoothstep(0.06, 0.92, crownT));
    float treeVar = 0.82 + 0.36 * seedHash;
    float lateralExposure = abs(u);
    if (species == 2u)
        lateralExposure /= max(0.18, 1.0 - crownT * 0.90);

    float ao = isTrunk ? lerp(understorySkyVisibility(i.Meta.z), 1.0, height)
                     : crownSkyVisibility(crownT, lateralExposure, i.Meta.z);

    float3 baseColor = isTrunk
        ? barkCol * lerp(0.65, 1.0, saturate(height / max(baseFrac, 0.1)))
        : leafCol * (clump * verticalTint * treeVar);

    float snowCover = 0.0;
    if (!isTrunk && species == 2u && frostW > 0.001)
    {
        float tierFrost = smoothstep(0.10, 0.86, crownT) * (0.55 + 0.45 * sin(crownT * 25.0 + phase));
        snowCover = saturate(tierFrost * frostW * 0.72);
        baseColor = lerp(baseColor, SnowAlbedo * (0.86 + 0.20 * crownT), snowCover);
    }
    else if (!isTrunk && blossomW > 0.01)
    {
        float fleck = smoothstep(0.55, 0.92, sin(u * 21.0 + phase) * cos(height * 27.0 - phase));
        float3 petalCol = species == 0u ? float3(0.65, 0.52, 0.56) : float3(0.72, 0.68, 0.50);
        baseColor = lerp(baseColor, petalCol, fleck * blossomW * 0.35);
    }
    else if (isTrunk && snowW > 0.001)
    {
        snowCover = smoothstep(0.28, 0.85, height) * snowW * 0.38;
        baseColor = lerp(baseColor, SnowAlbedo, snowCover);
    }

    Surface s;
    s.BaseColor = baseColor;
    s.Alpha = 1.0;
    s.Normal = isTrunk ? normalize(i.RightVec * (u * 2.5) + i.ToCamVec) : N;
    s.Metallic = 0.0;
    s.Roughness = lerp(isTrunk ? 0.92 : 0.86, 0.65, snowCover);
    s.Emissive = 0.0;

    float distantSun = distantTerrainSun(HeightAtlas, i.WorldPos, DrawInfo.Seed);
    float3 view = normalize(Frame.CameraPosNear.xyz - i.WorldPos);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    float sunVisibility = lerp(0.82, 1.0, ao);
    if (!isTrunk)
    {
        float shellX = clamp(u * (species == 2u ? 1.18 : 1.28), -1.0, 1.0);
        float shellY = lerp(-0.54, 0.96, crownT);
        float shellZ = sqrt(max(0.04, 1.0 - shellX * shellX - shellY * shellY));
        s.Normal = normalize(i.RightVec * shellX + float3(0.0, shellY, 0.0) + i.ToCamVec * shellZ);
        float rim = smoothstep(0.46, 0.91, max(lateralExposure, abs(shellY)));
        float sunSide = smoothstep(-0.12, 0.58, dot(s.Normal, sunL));
        sunVisibility *= lerp(0.47, 1.0, max(sunSide, rim * 0.76));
        float thinness = (species == 2u ? 0.34 : 0.71) * rim * lerp(0.58, 1.0, ao) * (1.0 - snowCover * 0.75);
        direct.SunTransmission = VegetationTransmission(leafCol, thinness, s.Normal, view, sunL,
            seasonLeafTransmissionTint(season, species) * float3(0.788, 0.797, 1.0));
    }
    float3 lit = ShadeWithDirectLighting(s, i.WorldPos, i.Pos, view, sunL, direct, ao, 1.0, sunVisibility, distantSun);
    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    TreeCoverageOutput o;
    o.Color = float4(lit, 1.0);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    o.Coverage = coverage;
    return o;
}
