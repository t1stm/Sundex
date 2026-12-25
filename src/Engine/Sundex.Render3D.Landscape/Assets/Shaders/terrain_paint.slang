// The materials painted on the ground, for the passes that draw the terrain for the camera.
module terrain_paint;

import sundex_bindless;
import r3d_common;
import world_terrain;
import level_data;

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
    float3 w = pow(max(float3(w1, w2, w3), 1e-4), 4.0);
    w /= (w.x + w.y + w.z);
    float2 o1 = hash22(v1);
    float2 o2 = hash22(v2);
    float2 o3 = hash22(v3);
    let tex = sxTextures[NonUniformResourceIndex(texIdx - 1u)];
    let samp = sxSamplers[RepeatSampler];
    return tex.SampleGrad(samp, uv + o1, dx, dy) * w.x
         + tex.SampleGrad(samp, uv + o2, dx, dy) * w.y
         + tex.SampleGrad(samp, uv + o3, dx, dy) * w.z;
}

public float4 sampleTriplanarHex(uint texIdx, float3 worldPos, float3 dpdx, float3 dpdy, float3 N, float invTile, bool shuffled)
{
    float3 an = abs(N);
    if (an.y > 0.92)
        return sampleHexTiled(texIdx, worldPos.xz * invTile, dpdx.xz * invTile, dpdy.xz * invTile, shuffled);

    float3 w = pow(an, 4.0);
    w /= max(w.x + w.y + w.z, 1e-4);
    float4 c = float4(0.0);
    if (w.x > 0.01) c += sampleHexTiled(texIdx, worldPos.zy * invTile, dpdx.zy * invTile, dpdy.zy * invTile, shuffled) * w.x;
    if (w.y > 0.01) c += sampleHexTiled(texIdx, worldPos.xz * invTile, dpdx.xz * invTile, dpdy.xz * invTile, shuffled) * w.y;
    if (w.z > 0.01) c += sampleHexTiled(texIdx, worldPos.xy * invTile, dpdx.xy * invTile, dpdy.xy * invTile, shuffled) * w.z;
    return c;
}

// Green points up the image, against v.
public float3 sampleTriplanarNormal(uint texIdx, float3 worldPos, float3 dpdx, float3 dpdy, float3 N, float invTile, bool shuffled, float strength)
{
    float3 an = abs(N);
    float3 w = pow(an, 4.0);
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

// The ground's normal with the normal maps of its textured materials.
public float3 paintedNormal(StructuredBuffer<SurfaceMaterialGpu> materials, GroundPaint paint, float3 position, float3 dx, float3 dy, float3 normal)
{
    float all = paint.Weights[0] + paint.Weights[1] + paint.Weights[2];
    if (paint.Total <= 0.0005 || all <= 0.0005) return normal;
    float3 sum = 0.0;
    float weights = 0.0;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float w = paint.Weights[k] / all;
        if (w <= 0.02) continue;
        w *= w; // as the forward pass weighs them
        weights += w;
        SurfaceMaterialGpu m = materials[paint.Ids[k]];
        sum += w * (m.Variant == VariantTextured && m.NormalTexIdx != NoTexture
            ? sampleTriplanarNormal(m.NormalTexIdx, position, dx, dy, normal, 1.0 / max(m.TileMeters, 0.1), m.WarpStrength > 0.0, clamp(m.NormalIntensity * 24.0, 0.0, 2.0))
            : normal);
    }
    return normalize(lerp(normal, sum / max(weights, 1e-4), paint.Total));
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

// A vertex of a terrain tile. Those of tiles finer than the ground's own grid show the relief of what's painted there.
public GroundVertex groundVertex(Sampler2DArray heights, StructuredBuffer<SurfaceMaterialGpu> materials, float2 corner, uint2 local, float step,
    uint level, float2 ringOrigin, float halfExtent, bool clamped, float4 bounds, ReliefView view)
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
    v.Normal = sampleClipmapNormal(heights, xz, level);
    if (v.Morph > 0.001 && level < ClipmapLevels - 1u)
        v.Normal = normalize(lerp(v.Normal, sampleClipmapNormal(heights, xz, level + 1u), v.Morph));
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
