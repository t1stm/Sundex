// Opaque forward shading for GPU-generated twig cards (16 quads per mesh group).
import sundex;
import sundex_bindless;
import r3d_common;
import r3d_atmosphere;
import r3d_lighting;
import tree_common;
import tree_twigs;
import foliage_features;
import distant_lighting;
import seasons;
import tree_occlusion;

[[vk::binding(11, 0)]] StructuredBuffer<LeafRecord> Leaves;
[[vk::binding(12, 0)]] StructuredBuffer<uint> Counters;
[[vk::binding(13, 0)]] ConstantBuffer<TreeDrawUniforms> TreeDraw;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(17, 0)]] Sampler2D TwigColor;
[[vk::binding(18, 0)]] Sampler2D TwigMaterial;

static const float CrownNormalBlend = 0.58;
static const float CrownAoFloor = 0.10;
static const float CrownSunOcclusion = 0.42;
static const float CrownBounceStrength = 0.028;
static const float3 ClusterTintVariation = float3(0.055, 0.042, 0.025);

static const float LeafDiffuseWrap = 0.22;
static const float LeafDiffuseTransmission = 0.24;
static const float LeafTransmissionDistortion = 0.24;
static const float LeafTransmissionPower = 3.0;
static const float LeafTransmissionScale = 0.78;
static const float3 LeafTransmissionTint = float3(1.80, 1.38, 0.52);
static const float LeafTransmissionShadowBleed = 0.18;
static const float LeafUndersideRoughness = 0.24;
static const float LeafDistantRoughness = 0.76;
static const float LeafDielectricF0 = 0.04; // Matches the renderer's dielectric BRDF at IOR 1.5.
static const float LeafSkyReflectionStrength = 0.26;
static const float LeafSunShadowBiasNear = 0.06;
static const float LeafSunShadowBiasFar = 0.22;

struct LeafPayload
{
    uint Indices[32];
    uint Count;
};

struct LeafForwardVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    nointerpolation float3 CrownNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float4 CurrClip : TEXCOORD3;
    float4 PrevClip : TEXCOORD4;
    nointerpolation uint Meta : TEXCOORD5;
    nointerpolation float3 FaceNormal : TEXCOORD6;
    nointerpolation uint PackedSide : TEXCOORD7;
    nointerpolation float CameraWeight : TEXCOORD8;
    float3 RestPos : TEXCOORD9;
};

groupshared LeafPayload sPayload;
groupshared uint sCount;
#ifdef NO_TASK
groupshared uint sLeafIndices[LeavesPerMeshGroup];
#endif
groupshared uint sTested;
groupshared uint sKept;
groupshared float3 sLeafSway[LeavesPerMeshGroup];
// Last frame's sway, for motion vectors.
groupshared float3 sLeafSwayPrev[LeavesPerMeshGroup];


// Whether this pass draws the record at a place in the dispatch; idx is the record, and tested says whether its
// occlusion was checked.
bool KeepLeaf(uint linear, uint perGroup, out uint idx, out bool tested)
{
    tested = false;
    uint total = min(Counters[CntLeaves], TreeDraw.MaxLeaves);
    idx = linear;
    if (linear >= total) return false;
    LeafRecord leaf = Leaves[idx];
    bool keep = (UnpackVisMask(leaf.Meta) & 1u) != 0u;
    if (keep && TreeDraw.OcclusionPhase != TreeOcclusionOff)
    {
        float3 boxMin, boxMax;
        TreeLeafBox(leaf, TreeDraw.WindAxisAmp, boxMin, boxMax);
        keep = TreeOcclusionKeep(TreeKindLeaf, TreeDraw, idx, boxMin, boxMax, perGroup);
        tested = true;
    }
    return keep;
}

