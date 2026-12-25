// Transparent mesh-shader renderer for 3D tumbling autumn falling leaves & ground-piled leaves.
// Runs inside SkyTransparentParticles (ColorCount = 1 HDR target, reversed-Z depth test, depth write off,
// premultiplied alpha, CullMode.None). One thread per leaf, 64 leaves = up to 256 verts, 128 tris per workgroup.
import sundex;
import r3d_common;
import r3d_atmosphere;
import r3d_lighting;
import world_terrain;
import seasons;

struct FallingLeafParticle
{
    float3 Pos;
    float  Seed;
    float3 Vel;
    float  State;
    float3 Angles;
    uint   Meta;
};

struct FallingLeafDrawUniforms
{
    float4 boxCenterAndSeason; // xyz = boxCenter, w = season [0, 4)
    float4 boxHalfAndWeight;   // xyz = (18, 9, 18), w = leafFallWeight [0..1]
    uint4  countsAndSeed;      // x = activeCount, y = worldSeed, z = vistaFeatures, w = 0
};

[[vk::binding(10, 0)]] StructuredBuffer<FallingLeafParticle> Particles;
[[vk::binding(11, 0)]] ConstantBuffer<FallingLeafDrawUniforms> LeafDraw;
[[vk::binding(12, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(13, 0)]] Sampler2DArray VistaAtlas;
[[vk::binding(14, 0)]] Sampler2D LeafAtlas;

static const float LeafPi = 3.14159265;
static const float3 OakSummerLeaf   = float3(0.064, 0.122, 0.037);
static const float3 BirchSummerLeaf = float3(0.116, 0.186, 0.048);

struct LeafVertex
{
    float4 Pos       : SV_Position;
    float3 WorldPos  : TEXCOORD0;
    nointerpolation float3 Normal    : TEXCOORD1;
    float2 Uv        : TEXCOORD2;
    nointerpolation float4 ColorFade : TEXCOORD3; // rgb = species-matched autumn base color, a = fade [0..1]
    nointerpolation uint   TileFlags : TEXCOORD4; // bits 0..1 = tile, bit 2 = species, bit 3 = settled
    nointerpolation float  Stand     : TEXCOORD5; // local canopy coverage for subtle ground-pile AO
};

groupshared uint sAlive;

struct LeafSampleGrad
{
    float2 AtlasUv;
    float2 Ddx;
    float2 Ddy;
};

// Tile-safe anisotropic gradient helper for the 256x256 2x2 single-leaf atlas (128x128 tiles).
// Clamps mip LOD <= 6 and clamps both texel center and filter half-span strictly inside each tile
// so adjacent oak/birch tiles never bleed at any distance or grazing angle.
LeafSampleGrad LeafAtlasGrad(float2 uv, uint tileIdx)
{
    uint2 tile = uint2(tileIdx & 1u, (tileIdx >> 1u) & 1u);
    const float tileSize = 128.0;
    const float invAtlas = 1.0 / 256.0;

    float2 dx = ddx(uv) * tileSize;
    float2 dy = ddy(uv) * tileSize;

    float a = dot(dx, dx);
    float b = dot(dy, dy);
    float c = dot(dx, dy);
    float disc = sqrt(max((a - b) * (a - b) + 4.0 * c * c, 0.0));
    float pMax = sqrt(0.5 * (a + b + disc));
    float pMin = sqrt(max(0.5 * (a + b - disc), 0.0));
    float anisoFootprint = max(pMin, pMax * (1.0 / 16.0));

    float lod = clamp(log2(max(anisoFootprint, 1.0)), 0.0, 6.0);
    float lodScale = anisoFootprint > 64.0 ? (64.0 / anisoFootprint) : 1.0;
    dx *= lodScale;
    dy *= lodScale;

    // Smooth inset covering the coarser trilinear tap (min(lod + 1, 6)) so bilinear filtering stays inside tile.
    float inset = 0.5 * exp2(min(lod + 1.0, 6.0));
    float2 texel = clamp(uv * tileSize, float2(inset), float2(tileSize - inset));

    float2 room = max(min(texel, float2(tileSize) - texel), float2(inset));
    float2 halfSpan = 0.5 * float2(length(float2(dx.x, dy.x)), length(float2(dx.y, dy.y)));
    float2 clampScale = min(float2(1.0), room / max(halfSpan, float2(1e-5)));
    dx *= clampScale;
    dy *= clampScale;

    LeafSampleGrad g;
    g.AtlasUv = (float2(tile) * tileSize + texel) * invAtlas;
    g.Ddx = dx * invAtlas;
    g.Ddy = dy * invAtlas;
    return g;
}

struct LeafQuad
{
    bool Alive;
    float3 Center;
    float3 HalfRight;
    float3 HalfForward;
    float3 LeafNormal;
    float4 ColorFade;
    uint TileFlags;
    float Stand;
};

LeafQuad particleQuad(uint idx)
{
    bool alive = false;
    float3 center = float3(0.0);
    float3 halfRight = float3(0.0);
    float3 halfForward = float3(0.0);
    float3 leafNormal = float3(0.0, 1.0, 0.0);
    float4 colorFade = float4(0.0);
    uint tileFlags = 0u;
    float stand = 0.0;

    if (idx < LeafDraw.countsAndSeed.x)
    {
        FallingLeafParticle p = Particles[idx];
        if (p.State >= 0.0)
        {
            float3 camPos = Frame.CameraPosNear.xyz;
            float3 toLeaf = p.Pos - camPos;
            float camDist = length(toLeaf);

            float4 centerClip = ViewClip(p.Pos);
            bool inFrustum = centerClip.w > 0.35 && camDist > 0.40;
            if (inFrustum)
            {
                float3 ndc = centerClip.xyz / centerClip.w;
                inFrustum = abs(ndc.x) <= 1.16 && abs(ndc.y) <= 1.16 && ndc.z > 0.0 && ndc.z <= 1.0;
            }

            if (inFrustum)
            {
                bool settled = p.State >= 1.0;
                float3 boxCenter = LeafDraw.boxCenterAndSeason.xyz;
                float  season    = LeafDraw.boxCenterAndSeason.w;
                float  weight    = LeafDraw.boxHalfAndWeight.w;

                // Near-lens fade (0.45..1.1 m), box-edge fade (13.5..18.0 m), and smooth spawn/recycle fades.
                float nearFade = smoothstep(0.45, 1.10, camDist);
                float2 relXZ = abs(p.Pos.xz - boxCenter.xz);
                float horizEdge = max(relXZ.x, relXZ.y);
                float edgeFade = 1.0 - smoothstep(13.5, 18.0, horizEdge);

                float lifeFade;
                if (settled)
                {
                    float restAge  = p.State - 1.0;
                    float restLife = lerp(14.0, 28.0, frac(p.Seed * 11.7));
                    lifeFade = 1.0 - smoothstep(restLife - 1.5, restLife, restAge);
                }
                else
                {
                    // Gentle 0.5 s fade-in when respawning up in the canopy (kicked leaves start at 0.025 -> full opacity).
                    lifeFade = smoothstep(0.0, 0.02, p.State);
                }

                float fade = nearFade * edgeFade * lifeFade * saturate(weight * 1.15);

                if (fade > 0.01)
                {
                    uint tile    = p.Meta & 3u;
                    uint species = (p.Meta >> 2u) & 1u;
                    float hueVar  = float((p.Meta >> 8u) & 255u) * (2.0 / 255.0) - 1.0; // [-1, 1]
                    float sizeVar = float((p.Meta >> 16u) & 255u) * (1.0 / 255.0);      // [0, 1]

                    // Build true 3D orthonormal frame:
                    // Airborne -> full 3D Euler tumble (yaw, pitch, roll).
                    // Settled  -> terrain-normal aligned with subtle organic pile tilt.
                    float3 axisRight;
                    float3 axisForward;
                    if (settled)
                    {
                        float3 groundN = sampleClipmapNormal(HeightAtlas, p.Pos.xz, 0u);
                        float3 ref0 = abs(groundN.y) < 0.99 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
                        float3 t0 = normalize(cross(ref0, groundN));
                        float3 b0 = cross(groundN, t0);
                        leafNormal = normalize(groundN + t0 * p.Angles.y + b0 * p.Angles.z);

                        float3 ref1 = abs(leafNormal.y) < 0.99 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
                        float3 t1 = normalize(cross(ref1, leafNormal));
                        float3 b1 = cross(leafNormal, t1);
                        float cy = cos(p.Angles.x);
                        float sy = sin(p.Angles.x);
                        axisRight   = t1 * cy + b1 * sy;
                        axisForward = -t1 * sy + b1 * cy;
                    }
                    else
                    {
                        float cy = cos(p.Angles.x), sy = sin(p.Angles.x);
                        float cp = cos(p.Angles.y), sp = sin(p.Angles.y);
                        float cr = cos(p.Angles.z), sr = sin(p.Angles.z);
                        axisRight   = float3(cy * cr + sy * sp * sr, cp * sr, -sy * cr + cy * sp * sr);
                        axisForward = float3(-cy * sr + sy * sp * cr, cp * cr, sy * sr + cy * sp * cr);
                        leafNormal  = float3(sy * cp, -sp, cy * cp);
                    }

                    // Physical leaf dimensions (~0.10..0.17 m; Oak slightly larger/broader than Birch).
                    float leafLen = species == 0u
                        ? lerp(0.125, 0.172, sizeVar)
                        : lerp(0.100, 0.138, sizeVar);
                    float leafWid = species == 0u
                        ? leafLen * lerp(0.82, 0.96, frac(p.Seed * 7.7))
                        : leafLen * lerp(0.76, 0.90, frac(p.Seed * 7.7));
                    float halfW = leafWid * 0.5;
                    float halfL = leafLen * 0.5;

                    // Rich species-matched autumn colors from seasonFoliageColor.
                    // Detached falling leaves are already senesced (gold, orange, crimson, russet / gold, amber, ochre).
                    float3 summerCol = species == 0u ? OakSummerLeaf : BirchSummerLeaf;
                    float spOffset   = species == 0u ? 0.0 : -0.18;
                    float effSeason  = seasonEffective(season, spOffset, hueVar * 0.5);
                    float senescedS  = max(effSeason, 2.94 + hueVar * 0.24);
                    float3 baseCol   = seasonFoliageColor(summerCol, species, senescedS, hueVar);

                    // Subtle per-leaf autumn hue sparkle (vibrant crimson/amber/gold variety matching canopy).
                    float3 warmShift = hueVar >= 0.0
                        ? lerp(float3(1.0), float3(1.22, 0.72, 0.55), hueVar)
                        : lerp(float3(1.0), float3(1.14, 1.20, 0.72), -hueVar);
                    baseCol *= lerp(float3(1.0), warmShift, 0.65);

                    // Settled ground leaves shift slightly drier/deeper/warmer to blend naturally into forest-floor drifts.
                    if (settled)
                    {
                        float dryMix = lerp(0.24, 0.54, frac(p.Seed * 19.1));
                        baseCol = lerp(baseCol, baseCol * float3(0.84, 0.72, 0.60) + float3(0.018, 0.009, 0.003), dryMix);
                    }

                    stand = (LeafDraw.countsAndSeed.z & ForestEdges) != 0u
                        ? sampleVistaSurface(VistaAtlas, p.Pos.xz, 0u).a
                        : 0.75;

                    center      = p.Pos;
                    halfRight   = axisRight * halfW;
                    halfForward = axisForward * halfL;
                    colorFade   = float4(baseCol, fade);
                    tileFlags   = tile | (species << 2u) | (settled ? 8u : 0u);
                    alive       = true;
                }
            }
        }
    }

    LeafQuad quad;
    quad.Alive = alive;
    quad.Center = center;
    quad.HalfRight = halfRight;
    quad.HalfForward = halfForward;
    quad.LeafNormal = leafNormal;
    quad.ColorFade = colorFade;
    quad.TileFlags = tileFlags;
    quad.Stand = stand;
    return quad;
}

LeafVertex quadVertex(LeafQuad quad, uint corner)
{
    LeafVertex v;
    v.Uv        = float2(float(corner & 1u), float(corner >> 1u));
    v.WorldPos  = quad.Center + quad.HalfRight * (v.Uv.x * 2.0 - 1.0) + quad.HalfForward * (v.Uv.y * 2.0 - 1.0);
    v.Pos       = ViewClip(v.WorldPos);
    v.Normal    = quad.LeafNormal;
    v.ColorFade = quad.ColorFade;
    v.TileFlags = quad.TileFlags;
    v.Stand     = quad.Stand;
    return v;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<LeafVertex, 256> verts,
    OutputIndices<uint3, 128> tris)
{
    if (gtid == 0u) sAlive = 0u;
    GroupMemoryBarrierWithGroupSync();

    uint idx = groupId.x * 64u + gtid;

    LeafQuad quad = particleQuad(idx);
    bool alive = quad.Alive;
    uint slot = 0u;
    if (alive) InterlockedAdd(sAlive, 1u, slot);
    GroupMemoryBarrierWithGroupSync();
    SetMeshOutputCounts(sAlive * 4u, sAlive * 2u);
    if (!alive) return;

    uint vBase = slot * 4u;
    for (uint corner = 0u; corner < 4u; ++corner) verts[vBase + corner] = quadVertex(quad, corner);
    tris[slot * 2u]      = uint3(vBase, vBase + 1u, vBase + 3u);
    tris[slot * 2u + 1u] = uint3(vBase, vBase + 3u, vBase + 2u);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
LeafVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    LeafQuad quad = particleQuad(group * 64u + (vertex >> 2u));
    if (quad.Alive) return quadVertex(quad, vertex & 3u);
    LeafVertex o = (LeafVertex)0;
    o.Pos = OutsideClip;
    return o;
}

[shader("fragment")]
float4 fragmentMain(LeafVertex i, bool isFrontFace : SV_IsFrontFace) : SV_Target0
{
    uint tile    = i.TileFlags & 3u;
    uint species = (i.TileFlags >> 2u) & 1u;
    bool settled = (i.TileFlags & 8u) != 0u;

    // Evaluate tile-clamped gradients in uniform quad control flow before any discard.
    LeafSampleGrad grad = LeafAtlasGrad(i.Uv, tile);
    float4 tex = LeafAtlas.SampleGrad(grad.AtlasUv, grad.Ddx, grad.Ddy);

    float alpha = saturate(tex.a * i.ColorFade.a);
    if (tex.a < 0.06 || alpha <= 0.04)
        discard;

    // Unpremultiply linear vein/midrib/mottle surface modulation.
    float3 detail = tex.rgb / max(tex.a, 0.06);
    float3 leafAlbedo = i.ColorFade.rgb * detail;

    // Slight matte underside variation when airborne leaves flip over.
    if (!settled && !isFrontFace)
    {
        float luma = dot(leafAlbedo, float3(0.2126, 0.7152, 0.0722));
        leafAlbedo = lerp(leafAlbedo, float3(luma), 0.16) * 1.08;
    }

    float3 N = settled ? normalize(i.Normal) : (isFrontFace ? normalize(i.Normal) : -normalize(i.Normal));
    float3 toCam = Frame.CameraPosNear.xyz - i.WorldPos;
    float viewDist = length(toCam);
    float3 v = toCam / max(viewDist, 1e-5);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    float season = LeafDraw.boxCenterAndSeason.w;

    Surface s;
    s.BaseColor = leafAlbedo;
    s.Alpha     = 1.0;
    s.Normal    = N;
    s.Metallic  = 0.0;
    s.Roughness = settled ? 0.84 : (isFrontFace ? 0.56 : 0.72);
    s.Emissive  = float3(0.0);

    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    float nl = dot(N, sunL);
    float wrap = settled ? 0.08 : 0.20;
    float wrappedDiffuse = saturate((nl + wrap) / (1.0 + wrap));
    direct.SunTransmission = leafAlbedo * ((wrappedDiffuse - saturate(nl)) / LeafPi);

    // Warm backlit sun translucency on airborne tumbling leaves (+ opposite-side RTGI cache bounce when enabled).
    if (!settled)
    {
        float3 hLt = normalize(sunL + N * 0.25);
        float forwardScatter = pow(saturate(dot(v, -hLt)), 3.0) * 0.85;
        float backlight = saturate(0.26 - nl * 1.05);
        float3 transTint = seasonLeafTransmissionTint(season, species);
        float3 transColor = leafAlbedo * transTint * (0.18 + forwardScatter) * backlight * 0.62;
        direct.SunTransmission += transColor;

        if ((Frame.RtGiFlags & 1u) != 0u)
        {
            float3 backIndirect = SampleGlobalIndirectDiffuse(i.WorldPos, -N, i.Pos.xy, float3(0.0));
            float3 rtTransAlbedo = leafAlbedo * (transTint * float3(0.75, 0.85, 0.92)) * 0.45;
            s.Emissive += backIndirect * rtTransAlbedo;
        }
    }

    // Offset shadow receiver slightly toward sun & normal so ground-piled leaves never self-shadow against terrain.
    float3 receiverPos = i.WorldPos + sunL * (settled ? 0.09 : 0.05) + N * (settled ? 0.05 : 0.02);

    // Subtle forest-floor occlusion for settled leaves (relaxed under RTGI where the cache captures true canopy occlusion).
    float rtGiActive = ((Frame.RtGiFlags & 1u) != 0u) ? 1.0 : 0.0;
    float ao = settled
        ? lerp(lerp(0.95, 0.72, saturate(i.Stand)), 0.92, rtGiActive)
        : 1.0;

    float3 lit = ShadeWithDirectLighting(s, receiverPos, i.Pos, v, sunL, direct, ao, 1.0, 1.0, 1.0);

    // Premultiplied alpha output for SkyTransparentParticles HDR target.
    return float4(lit * alpha, alpha);
}
