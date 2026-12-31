// The materials painted on the ground, for the passes that draw the terrain for the camera.
module terrain_paint;

import sundex_bindless;
import r3d_common;
import world_terrain;
import level_data;
import seasons;

[[vk::binding(23, 0)]] Sampler2DArray MaterialAtlas;

public float hash21(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

float2 hash22(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

// Stochastic hex-tiling texture lookup using analytic screen-space derivatives (zero mip seams at cell borders).
// Paving has a pattern that shifted copies would break, so it tiles as it is.
float4 sampleHexTiled(uint texIdx, float2 uv, float2 dx, float2 dy, bool shuffled)
{
    if (!shuffled) return sxTextures[NonUniformResourceIndex(texIdx - 1u)].SampleGrad(sxSamplers[RepeatSampler], uv, dx, dy);
    float2 skewed = float2(uv.x - uv.y * 0.57735027, uv.y * 1.15470054);
    float2 cell = floor(skewed);
    float2 f = frac(skewed);
    float2 v1, v2, v3;
    float w1, w2, w3;
    if (f.x + f.y < 1.0)
    {
        v1 = cell;
        v2 = cell + float2(1.0, 0.0);
        v3 = cell + float2(0.0, 1.0);
        w1 = 1.0 - f.x - f.y;
        w2 = f.x;
        w3 = f.y;
    }
    else
    {
        v1 = cell + float2(1.0, 1.0);
        v2 = cell + float2(1.0, 0.0);
        v3 = cell + float2(0.0, 1.0);
        w1 = f.x + f.y - 1.0;
        w2 = 1.0 - f.y;
        w3 = 1.0 - f.x;
    }
    float3 w = max(float3(w1, w2, w3), 1e-4);
    w *= w;
    w *= w;
    w /= (w.x + w.y + w.z);
    let tex = sxTextures[NonUniformResourceIndex(texIdx - 1u)];
    let samp = sxSamplers[RepeatSampler];
    float4 c = float4(0.0);
    float wSum = 0.0;
    if (w.x > 0.005) { c += tex.SampleGrad(samp, uv + hash22(v1), dx, dy) * w.x; wSum += w.x; }
    if (w.y > 0.005) { c += tex.SampleGrad(samp, uv + hash22(v2), dx, dy) * w.y; wSum += w.y; }
    if (w.z > 0.005) { c += tex.SampleGrad(samp, uv + hash22(v3), dx, dy) * w.z; wSum += w.z; }
    return c / max(wSum, 1e-4);
}

public float4 sampleTriplanarHex(uint texIdx, float3 worldPos, float3 dpdx, float3 dpdy, float3 N, float invTile, bool shuffled)
{
    float3 an = abs(N);
    if (an.y > 0.92)
        return sampleHexTiled(texIdx, worldPos.xz * invTile, dpdx.xz * invTile, dpdy.xz * invTile, shuffled);

    float3 w = an * an;
    w *= w;
    w /= max(w.x + w.y + w.z, 1e-4);
    float4 c = float4(0.0);
    float wSum = 0.0;
    if (w.x > 0.01) { c += sampleHexTiled(texIdx, worldPos.zy * invTile, dpdx.zy * invTile, dpdy.zy * invTile, shuffled) * w.x; wSum += w.x; }
    if (w.y > 0.01) { c += sampleHexTiled(texIdx, worldPos.xz * invTile, dpdx.xz * invTile, dpdy.xz * invTile, shuffled) * w.y; wSum += w.y; }
    if (w.z > 0.01) { c += sampleHexTiled(texIdx, worldPos.xy * invTile, dpdx.xy * invTile, dpdy.xy * invTile, shuffled) * w.z; wSum += w.z; }
    return c / max(wSum, 1e-4);
}

// Green points up the image, against v.
public float3 sampleTriplanarNormal(uint texIdx, float3 worldPos, float3 dpdx, float3 dpdy, float3 N, float invTile, bool shuffled, float strength)
{
    float3 an = abs(N);
    if (an.y > 0.92)
    {
        float2 t = (sampleHexTiled(texIdx, worldPos.xz * invTile, dpdx.xz * invTile, dpdy.xz * invTile, shuffled).xy * 2.0 - 1.0) * strength;
        float nz = sqrt(saturate(1.0 - dot(t, t)));
        return normalize(float3(t.x, nz * sign(N.y), -t.y));
    }

    float3 w = an * an;
    w *= w;
    w /= max(w.x + w.y + w.z, 1e-4);
    float3 blended = float3(0.0);
    if (w.y > 0.01)
    {
        float2 t = (sampleHexTiled(texIdx, worldPos.xz * invTile, dpdx.xz * invTile, dpdy.xz * invTile, shuffled).xy * 2.0 - 1.0) * strength;
        float nz = sqrt(saturate(1.0 - dot(t, t)));
        blended += float3(t.x, nz * sign(N.y), -t.y) * w.y;
    }
    if (w.x > 0.01)
    {
        float2 t = (sampleHexTiled(texIdx, worldPos.zy * invTile, dpdx.zy * invTile, dpdy.zy * invTile, shuffled).xy * 2.0 - 1.0) * strength;
        float nz = sqrt(saturate(1.0 - dot(t, t)));
        blended += float3(nz * sign(N.x), -t.y, t.x) * w.x;
    }
    if (w.z > 0.01)
    {
        float2 t = (sampleHexTiled(texIdx, worldPos.xy * invTile, dpdx.xy * invTile, dpdy.xy * invTile, shuffled).xy * 2.0 - 1.0) * strength;
        float nz = sqrt(saturate(1.0 - dot(t, t)));
        blended += float3(t.x, -t.y, nz * sign(N.z)) * w.z;
    }
    return normalize(blended);
}

// One lookup, the same size from every direction, so that it doesn't need the slow lookup with derivatives.
public float3 sampleSimple(uint texIdx, float2 uv, float2 dx, float2 dy)
{
    let texture = sxTextures[NonUniformResourceIndex(texIdx - 1u)];
    uint w, h;
    texture.GetDimensions(w, h);
    float mip = 0.5 * log2(max(max(dot(dx, dx), dot(dy, dy)), 1e-12) * float(w) * float(h));
    return texture.SampleLevel(sxSamplers[RepeatSampler], uv, max(mip - 0.5, 0.0)).rgb;
}

// Average color of a texture.
public float3 textureMean(uint texIdx)
{
    return texIdx == NoTexture ? float3(0.5) : sxTextures[NonUniformResourceIndex(texIdx - 1u)].SampleLevel(sxSamplers[RepeatSampler], float2(0.5), 16.0).rgb;
}

public float valueNoise2D(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = hash21(i);
    float b = hash21(i + float2(1.0, 0.0));
    float c = hash21(i + float2(0.0, 1.0));
    float d = hash21(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

void addMaterialWeight(inout uint ids[3], inout float weights[3], uint id, float w)
{
    if (w <= 0.0005) return;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        if (ids[k] == id && weights[k] > 0.0)
        {
            weights[k] += w;
            return;
        }
    }
    int minIdx = 0;
    if (weights[1] < weights[minIdx]) minIdx = 1;
    if (weights[2] < weights[minIdx]) minIdx = 2;
    if (w > weights[minIdx])
    {
        ids[minIdx] = id;
        weights[minIdx] = w;
    }
}

void sampleMaterialAtlasLevel(
    float2 worldXZ,
    uint level,
    float levelWeight,
    inout uint ids[3],
    inout float weights[3],
    inout float totalPaint)
{
    float texelSize = float(1u << level);
    float2 g = worldXZ / texelSize;
    float2 f0 = floor(g);
    int2 i0 = int2(f0);
    float2 f = g - f0;

    float4 t00 = MaterialAtlas.Load(int4(uint2(i0) & 255u, level, 0));
    float4 t10 = MaterialAtlas.Load(int4(uint2(i0 + int2(1, 0)) & 255u, level, 0));
    float4 t01 = MaterialAtlas.Load(int4(uint2(i0 + int2(0, 1)) & 255u, level, 0));
    float4 t11 = MaterialAtlas.Load(int4(uint2(i0 + int2(1, 1)) & 255u, level, 0));
    if (max(max(t00.a, t10.a), max(t01.a, t11.a)) <= 0.0005) return;

    float4 taps[4] = { t00, t10, t01, t11 };
    float tapW[4] = {
        (1.0 - f.x) * (1.0 - f.y) * levelWeight,
        f.x * (1.0 - f.y) * levelWeight,
        (1.0 - f.x) * f.y * levelWeight,
        f.x * f.y * levelWeight
    };

    [unroll]
    for (int t = 0; t < 4; t++)
    {
        float cov = taps[t].a;
        if (cov <= 0.0005) continue;
        float w = tapW[t] * cov;
        totalPaint += w;
        uint matA = uint(round(taps[t].r * 255.0));
        uint matB = uint(round(taps[t].g * 255.0));
        float bF = taps[t].b;
        addMaterialWeight(ids, weights, matA, w * (1.0 - bF));
        addMaterialWeight(ids, weights, matB, w * bF);
    }
}

// The three strongest materials at a place, and how much of the ground they cover together.
public struct GroundPaint
{
    public uint Ids[3];
    public float Weights[3];
    public float Total;
};

// Reads the 4 nearest cells of this clipmap level, whose borders show in the paint.
public GroundPaint simplePaintAt(float2 xz, uint level)
{
    GroundPaint paint = (GroundPaint)0;
    sampleMaterialAtlasLevel(xz, level, 1.0, paint.Ids, paint.Weights, paint.Total);
    paint.Total = saturate(paint.Total);
    return paint;
}

// Reads the 4 nearest cells, of this clipmap level and the next.
public GroundPaint paintAt(float3 position, uint level, float morph)
{
    // Paint has a cell per metre. Without this its borders follow the cells.
    float2 xz = position.xz;
    float warp = 1.0 - smoothstep(60.0, 120.0, length(Frame.CameraPosNear.xyz - position));
    if (warp > 0.0)
    {
        float2 q = xz;
        xz += warp * (0.95 * (float2(valueNoise2D(q * 0.9), valueNoise2D(q * 0.9 + 37.3)) - 0.5)
                    + 0.45 * (float2(valueNoise2D(q * 3.7 + 11.1), valueNoise2D(q * 3.7 + 71.9)) - 0.5));
    }
    GroundPaint paint = (GroundPaint)0;
    if (morph > 0.01 && level < ClipmapLevels - 1u)
    {
        sampleMaterialAtlasLevel(xz, level, 1.0 - morph, paint.Ids, paint.Weights, paint.Total);
        sampleMaterialAtlasLevel(xz, level + 1u, morph, paint.Ids, paint.Weights, paint.Total);
    }
    else
    {
        sampleMaterialAtlasLevel(xz, level, 1.0, paint.Ids, paint.Weights, paint.Total);
    }
    paint.Total = saturate(paint.Total);
    return paint;
}

public struct TexturedGroundMacro
{
    public float3 AlbedoMul;
    public float Damp;
};

// Low-frequency world-space mottling and wear/dampness variation for textured ground (breaks up plaza/road repetition).
public TexturedGroundMacro texturedGroundMacro(float2 xz)
{
    float plaza = valueNoise2D(xz * 0.032 + float2(7.1, 13.9));
    float broad = valueNoise2D(xz * 0.085);
    float medium = valueNoise2D(xz * 0.27 + float2(19.4, 37.8));
    float field = plaza * 0.44 + broad * 0.36 + medium * 0.20;
    float damp = smoothstep(0.46, 0.80, field);
    TexturedGroundMacro m;
    m.Damp = damp;
    m.AlbedoMul = lerp(float3(0.92, 0.93, 0.97), float3(1.06, 1.04, 0.98), plaza * 0.5 + broad * 0.5)
                * (0.93 + 0.14 * medium);
    return m;
}

// Enhances natural crown-vs-crevice and macro wear/dampness roughness contrast on worn stone, cobbles and mud.
public float texturedGroundRoughness(float baseRough, float ormAo, float heightVal, bool hasHeight, float damp)
{
    float scale = Frame.AmbientGround.w;
    if (scale <= 0.001) return clamp(baseRough, 0.05, 1.0);
    // Keep a floor for high-roughness paving maps (0.92-1.0) so pale cobble/stone patches still show wear & crown contrast.
    float sheenEligible = lerp(0.55, 1.0, smoothstep(0.98, 0.72, baseRough));
    float s = min(scale, 1.5);
    float crown = hasHeight ? smoothstep(0.34, 0.76, heightVal) : smoothstep(0.48, 0.92, ormAo);
    float polished = max(baseRough * lerp(0.74, 0.42, damp), 0.24);
    float rough = lerp(baseRough, polished, crown * sheenEligible * s);
    // Broad wear/damp patches also modulate the overall surface so plazas break up at multi-metre scale.
    rough = lerp(rough, max(rough * 0.70, 0.30), damp * sheenEligible * 0.50 * s);
    rough = lerp(rough, min(rough + 0.14, 0.98), (1.0 - crown) * sheenEligible * 0.75);
    return clamp(rough, 0.05, 1.0);
}

float sampleHexHeightLevel(uint texIdx, float2 uv, float mip, bool shuffled)
{
    let tex = sxTextures[NonUniformResourceIndex(texIdx - 1u)];
    let samp = sxSamplers[RepeatSampler];
    if (!shuffled) return tex.SampleLevel(samp, uv, mip).r;
    float2 skewed = float2(uv.x - uv.y * 0.57735027, uv.y * 1.15470054);
    float2 cell = floor(skewed);
    float2 f = frac(skewed);
    float2 v1, v2, v3;
    float w1, w2, w3;
    if (f.x + f.y < 1.0)
    {
        v1 = cell; v2 = cell + float2(1.0, 0.0); v3 = cell + float2(0.0, 1.0);
        w1 = 1.0 - f.x - f.y; w2 = f.x; w3 = f.y;
    }
    else
    {
        v1 = cell + float2(1.0, 1.0); v2 = cell + float2(1.0, 0.0); v3 = cell + float2(0.0, 1.0);
        w1 = f.x + f.y - 1.0; w2 = 1.0 - f.y; w3 = 1.0 - f.x;
    }
    float3 w = max(float3(w1, w2, w3), 1e-4);
    w *= w; w *= w;
    w /= (w.x + w.y + w.z);
    float h = 0.0;
    float wSum = 0.0;
    if (w.x > 0.005) { h += tex.SampleLevel(samp, uv + hash22(v1), mip).r * w.x; wSum += w.x; }
    if (w.y > 0.005) { h += tex.SampleLevel(samp, uv + hash22(v2), mip).r * w.y; wSum += w.y; }
    if (w.z > 0.005) { h += tex.SampleLevel(samp, uv + hash22(v3), mip).r * w.z; wSum += w.z; }
    return h / max(wSum, 1e-4);
}

// Parallax offset (in world XZ) for textured ground where vertex relief is off or has faded out, plus micro sun self-shadowing.
public float3 texturedGroundRelief(
    uint heightTexIdx, float3 worldPos, float3 dpdx, float3 dpdy, float3 N,
    float invTile, bool shuffled, float depthMetres, float3 viewDir, float3 sunL, float distance,
    bool hasGeoRelief, out float sunVis)
{
    sunVis = 1.0;
    if (heightTexIdx == NoTexture || depthMetres <= 0.001 || abs(N.y) < 0.70 || distance >= 32.0)
        return worldPos;

    float2 uv = worldPos.xz * invTile;
    float2 dx = dpdx.xz * invTile;
    float2 dy = dpdy.xz * invTile;
    uint w, h;
    sxTextures[NonUniformResourceIndex(heightTexIdx - 1u)].GetDimensions(w, h);
    float mip = max(0.5 * log2(max(max(dot(dx, dx), dot(dy, dy)), 1e-12) * float(w) * float(h)), 0.0);

    // Hand off seamlessly from geometric terrain tessellation (which fades out over 13..20 m) to POM up to 32 m.
    float pomFade = (hasGeoRelief ? smoothstep(11.0, 19.0, distance) : 1.0) * (1.0 - smoothstep(22.0, 32.0, distance));
    float vz = dot(viewDir, N);
    float3 shiftedPos = worldPos;
    if (pomFade > 0.01 && vz > 0.12)
    {
        float relief = depthMetres * pomFade * invTile;
        float2 across = viewDir.xz / max(vz, 0.25) * relief;
        const float stride = 1.0 / 6.0;
        float2 top = uv + across * 0.5;
        float below = 0.0;
        while (below < 1.0 && sampleHexHeightLevel(heightTexIdx, top - across * below, mip, shuffled) < 1.0 - below)
            below += stride;
        float above = max(below - stride, 0.0);
        for (int s = 0; s < 3; s++)
        {
            float mid = 0.5 * (above + below);
            if (sampleHexHeightLevel(heightTexIdx, top - across * mid, mip, shuffled) < 1.0 - mid) above = mid;
            else below = mid;
        }
        float2 newUv = top - across * below;
        shiftedPos.xz += (newUv - uv) / invTile;
        uv = newUv;
    }

    float shadowFade = 1.0 - smoothstep(18.0, 26.0, distance);
    float sunZ = dot(sunL, N);
    if (shadowFade > 0.01 && sunZ > 0.03)
    {
        float startH = sampleHexHeightLevel(heightTexIdx, uv, mip, shuffled);
        float2 toSunUv = sunL.xz * invTile;
        float rise = sunZ / max(depthMetres, 1e-4);
        float shade = 0.0;
        for (int k = 1; k <= 4; k++)
        {
            float reach = 0.004 * exp2(float(k) * 0.85);
            float blocked = sampleHexHeightLevel(heightTexIdx, uv + toSunUv * reach, mip, shuffled) - startH - rise * reach;
            shade = max(shade, saturate(blocked * depthMetres / (0.14 * reach + 0.0018)));
        }
        sunVis = 1.0 - 0.70 * shade * shadowFade;
    }
    return shiftedPos;
}

// The ground's normal and roughness with the maps of its textured materials.
public float4 paintedNormalRoughness(StructuredBuffer<SurfaceMaterialGpu> materials, GroundPaint paint, float3 position, float3 dx, float3 dy, float3 normal)
{
    float all = paint.Weights[0] + paint.Weights[1] + paint.Weights[2];
    if (paint.Total <= 0.0005 || all <= 0.0005) return float4(normal, 0.90);
    TexturedGroundMacro macro = texturedGroundMacro(position.xz);
    float3 normSum = 0.0;
    float roughSum = 0.0;
    float weights = 0.0;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float w = paint.Weights[k] / all;
        if (w <= 0.02) continue;
        w *= w; // as the forward pass weighs them
        SurfaceMaterialGpu m = materials[paint.Ids[k]];
        float mRough = m.LowColorRoughness.w;
        float3 mNorm = normal;
        if (m.Variant == VariantTextured)
        {
            float invTile = 1.0 / max(m.TileMeters, 0.1);
            bool shuffled = m.WarpStrength > 0.0;
            float mAo = 1.0;
            if (m.OrmTexIdx != NoTexture)
            {
                float4 orm = sampleTriplanarHex(m.OrmTexIdx, position, dx, dy, normal, invTile, shuffled);
                mAo = orm.r;
                mRough = clamp(mRough * orm.g, 0.05, 1.0);
            }
            bool hasHeight = m.HeightTexIdx != NoTexture;
            float mHeight = hasHeight
                ? sampleTriplanarHex(m.HeightTexIdx, position, dx, dy, normal, invTile, shuffled).r
                : 0.5;
            if (hasHeight)
                w *= exp(4.5 * clamp(mHeight - 0.5, -0.5, 0.5));
            mRough = texturedGroundRoughness(mRough, mAo, mHeight, hasHeight, macro.Damp);
            if (m.NormalTexIdx != NoTexture)
                mNorm = sampleTriplanarNormal(m.NormalTexIdx, position, dx, dy, normal, invTile, shuffled, clamp(m.NormalIntensity * 24.0, 0.0, 2.0));
        }
        weights += w;
        normSum += w * mNorm;
        roughSum += w * mRough;
    }
    float invW = 1.0 / max(weights, 1e-4);
    float3 n = normalize(lerp(normal, normSum * invW, paint.Total));
    float r = lerp(0.90, roughSum * invW, paint.Total);
    return float4(n, r);
}

// The ground's normal and roughness for the passes before its shading.
public float4 groundNormalRoughness(StructuredBuffer<SurfaceMaterialGpu> materials, float3 position, float3 normal, uint level, float morph,
    float3 dx, float3 dy, float season, float snowLine, bool hasGroundEdits = true)
{
    float3 n = normal;
    float rough = 0.90;
    // The final gather lights the ground by this, as far as it reaches.
    if (hasGroundEdits && length(position - Frame.CameraPosNear.xyz) < Frame.RtFgFadeEnd)
    {
        float4 nr = paintedNormalRoughness(materials, paintAt(position, level, morph), position, dx, dy, n);
        n = nr.xyz;
        rough = nr.w;
    }
    float snowCover = seasonGroundSnowCover(season, position.y, normal.y, 0.0, 0.5, snowLine);
    n = normalize(lerp(n, normal, 0.75 * snowCover));
    return float4(n, lerp(rough, 0.65, snowCover));
}

// How the ground's relief is drawn (GpuTerrain.AddReliefTiles): the depth of the deepest, and the camera's height over the ground.
public struct ReliefView
{
    public float Depth;
    public float Height;
};

// Tiles of half a metre a quad and finer take over within ReliefReach metres, one step finer each time. Before the camera is
// as far away as that, their vertices have moved onto those of the step before. GpuTerrain has the same distances.
static const float ReliefReach[6] = { 0.0, 40.0, 20.0, 11.0, 6.0, 3.2 };
static const float ReliefMorphStart[6] = { 0.0, 32.0, 16.0, 8.5, 4.6, 2.4 };
static const float ReliefFadeStart = 13.0;
static const float ReliefFadeEnd = 20.0;

float reliefDistance(float2 xz, ReliefView view) { return length(float3(xz - Frame.CameraPosNear.xz, view.Height)); }

// How far the painted materials lie below the ground here. The tops of their stones are level with it.
float reliefDrop(StructuredBuffer<SurfaceMaterialGpu> materials, float3 position, float3 normal, float morph, float distance)
{
    float fade = 1.0 - smoothstep(ReliefFadeStart, ReliefFadeEnd, distance);
    if (fade <= 0.0) return 0.0;
    GroundPaint paint = paintAt(position, 0u, morph);
    float all = paint.Weights[0] + paint.Weights[1] + paint.Weights[2];
    if (paint.Total <= 0.0005 || all <= 0.0005) return 0.0;
    // No finer than the tiles show it.
    float footprint = max(distance * 0.007, 0.0156);
    float drop = 0.0;
    float weights = 0.0;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float w = paint.Weights[k] / all;
        if (w <= 0.02) continue;
        w *= w;
        weights += w;
        SurfaceMaterialGpu m = materials[paint.Ids[k]];
        if (m.Variant != VariantTextured || m.HeightTexIdx == NoTexture) continue;
        drop += w * m.DisplacementHeight * (1.0 - sampleTriplanarHex(m.HeightTexIdx, position, float3(footprint, 0.0, 0.0), float3(0.0, 0.0, footprint),
            normal, 1.0 / max(m.TileMeters, 0.1), m.WarpStrength > 0.0).r);
    }
    return fade * paint.Total * normal.y * drop / max(weights, 1e-4);
}

public struct GroundVertex
{
    public float3 Position;
    public float3 Normal;
    public float Morph;
};

public float3 groundVertexNormal(Sampler2DArray heights, float2 xz, uint level, float morph)
{
    float3 n = sampleClipmapNormal(heights, xz, level);
    if (morph > 0.001 && level < ClipmapLevels - 1u)
        n = normalize(lerp(n, sampleClipmapNormal(heights, xz, level + 1u), morph));
    return n;
}

// A vertex of a terrain tile. Those of tiles finer than the ground's own grid show the relief of what's painted there.
public GroundVertex groundVertex(Sampler2DArray heights, StructuredBuffer<SurfaceMaterialGpu> materials, float2 corner, uint2 local, float step,
    uint level, float2 ringOrigin, float halfExtent, bool clamped, float4 bounds, ReliefView view, bool needNormal = true)
{
    float2 xz = corner + float2(local) * step;
    int2 cell = int2(round(corner / step)) + int2(local);
    if (step < 1.0)
    {
        uint finer = uint(round(-log2(step)));
        float slide = saturate((reliefDistance(xz, view) - ReliefMorphStart[finer]) / (ReliefReach[finer] - ReliefMorphStart[finer]));
        xz -= float2(cell & 1) * (step * slide);
    }
    if (clamped) xz = clamp(xz, bounds.xy, bounds.zw);

    GroundVertex v;
    v.Morph = terrainRingMorph(xz, ringOrigin, halfExtent, level);
    v.Normal = (needNormal || step < 1.0) ? groundVertexNormal(heights, xz, level, v.Morph) : float3(0.0, 1.0, 0.0);
    precise float h;
    if (step < 1.0)
    {
        h = sampleTerrainMeshHeight(heights, xz, ringOrigin, level);
        h -= reliefDrop(materials, float3(xz.x, h, xz.y), v.Normal, v.Morph, reliefDistance(xz, view));
    }
    else
    {
        h = terrainVertexHeight(heights, xz, cell, step, level, v.Morph);
    }
    v.Position = float3(xz.x, h, xz.y);
    return v;
}

// A vertex of the ground for SimpleShading, which GpuTerrain keeps from one frame to the next.
public struct BakedGroundVertex
{
    public float3 Position;
    public uint Normal;
    public uint Soft, Dirt, Stone; // see SimpleGroundColors
    public uint Rest;              // snow, occlusion, textured and morph
};

// Which run of 81 baked vertices a tile has, plus 1; 0 for none.
public uint bakedTile(float4 ringOriginExtent) { return uint(ringOriginExtent.w + 0.5); }

public uint packGroundColor(float3 color)
{
    uint3 c = uint3(sqrt(saturate(color)) * float3(2047.0, 2047.0, 1023.0) + 0.5);
    return c.x | c.y << 11u | c.z << 22u;
}

public float3 unpackGroundColor(uint packed)
{
    float3 c = float3(uint3(packed, packed >> 11u, packed >> 22u) & uint3(2047u, 2047u, 1023u)) / float3(2047.0, 2047.0, 1023.0);
    return c * c;
}