#ifndef NO_TASK
[shader("amplification")]
[numthreads(32, 1, 1)]
void taskMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    if (lane == 0u)
    {
        sCount = 0u;
        sTested = 0u;
        sKept = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    uint idx;
    bool tested;
    bool keep = KeepLeaf((groupId.x + groupId.y * MaxGroupsPerDimension) * LeafTaskGroupSize + lane, LeafTaskGroupSize, idx, tested);
    if (tested)
    {
        InterlockedAdd(sTested, 1u);
        if (keep) InterlockedAdd(sKept, 1u);
    }
    if (keep)
    {
        uint slot;
        InterlockedAdd(sCount, 1u, slot);
        sPayload.Indices[slot] = idx;
    }

    GroupMemoryBarrierWithGroupSync();
    if (lane == 0u)
    {
        sPayload.Count = sCount;
        TreeOcclusionCount(TreeKindLeaf, TreeDraw.OcclusionPhase, sTested, sKept);
    }
    GroupMemoryBarrierWithGroupSync();
    uint meshGroups = (sCount + LeavesPerMeshGroup - 1u) / LeavesPerMeshGroup;
    DispatchMesh(meshGroups, 1, 1, sPayload);
}
#endif

// The record a mesh group draws as its n-th leaf.
#ifdef NO_TASK
#define MeshLeaf(n) sLeafIndices[n]
#else
#define MeshLeaf(n) min(payload.Indices[baseLeaf + (n)], max(TreeDraw.MaxLeaves, 1u) - 1u)
#endif

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex,
#ifndef NO_TASK
    in payload LeafPayload payload,
