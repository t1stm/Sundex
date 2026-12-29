// Opaque forward mesh shader for GPU-generated Hermite spline stem segments with procedural bark shading.
// With VIS, tree_stem_vis_shade takes the place of the entry points and shades the same in compute (shadeStem).
import sundex;
import sundex_bindless;
import r3d_common;
import r3d_atmosphere;
import r3d_lighting;
import tree_common;
import tree_stems;
import tree_bark_maps;
import tree_bark;
import forest_crown;
import distant_lighting;
import surface_materials;
import surface_noise;
import world_terrain;
import level_data;
import seasons;
#ifndef VIS
import tree_occlusion;

#include "tree_stem_groups.slang"
#else
[[vk::binding(11, 0)]] StructuredBuffer<StemSegmentRecord> Segments;
[[vk::binding(13, 0)]] ConstantBuffer<TreeDrawUniforms> TreeDraw;
#endif

[[vk::binding(10, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;

static const float RootSoilHeight = 0.85; // Metres above the local terrain.
static const float RootSoilBlend = 0.80;
static const float RootContactHeight = 0.65;
static const float RootContactAo = 0.56;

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
#ifdef VIS
    float3 Drawn; // where the vertex is drawn, which WorldPos leaves out the relief of
#endif
};

#ifndef VIS
bool DrawsStem(uint place, uint perGroup, out uint idx)
{
    return CameraDrawsStem(Segments, Counters, TreeDraw, place, perGroup, idx);
}

uint StemPatches(uint idx)
{
    StemSegmentRecord seg = Segments[idx];
    return CameraStemPatches(seg, Species[UnpackSpecies(seg.Meta)], TreeDraw);
}

#endif

StemForwardVertex tubeVertex(StemSegmentRecord seg, StemTube tube, uint lane, bool relief, TreeSpeciesGpu species)
{
    // Last frame's sway at the segment ends, for motion vectors.
    // ponytail: the shift is blended linearly along the segment rather than re-solving the Hermite curve.
    float3 unusedDeriv;
    float3 prevShift0 = TreeWindSway(seg.P0, seg.V0, TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime.zwzw, unusedDeriv)
        - tube.Sway0;
    float3 prevShift1 = TreeWindSway(seg.P1, seg.V1, TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime.zwzw, unusedDeriv)
        - tube.Sway1;

    StemPoint p = StemTubePoint(seg, tube, lane);
    float3 snow = StemSnowOffset(p, TreeDraw.Season);
    // Lit as if it had no relief, which the shadow maps don't have either.
    float3 lit = p.Position + snow;
    if (relief) p.Position += StemRelief(seg, tube, p, species);
    p.Position += snow;

    StemForwardVertex o;
#ifdef VIS
    o.Pos = VisStemClip(p.Position);
    o.Drawn = p.Position;
#else
    o.Pos = ViewClip(p.Position);
#endif
    o.WorldPos = lit;
    o.Normal = p.Normal - p.Along * p.RootSlope;
    o.Tangent = cross(p.Along, p.Normal);
    o.BarkCoord = float3(p.Angle / TwoPi, lerp(seg.V0, seg.V1, p.V), TwoPi * p.Radius);
    o.CurrClip = ViewClipNoJitter(p.Position);
    o.PrevClip = PrevViewClip(p.Position + lerp(prevShift0, prevShift1, p.V));
    o.Meta = seg.Meta;
    o.SeedHash = seg.SeedHash;
    o.RestPos = lit - lerp(tube.Sway0, tube.Sway1, p.V);
    return o;
}

#ifndef VIS
[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex, STEM_PAYLOAD
    OutputVertices<StemForwardVertex, 64> verts, OutputIndices<uint3, 124> tris)
{
    uint patch;
    uint idx = GROUP_STEM(patch);
    if (idx == NoStem)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    StemSegmentRecord seg = Segments[idx];
    TreeSpeciesGpu species = Species[UnpackSpecies(seg.Meta)];
    bool relief = StemsHavePatches && StemHasRelief(seg, species);
    StemTube tube = CameraStemTube(seg, relief, TreeDraw);
    tube.SelectPatch(patch);
    if (StemPatchHidden(seg, tube))
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    SetMeshOutputCounts(tube.VertexCount, tube.TriangleCount);

    if (lane < tube.VertexCount) verts[lane] = tubeVertex(seg, tube, lane, relief, species);

    for (uint t = lane; t < tube.TriangleCount; t += 64u)
        tris[t] = StemTubeTriangle(tube, t);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
StemForwardVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    StemSegmentRecord seg = Segments[DrawnStem(group)];
    StemTube tube = CameraStemTube(seg, false, TreeDraw);
    tube.FitGrid();
    return tubeVertex(seg, tube, tube.GridVertex(vertex, GridSides), false, Species[UnpackSpecies(seg.Meta)]);
}
#endif

// The point of a stem that a pixel shows, from between the vertices.
struct StemPixel
{
    float4 Pos; // SV_Position: pixel position and reversed-Z depth
    float3 WorldPos;
    float3 Normal;
    float3 Tangent;
    float3 BarkCoord;
    float2 PixelSize; // how much BarkCoord changes across the pixel
    float2 BarkUvDx;  // the change of BarkUv to the pixel on the right
    float2 BarkUvDy;  // and to the one below
    uint Meta;
    float SeedHash;
    float3 RestPos;
#ifdef VIS
    PixelDerivatives Pixel; // the rest of what r3d_lighting takes derivatives for
#endif
};

float3 shadeStem(StemPixel i)
{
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

    float2 barkUv = BarkUv(sp, i.Meta, i.SeedHash, i.BarkCoord.x, i.BarkCoord.y);
    float3 toCamera = Frame.CameraPosNear.xyz - i.WorldPos;
    float distance = length(toCamera);
    float fade = 1.0 - smoothstep(40.0, 90.0, distance);
    float ao = 1.0;
    float sunVisibility = 1.0;
    if (SimpleShading)
    {
        if (HasBakedBark(sp.BarkVariant))
        {
            BakedBark baked = SampleBakedBark(sp.BarkVariant, barkUv, i.BarkUvDx, i.BarkUvDy, 1.0);
            float3 weathered = s.BaseColor * lerp(0.95, 2.3, baked.Tone);
            s.BaseColor = lerp(s.BaseColor, lerp(s.BaseColor * 0.45, weathered, smoothstep(0.22, 0.78, baked.Height)), fade);
            ao = lerp(1.0, baked.Occlusion, fade);
        }
    }
    else if (fade > 0.0)
    {
        float3 t = i.Tangent - s.Normal * dot(s.Normal, i.Tangent);
        t *= rsqrt(max(dot(t, t), 1e-8)); // without a tangent, the bark keeps the stem's normal
        BakedBark baked = (BakedBark)0;
        if (HasBakedBark(sp.BarkVariant))
            baked = SampleBakedBark(sp.BarkVariant, barkUv, i.BarkUvDx, i.BarkUvDy,
                sp.BarkMaterial.NormalIntensity / StandardBarkIntensity(sp.BarkVariant));
        // A pixel's size a metre away. Not from derivatives, which jump when several pixels share a shaded color.
        float pixelAngle = 2.0 / (Frame.ScreenProj.y * Frame.ScreenProj.w);
        ProceduralSurface bark = useMatRecord
            ? evaluateBarkSurfaceRecord(i.BarkCoord, i.PixelSize, i.SeedHash, barkMat, trunk,
                s.Normal, t, toCamera / max(distance, 1e-4), distance, baked, pixelAngle)
            : evaluateBarkSurface(i.BarkCoord, i.PixelSize, i.SeedHash, sp.BarkVariant, trunk,
                s.Normal, t, toCamera / max(distance, 1e-4), distance, sp.BarkColor, sp.BarkMaterial, baked, pixelAngle);
        s.BaseColor = lerp(s.BaseColor, bark.Lighting.BaseColor, fade);
        s.Normal = normalize(lerp(s.Normal, bark.Lighting.Normal, fade));
        s.Roughness = lerp(s.Roughness, bark.Lighting.Roughness, fade);
        ao = lerp(1.0, bark.AmbientOcclusion, fade);
        // No shadow map is fine enough for furrows, so they shade themselves from the sun.
        if (HasBakedBark(sp.BarkVariant)) sunVisibility = lerp(1.0, smoothstep(0.15, 0.85, baked.Occlusion), fade);
    }
    float season = TreeDraw.Season;
    float snowW = seasonSnowWeight(season);
    float autumnW = seasonAutumnWeight(season);
    float rtGiWeight = ((Frame.RtGiFlags & 1u) != 0u) ? (1.0 - smoothstep(95.0, 125.0, distance)) : 0.0;
    if (!SimpleShading && trunk && i.BarkCoord.y < RootSoilHeight + 1.0 && distance < 52.0)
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
        sunVisibility *= 1.0 - 0.32 * contact;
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

    float distantSun = distantTerrainSun(HeightAtlas, i.WorldPos, TreeDraw.TerrainSeed);
    // Subtle seasonal indirect bounce inside sunlit stands (fallback only; RTGI computes real bounce).
    if (!SimpleShading && rtGiWeight < 0.999)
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
#ifdef VIS
    if (Frame.Counts.y != 0u) return DebugShading(Frame.Counts.y, s, i.WorldPos);
    return ShadeWithDerivatives(s, i.WorldPos, i.Pos, normalize(Frame.CameraPosNear.xyz - i.WorldPos), -normalize(Frame.SunDirIntensity.xyz),
        (DirectSurfaceLighting)0, ao, i.Pixel, 1.0, sunVisibility, distantSun, i.RestPos - i.WorldPos);
#else
    return Shade(s, i.WorldPos, i.Pos, ao, sunVisibility, distantSun, i.RestPos - i.WorldPos);
#endif
}

float2 stemVelocity(float4 currClip, float4 prevClip)
{
    float2 curr = currClip.xy / max(currClip.w, 1e-4);
    float2 prev = prevClip.xy / max(prevClip.w, 1e-4);
    return (curr - prev) * float2(0.5, -0.5);
}

#ifndef VIS
[shader("fragment")]
TreeForwardOutput fragmentMain(StemForwardVertex i)
{
    StemPixel p;
    p.Pos = i.Pos;
    p.WorldPos = i.WorldPos;
    p.Normal = i.Normal;
    p.Tangent = i.Tangent;
    p.BarkCoord = i.BarkCoord;
    p.PixelSize = fwidth(i.BarkCoord.xy);
    float2 barkUv = BarkUv(Species[UnpackSpecies(i.Meta)], i.Meta, i.SeedHash, i.BarkCoord.x, i.BarkCoord.y);
    p.BarkUvDx = ddx(barkUv);
    p.BarkUvDy = ddy(barkUv);
    p.Meta = i.Meta;
    p.SeedHash = i.SeedHash;
    p.RestPos = i.RestPos;
    TreeForwardOutput o;
    o.Color = float4(shadeStem(p), 1.0);
    o.Velocity = stemVelocity(i.CurrClip, i.PrevClip);
    return o;
}
#endif
