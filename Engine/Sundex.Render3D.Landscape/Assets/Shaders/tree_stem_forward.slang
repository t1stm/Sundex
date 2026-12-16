// Opaque forward mesh shader for GPU-generated Hermite spline stem segments with procedural bark shading.
import sundex;
import sundex_bindless;
import r3d_common;
import r3d_atmosphere;
import r3d_lighting;
import tree_common;
import forest_crown;
import distant_lighting;
import surface_materials;
import surface_noise;
import world_terrain;
import level_data;
import seasons;
import tree_occlusion;

[[vk::binding(10, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;
[[vk::binding(11, 0)]] StructuredBuffer<StemSegmentRecord> Segments;
[[vk::binding(12, 0)]] StructuredBuffer<uint> Counters;
[[vk::binding(13, 0)]] ConstantBuffer<TreeDrawUniforms> TreeDraw;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;

static const float RootSoilHeight = 0.85; // Metres above the local terrain.
static const float RootSoilBlend = 0.80;
static const float RootContactHeight = 0.65;
static const float RootContactAo = 0.56;

struct StemPayload
{
    uint Indices[32];
};

struct StemForwardVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float3 Tangent : TEXCOORD2;
    float3 BarkCoord : TEXCOORD3;
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
    nointerpolation uint Meta : TEXCOORD6;
    nointerpolation float SeedHash : TEXCOORD7;
    float3 RestPos : TEXCOORD8;
};

groupshared StemPayload sPayload;
groupshared uint sCount;
#ifdef NO_TASK
groupshared uint sStem;
groupshared bool sStemDrawn;
#endif
groupshared uint sTested;
groupshared uint sKept;

uint RingSides(float3 pos, float radius, uint maxSides)
{
    float circumPx = TwoPi * ProjectRadiusPx(pos, radius, Frame.CameraPosNear.xyz, Frame.ScreenProj);
    float f = circumPx / max(TreeDraw.PixelsPerTri, 1.0);
    return clamp(uint(ceil(f)), 3u, min(maxSides, 10u));
}

// Whether this pass draws the record at a place in the dispatch; idx is the record, and tested says whether its
// occlusion was checked.
bool KeepStem(uint linear, uint perGroup, out uint idx, out bool tested)
{
    tested = false;
    uint total = min(Counters[CntSegments], TreeDraw.MaxSegments);
    idx = linear;
    if (linear >= total) return false;
    uint visMask = UnpackVisMask(Segments[idx].Meta);
    bool keep = (visMask & 1u) != 0u;
    if (keep && TreeDraw.OcclusionPhase != TreeOcclusionOff)
    {
        float3 boxMin, boxMax;
        TreeStemBox(Segments[idx], TreeDraw.WindAxisAmp, boxMin, boxMax);
        keep = TreeOcclusionKeep(TreeKindStem, TreeDraw, idx, boxMin, boxMax, perGroup);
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
    bool keep = KeepStem((groupId.x + groupId.y * MaxGroupsPerDimension) * StemTaskGroupSize + lane, StemTaskGroupSize, idx, tested);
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
    if (lane == 0u) TreeOcclusionCount(TreeKindStem, TreeDraw.OcclusionPhase, sTested, sKept);
    DispatchMesh(sCount, 1, 1, sPayload);
}
#endif

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex,
#ifndef NO_TASK
    in payload StemPayload payload,
#endif
    OutputVertices<StemForwardVertex, 64> verts, OutputIndices<uint3, 124> tris)
{
#ifdef NO_TASK
    // One segment per group; one lane tests it, so a hidden one goes on the late list once.
    if (lane == 0u)
    {
        uint idx;
        bool tested;
        sStemDrawn = KeepStem(groupId.x + groupId.y * MaxGroupsPerDimension, 1u, idx, tested);
        sStem = idx;
        if (tested) TreeOcclusionCount(TreeKindStem, TreeDraw.OcclusionPhase, 1u, sStemDrawn ? 1u : 0u);
    }
    GroupMemoryBarrierWithGroupSync();
    if (!sStemDrawn)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    uint segIdx = sStem;
#else
    if (groupId.x >= 32u)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    uint segIdx = min(payload.Indices[groupId.x], max(TreeDraw.MaxSegments, 1u) - 1u);
#endif
    StemSegmentRecord seg = Segments[segIdx];
    uint maxSides = SegmentMaxSides(seg.Meta);

    float3 dDisp0, dDisp1;
    float3 sway0 = TreeWindSway(seg.P0, seg.V0, TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, dDisp0);
    float3 sway1 = TreeWindSway(seg.P1, seg.V1, TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, dDisp1);
    float3 p0 = seg.P0 + sway0;
    float3 p1 = seg.P1 + sway1;
    // Last frame's sway at the segment ends, for motion vectors.
    // ponytail: the shift is blended linearly along the segment rather than re-solving the Hermite curve.
    float3 unusedPrevDeriv;
    float3 prevShift0 = TreeWindSway(seg.P0, seg.V0, TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime.zwzw, unusedPrevDeriv)
        - sway0;
    float3 prevShift1 = TreeWindSway(seg.P1, seg.V1, TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime.zwzw, unusedPrevDeriv)
        - sway1;

    uint sides0 = RingSides(p0, seg.R0, maxSides);
    uint sides1 = RingSides(p1, seg.R1, maxSides);
    uint sides = max(sides0, sides1);

    float segLen = length(p1 - p0);
    float lenPx = ProjectRadiusPx(0.5 * (p0 + p1), segLen, Frame.CameraPosNear.xyz, Frame.ScreenProj);
    uint vSegs = clamp(uint(ceil(lenPx / max(TreeDraw.PixelsPerTri * 3.0, 4.0))), 1u, 4u);

    uint cols = sides + 1u;
    uint rows = vSegs + 1u;
    uint vertCount = cols * rows;
    uint triCount = sides * vSegs * 2u;
    SetMeshOutputCounts(vertCount, triCount);

    float3 t0 = normalize(UnpackOct(seg.PackedT0) + dDisp0);
    float3 t1 = normalize(UnpackOct(seg.PackedT1) + dDisp1);
    float3 r0 = UnpackOct(seg.PackedRight0);
    float3 r1 = UnpackOct(seg.PackedRight1);

    if (lane < vertCount)
    {
        uint row = lane / cols;
        uint col = lane % cols;
        float v = float(row) / float(vSegs);

        float3 center, tanDir;
        EvalHermite(p0, t0, p1, t1, v, center, tanDir);

        float3 rightDir = row == 0u ? r0 : (row == vSegs ? r1 : normalize(lerp(r0, r1, v)));
        rightDir = normalize(rightDir - tanDir * dot(rightDir, tanDir));
        float3 upDir = cross(tanDir, rightDir);

        float angle;
        if (row == 0u)
            angle = col == sides ? TwoPi : (float((col * sides0) / sides) / float(sides0)) * TwoPi;
        else if (row == vSegs)
            angle = col == sides ? TwoPi : (float((col * sides1) / sides) / float(sides1)) * TwoPi;
        else
            angle = (float(col) / float(sides)) * TwoPi;

        float3 normal = rightDir * cos(angle) + upDir * sin(angle);
        float3 bitan = cross(tanDir, normal);
        float rootSlope;
        float rad = StemRadius(seg, v, angle, rootSlope);
        float3 worldPos = center + normal * rad;
        float snowAmt = seasonStemSnowMask(worldPos, normal, TreeDraw.Season);
        worldPos += normalize(normal + float3(0.0, 0.85, 0.0)) * (snowAmt * min(rad * 0.35, 0.045));

        StemForwardVertex o;
        o.Pos = mul(float4(worldPos, 1.0), View.ViewProjection);
        o.WorldPos = worldPos;
        o.Normal = normal - tanDir * rootSlope;
        o.Tangent = bitan;
        o.BarkCoord = float3(angle / TwoPi, lerp(seg.V0, seg.V1, v), TwoPi * rad);
        o.CurrClip = mul(float4(worldPos, 1.0), Frame.ViewProjNoJitter);
        o.PrevClip = mul(float4(worldPos + lerp(prevShift0, prevShift1, v), 1.0), Frame.PrevViewProj);
        o.Meta = seg.Meta;
        o.SeedHash = seg.SeedHash;
        o.RestPos = worldPos - lerp(sway0, sway1, v);
        verts[lane] = o;
    }

    for (uint t = lane; t < triCount; t += 64u)
    {
        uint quad = t >> 1u;
        uint row = quad / sides;
        uint col = quad % sides;
        uint a = row * cols + col;
        uint b = a + 1u;
        uint c = a + cols;
        uint d = b + cols;
        tris[t] = (t & 1u) == 0u ? uint3(a, b, d) : uint3(a, d, c);
    }
}

[shader("fragment")]
TreeCoverageOutput fragmentMain(StemForwardVertex i)
{
    float weight = float(TreeCameraCoverage(i.Meta)) * (1.0 / 63.0);
    uint coverage = OrderedTreeSamples(weight, i.Pos.xy, TreeDraw.Samples);
    if (coverage == 0u) discard;

    uint species = UnpackSpecies(i.Meta);
    bool trunk = UnpackLevel(i.Meta) == 0u;
    TreeSpeciesGpu sp = Species[species];
    SurfaceMaterialGpu barkMat = SurfaceMaterials[sp.BarkMaterialId];
    bool useMatRecord = (barkMat.Flags & MaterialFlagPresent) != 0u && sp.BarkMaterialId >= 16u;
    Surface s;
    s.BaseColor = useMatRecord ? barkMat.HighColorGrass.rgb : sp.BarkColor.rgb;
    s.Alpha = 1.0;
    s.Normal = normalize(i.Normal);
    s.Metallic = 0.0;
    s.Roughness = useMatRecord ? barkMat.LowColorRoughness.w : sp.BarkColor.w;
    s.Emissive = 0.0;

    float2 pixelSize = fwidth(i.BarkCoord.xy);
    float3 toCamera = Frame.CameraPosNear.xyz - i.WorldPos;
    float distance = length(toCamera);
    float fade = 1.0 - smoothstep(40.0, 90.0, distance);
    float ao = 1.0;
    float sunVisibility = 1.0;
    if (fade > 0.0)
    {
        float3 t = normalize(i.Tangent - s.Normal * dot(s.Normal, i.Tangent));
        ProceduralSurface bark = useMatRecord
            ? evaluateBarkSurfaceRecord(i.BarkCoord, pixelSize, i.SeedHash, barkMat, trunk,
                s.Normal, t, toCamera / max(distance, 1e-4), distance)
            : evaluateBarkSurface(i.BarkCoord, pixelSize, i.SeedHash, sp.BarkVariant, trunk,
                s.Normal, t, toCamera / max(distance, 1e-4), distance, sp.BarkColor, sp.BarkMaterial);
        s.BaseColor = lerp(s.BaseColor, bark.Lighting.BaseColor, fade);
        s.Normal = normalize(lerp(s.Normal, bark.Lighting.Normal, fade));
        s.Roughness = lerp(s.Roughness, bark.Lighting.Roughness, fade);
        ao = lerp(1.0, bark.AmbientOcclusion, fade);
    }
    float season = TreeDraw.Season;
    float snowW = seasonSnowWeight(season);
    float autumnW = seasonAutumnWeight(season);
    float rtGiWeight = ((Frame.RtGiFlags & 1u) != 0u) ? (1.0 - smoothstep(95.0, 125.0, distance)) : 0.0;
    if (trunk && i.BarkCoord.y < RootSoilHeight + 1.0 && distance < 52.0)
    {
        float groundY = sampleClipmapHeight(HeightAtlas, i.WorldPos.xz, 0u);
        float aboveGround = max(0.0, i.WorldPos.y - groundY);
        float patch = surfacePerlin(i.WorldPos.xz * 4.0 + float2(0.0, i.WorldPos.y * 2.0));
        float nearFade = 1.0 - smoothstep(32.0, 52.0, distance);
        float soilLine = RootSoilHeight * lerp(0.55, 1.3, patch);
        float soil = (1.0 - smoothstep(0.03, soilLine, aboveGround)) * nearFade * RootSoilBlend;
        float3 mossCol = lerp(float3(0.040, 0.075, 0.017), float3(0.082, 0.068, 0.048), saturate(snowW * 0.90 + autumnW * 0.35));
        float3 coating = lerp(float3(0.092, 0.058, 0.029), mossCol,
            smoothstep(0.36, 0.65, patch));
        s.BaseColor = lerp(s.BaseColor, coating, soil * (1.0 - snowW * 0.55));
        s.Roughness = lerp(s.Roughness, 0.94, soil);

        float broadContact = 1.0 - smoothstep(0.0, RootContactHeight, aboveGround);
        float tightContact = 1.0 - smoothstep(0.0, 0.18, aboveGround);
        // Under RTGI keep only tight 0.18 m root-contact micro-AO (broad darkening comes from traced bounce).
        float contact = lerp(broadContact * 0.65 + tightContact * 0.35, tightContact * 0.60, rtGiWeight) * nearFade;
        ao *= 1.0 - RootContactAo * contact;
        sunVisibility -= 0.32 * contact;
    }

    // Winter snow accumulation along upward-facing trunk flares and horizontal/leaning limbs.
    if (snowW > 0.001)
    {
        float stemSnow = seasonStemSnowMask(i.WorldPos, s.Normal, season);
        float snowDetail = surfacePerlin(i.WorldPos.xz * 3.5 + float2(i.WorldPos.y * 2.5, 0.0));
        float snowCover = smoothstep(0.18, 0.72, stemSnow + (snowDetail - 0.5) * 0.25 * snowW);
        s.BaseColor = lerp(s.BaseColor, SnowAlbedo * (0.94 + 0.12 * snowDetail), snowCover * 0.92);
        s.Roughness = lerp(s.Roughness, 0.65, snowCover);
    }

    // Match stand-level canopy occlusion used by terrain, grass, and distant trees, plus own-crown self-occlusion.
    // Bypass macro canopy AO when Phase 5 RTGI is active so indirect lighting is not double-darkened.
    float stand = SegmentStandCoverage(i.Meta);
    bool snag = (i.Meta & SnagBit) != 0u;
    float canopyAo = lerp(1.0, understorySkyVisibility(stand), 0.72);
    if (!snag)
    {
        float crownStart = sp.Height * sp.BaseSize;
        float inCrown = smoothstep(crownStart * 0.45, crownStart * 1.25, i.BarkCoord.y);
        float ownCrown = species == 2u ? 0.80 : lerp(0.95, 0.80, inCrown);
        if (!trunk) ownCrown *= 0.92;
        if (species != 2u) ownCrown = lerp(ownCrown, 0.98, snowW * 0.85);
        canopyAo *= ownCrown;
    }
    if (species != 2u) canopyAo = lerp(canopyAo, 1.0, snowW * 0.55);
    ao *= lerp(canopyAo, 1.0, rtGiWeight);

    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    TreeCoverageOutput o;
    float distantSun = distantTerrainSun(HeightAtlas, i.WorldPos, TreeDraw.TerrainSeed);
    // Subtle seasonal indirect bounce inside sunlit stands (fallback only; RTGI computes real bounce).
    if (rtGiWeight < 0.999)
    {
        float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
        float sunUp = smoothstep(0.0, 0.35, sunL.y);
        float cloudShadow = EvaluateCloudShadow(
            i.WorldPos, sunL, Frame.CloudShadowInfo.xy, Frame.CloudShadowInfo.z,
            Frame.CloudShadowInfo.w, Frame.HorizonColor.w, Frame.CloudShadowContrast);
        float bounceDir = 0.65 + 0.35 * (s.Normal.y * 0.5 + 0.5);
        float3 bounceCol = float3(0.78, 1.02, 0.55);
        bounceCol = lerp(bounceCol, float3(1.12, 0.80, 0.36), autumnW);
        bounceCol = lerp(bounceCol, float3(0.78, 0.86, 0.96), snowW);
        s.Emissive += s.BaseColor * bounceCol * Frame.SunColor.rgb
            * (Frame.SunDirIntensity.w * 0.014 * stand * ao * bounceDir * sunUp * cloudShadow * distantSun * MacroSunVisibility(i.WorldPos) * (1.0 - rtGiWeight));
    }
    // Decouple world-space cache indirect lookup from wind sway while keeping i.WorldPos for direct sun shadows.
    o.Color = float4(Shade(s, i.WorldPos, i.Pos, ao, sunVisibility, distantSun, i.RestPos - i.WorldPos), 1.0);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    o.Coverage = coverage;
    return o;
}