#endif
    OutputVertices<LeafForwardVertex, 64> verts, OutputIndices<uint3, 32> tris)
{
#ifdef NO_TASK
    // Each group takes LeavesPerMeshGroup records and packs the drawn ones together.
    if (lane == 0u)
    {
        sCount = 0u;
        sTested = 0u;
        sKept = 0u;
    }
    GroupMemoryBarrierWithGroupSync();
    if (lane < LeavesPerMeshGroup)
    {
        uint idx;
        bool tested;
        bool keep = KeepLeaf((groupId.x + groupId.y * MaxGroupsPerDimension) * LeavesPerMeshGroup + lane,
            LeavesPerMeshGroup, idx, tested);
        if (tested)
        {
            InterlockedAdd(sTested, 1u);
            if (keep) InterlockedAdd(sKept, 1u);
        }
        if (keep)
        {
            uint slot;
            InterlockedAdd(sCount, 1u, slot);
            sLeafIndices[slot] = idx;
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (lane == 0u) TreeOcclusionCount(TreeKindLeaf, TreeDraw.OcclusionPhase, sTested, sKept);
    uint leafCount = sCount;
    if (leafCount == 0u)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
#else
    uint baseLeaf = groupId.x * LeavesPerMeshGroup;
    uint safeCount = min(payload.Count, 32u);
    if (baseLeaf >= safeCount)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    uint leafCount = min(LeavesPerMeshGroup, safeCount - baseLeaf);
#endif
    SetMeshOutputCounts(leafCount * 4u, leafCount * 2u);

    bool hasWind = TreeDraw.WindAxisAmp.z > 1e-5;
    if (hasWind)
    {
        if (lane < leafCount)
        {
            uint leafIdx = MeshLeaf(lane);
            LeafRecord leaf = Leaves[leafIdx];
            float3 unusedDeriv;
            sLeafSway[lane] = TreeWindSway(leaf.Pos, UnpackLeafSwayV(leaf.PackedSize),
                TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, unusedDeriv);
            sLeafSwayPrev[lane] = TreeWindSway(leaf.Pos, UnpackLeafSwayV(leaf.PackedSize),
                TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime.zwzw, unusedDeriv);
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (lane < leafCount * 4u)
    {
        uint localLeaf = lane >> 2u;
        uint corner = lane & 3u;
        uint leafIdx = MeshLeaf(localLeaf);
        LeafRecord leaf = Leaves[leafIdx];

        float3 dir = UnpackOct(leaf.PackedDir);
        float3 side = UnpackOct(leaf.PackedSide);
        float3 faceN = normalize(cross(side, dir));
        float3 crownN = UnpackLeafCrown(leaf.PackedCrownNormal);

        float2 uv = TwigCorner(corner);
        float2 cardSize = UnpackSize(leaf.PackedSize);
        float3 restPos = leaf.Pos + dir * (uv.y * cardSize.x) + side * ((uv.x - 0.5) * cardSize.y);
        float3 leafSway = hasWind ? sLeafSway[localLeaf] : float3(0.0);
        float3 worldPos = TwigPosition(leaf, dir, side, faceN, uv, leafSway,
            TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime);
        float3 prevWorldPos = TwigPosition(leaf, dir, side, faceN, uv, hasWind ? sLeafSwayPrev[localLeaf] : float3(0.0),
            TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime.zwzw);

        LeafForwardVertex o;
        o.Pos = mul(float4(worldPos, 1.0), View.ViewProjection);
        o.WorldPos = worldPos;
        o.CrownNormal = crownN;
        o.Uv = uv;
        o.CurrClip = mul(float4(worldPos, 1.0), Frame.ViewProjNoJitter);
        o.PrevClip = mul(float4(prevWorldPos, 1.0), Frame.PrevViewProj);
        o.Meta = leaf.Meta;
        o.FaceNormal = faceN;
        o.PackedSide = leaf.PackedSide;
        o.CameraWeight = LeafCameraWeight(leaf.PackedCrownNormal);
        o.RestPos = restPos;
        verts[lane] = o;
    }

    if (lane < leafCount * 2u)
    {
        uint localLeaf = lane >> 1u;
        uint tri = lane & 1u;
        uint v0 = localLeaf * 4u;
        tris[lane] = tri == 0u ? uint3(v0, v0 + 1u, v0 + 2u) : uint3(v0, v0 + 2u, v0 + 3u);
    }
}

[shader("fragment")]
TreeCoverageOutput fragmentMain(LeafForwardVertex i, bool isFrontFace : SV_IsFrontFace)
{
    TwigSampleGrad grad = TwigAtlasGrad(i.Uv, i.Meta);
    float4 color = TwigColor.SampleGrad(grad.AtlasUv, grad.Ddx, grad.Ddy);
    float edgeFade = TwigEdgeFade(i.WorldPos, i.FaceNormal, Frame.CameraPosNear.xyz);
    uint coverage = TwigCoverage(color.a, grad.Lod, edgeFade, i.CameraWeight, i.Pos.xy, TreeDraw.Samples, i.Meta);
    if (coverage == 0u) discard;

    float inverseAlpha = rcp(max(color.a, TwigAlphaFloor));
    float4 material = saturate(TwigMaterial.SampleGrad(grad.AtlasUv, grad.Ddx, grad.Ddy) * inverseAlpha);
    float thickness = material.b;
    float blade = 1.0 - smoothstep(0.76, 1.0, thickness);
    float detail = 1.0 - smoothstep(3.0, 6.0, grad.Lod);
    float2 slope = (material.rg * 2.0 - 1.0) * detail;
    uint species = LeafSpecies(i.Meta);
    bool spruce = species == 2u;
    float season = TreeDraw.Season;
    float springW = seasonSpringWeight(season);
    float autumnW = seasonAutumnWeight(season);
    float frostW = seasonFrostWeight(season);
    float sideSign = isFrontFace ? 1.0 : -1.0;
    float3 side = UnpackOct(i.PackedSide);
    float3 bladeBend = side * slope.x + cross(i.FaceNormal, side) * slope.y;
    float3 bladeN = sideSign * normalize(i.FaceNormal + bladeBend);

    float crownAo = LeafSkyVisibility(i.Meta);
    float ao = lerp(CrownAoFloor, 1.0, crownAo * crownAo);
    float tint = LeafClusterTint(i.Meta);
    float treePhase = LeafTreePhase(i.Meta);
    float3 crownTint = lerp(float3(0.81, 0.89, 0.89), float3(1.12, 1.04, 0.94), crownAo);
    float3 albedo = saturate(color.rgb * inverseAlpha);
    float3 leafCol = albedo * albedo * (crownTint + tint * ClusterTintVariation);

    float3 crownN = normalize(i.CrownNormal);
    float upFrost = 0.0;
    if (!spruce && autumnW > 0.001)
    {
        float hueShift = clamp(treePhase * 0.72 + tint * 0.35, -1.0, 1.0);
        float3 warmShift = hueShift >= 0.0
            ? lerp(float3(1.0), float3(1.24, 0.66, 0.52), hueShift)
            : lerp(float3(1.0), float3(1.14, 1.24, 0.70), -hueShift);
        leafCol *= lerp(float3(1.0), warmShift, blade * autumnW * 0.85);
    }
    if (!spruce && springW > 0.001)
    {
        float3 springVar = lerp(float3(0.92, 1.06, 0.88), float3(1.08, 1.02, 0.96), treePhase * 0.5 + 0.5);
        leafCol *= lerp(float3(1.0), springVar, blade * springW * 0.50);
    }
    if (spruce && frostW > 0.001)
    {
        upFrost = smoothstep(0.05, 0.78, crownN.y) * frostW * blade;
        leafCol = lerp(leafCol, SnowAlbedo * (0.90 + 0.14 * crownAo), upFrost * 0.54);
    }

    if (isFrontFace)
        leafCol *= 1.0 - 0.05 * blade;
    else
    {
        float luma = dot(leafCol, float3(0.2126, 0.7152, 0.0722));
        leafCol = lerp(leafCol, float3(luma), 0.18 * blade) * (1.0 + 0.12 * blade);
    }

    float3 sky = Frame.AmbientSky.rgb * Frame.AmbientSky.w;
    float3 toCamera = Frame.CameraPosNear.xyz - i.WorldPos;
    float viewDistance = length(toCamera);
    float3 v = toCamera / max(viewDistance, 1e-5);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    float distantSun = distantTerrainSun(HeightAtlas, i.WorldPos, TreeDraw.TerrainSeed);
    float sunVisibility = lerp(1.0, ao, CrownSunOcclusion);
    float cloudShadow = EvaluateCloudShadow(
        i.WorldPos, sunL, Frame.CloudShadowInfo.xy, Frame.CloudShadowInfo.z,
        Frame.CloudShadowInfo.w, Frame.HorizonColor.w, Frame.CloudShadowContrast);

    float rtGiWeight = ((Frame.RtGiFlags & 1u) != 0u) ? (1.0 - smoothstep(95.0, 125.0, viewDistance)) : 0.0;

    Surface s;
    s.BaseColor = leafCol;
    s.Alpha = 1.0;
    // Keep the macro crown normal outward across front/back faces so adjacent twig cards shade as a cohesive volume.
    s.Normal = normalize(lerp(bladeN, crownN, CrownNormalBlend));
    s.Metallic = 0.0;
    float cuticleRoughness = saturate(material.a + (isFrontFace ? 0.0 : LeafUndersideRoughness * blade));
    s.Roughness = lerp(lerp(0.89, 0.78 + (isFrontFace ? 0.0 : 0.10), blade), 0.65, upFrost);
    s.Emissive = float3(0.0);

    // Subtle multi-bounce inside sunlit crowns (fallback only; RTGI computes physical multi-bounce).
    if (rtGiWeight < 0.999)
    {
        float sunUp = smoothstep(0.0, 0.35, sunL.y);
        float bounceFactor = (1.0 - ao * 0.55) * crownAo * sunUp * cloudShadow * distantSun * MacroSunVisibility(i.WorldPos);
        float3 bounceTint = float3(1.15, 1.35, 0.42);
        if (!spruce)
            bounceTint = lerp(bounceTint, float3(1.42, 0.92, 0.28), autumnW);
        else
            bounceTint = lerp(bounceTint, float3(0.88, 0.96, 1.08), frostW * 0.80);
        float bounceStrength = CrownBounceStrength * lerp(1.0, 1.15, autumnW * (spruce ? 0.0 : 1.0));
        s.Emissive = leafCol * bounceTint * Frame.SunColor.rgb
            * (Frame.SunDirIntensity.w * bounceStrength * bounceFactor * (1.0 - rtGiWeight));
    }

    float nl = dot(s.Normal, sunL);
    float wrappedDiffuse = saturate((nl + LeafDiffuseWrap) / (1.0 + LeafDiffuseWrap));
    float vh = sqrt(saturate(0.5 + 0.5 * dot(v, sunL)));
    float diffuseEnergy = (1.0 - LeafDielectricF0) * (1.0 - pow(1.0 - vh, 5.0));
    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    // The shared sun path adds this correction to its Lambert term under the same shadows.
    direct.SunTransmission = leafCol * (diffuseEnergy * (wrappedDiffuse - saturate(nl)) / Pi);

    if ((TreeDraw.Features & FoliageCuticleSpecular) != 0u)
    {
        float nv = saturate(dot(bladeN, v));
        float grazingAtten = smoothstep(0.04, 0.22, nv);
        float gloss = detail * (1.0 - smoothstep(22.0, 125.0, viewDistance)) * grazingAtten;
        direct.SpecularNormal = bladeN;
        direct.SpecularRoughness = clamp(lerp(max(s.Roughness * (1.0 - blade), LeafDistantRoughness),
            cuticleRoughness, gloss), 0.32, 1.0);

        float fresnel = LeafDielectricF0 + (1.0 - LeafDielectricF0) * pow(1.0 - nv, 5.0);
        float skyVisibility = saturate(reflect(-v, bladeN).y * 0.65 + 0.5);
        float skyCuticle = LeafSkyReflectionStrength * blade * (isFrontFace ? 1.0 : 0.38) * lerp(0.40, 1.0, gloss) * grazingAtten;
        s.Emissive += sky * (ao * skyVisibility * fresnel * skyCuticle * (1.0 - rtGiWeight));
    }
    if ((TreeDraw.Features & FoliageTransmission) != 0u)
    {
        float3 hLt = normalize(sunL + bladeN * LeafTransmissionDistortion);
        float forwardScatter = pow(saturate(dot(v, -hLt)), LeafTransmissionPower) * LeafTransmissionScale;
        float crownSun = saturate(dot(crownN, sunL) * 0.65 + 0.35);
        float diffuseScatter = LeafDiffuseTransmission * crownSun;
        float backlight = saturate(0.22 - dot(bladeN, sunL) * 1.15);
        float transmission = (diffuseScatter + forwardScatter) * backlight * (1.0 - thickness) * lerp(0.30, 1.0, ao);
        transmission *= (spruce ? 0.55 : 1.0) * (1.0 - smoothstep(120.0, 320.0, viewDistance));
        float3 seasonalTransTint = seasonLeafTransmissionTint(season, species);
        float3 transmittedColor = leafCol * seasonalTransTint * transmission * (1.0 - upFrost * 0.65);
        direct.SunTransmission += transmittedColor * (1.0 - LeafTransmissionShadowBleed);
        // Multi-layer translucent canopy bleed survives 1..2 blocking leaf layers near the outer crown (fallback only).
        if (rtGiWeight < 0.999)
        {
            float canopyBleed = LeafTransmissionShadowBleed * crownAo * crownAo;
            s.Emissive += transmittedColor * Frame.SunColor.rgb
                * (Frame.SunDirIntensity.w * canopyBleed * sunVisibility * cloudShadow * distantSun * MacroSunVisibility(i.WorldPos) * (1.0 - rtGiWeight));
        }
        // Under Phase 5 RTGI, sample real opposite-side incoming radiance from the world-space cache
        // using rest-pose world coordinates (matching the static RT TLAS) and energy-conserving transmission.
        if (rtGiWeight > 0.001)
        {
            float3 backIndirect = SampleGlobalIndirectDiffuse(i.RestPos, -bladeN, i.Pos.xy, float3(0.0));
            float3 rtTransTint = seasonalTransTint * float3(0.805, 0.905, 0.96);
            float3 transAlbedo = leafCol * rtTransTint * (1.0 - thickness * 0.5) * blade * (spruce ? 0.55 * (1.0 - upFrost * 0.6) : 1.0);
            float3 energyScale = min(float3(1.0), float3(0.92) / max(leafCol + transAlbedo, float3(1e-5)));
            s.Emissive += backIndirect * (transAlbedo * energyScale * rtGiWeight);
        }
    }
    // Scale shadow receiver bias with distance/cascade texel size so outer sunlit leaves don't self-shadow.
    float shadowBias = lerp(LeafSunShadowBiasNear, LeafSunShadowBiasFar, smoothstep(8.0, 50.0, viewDistance));
    float3 receiverPos = i.WorldPos + sunL * shadowBias + crownN * 0.04;
    // Relax macro crown AO under RTGI so the cache's true sky occlusion isn't double-darkened.
    float indirectAo = lerp(ao, lerp(0.75, 1.0, crownAo), rtGiWeight);

    // Decouple world-space cache indirect lookup from wind sway and sun-shadow receiver bias while keeping
    // receiverPos for direct sun shadows in ShadeWithDirectLighting.
    float3 lit = ShadeWithDirectLighting(s, receiverPos, i.Pos, v, sunL, direct, indirectAo, 1.0,
        sunVisibility, distantSun, i.RestPos - receiverPos);

    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    TreeCoverageOutput o;
    o.Color = float4(lit, 1.0);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    o.Coverage = coverage;
    return o;
}
