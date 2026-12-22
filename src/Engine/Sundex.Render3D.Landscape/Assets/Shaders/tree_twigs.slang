module tree_twigs;

import tree_common;

public static const uint TwigAtlasSize = 1024u;
public static const uint2 TwigTileSize = uint2(256u, 512u);
public static const float TwigAlphaFloor = 0.04;
static const float TwigMinifiedCoverageBoost = 0.20;
static const float TwigMaxAnisotropy = 16.0;

public struct TwigSampleGrad
{
    public float2 AtlasUv;
    public float2 Ddx;
    public float2 Ddy;
    public float Lod;
};

public float2 TwigCorner(uint vertex)
{
    return float2(vertex == 0u || vertex == 3u ? 0.0 : 1.0, vertex >= 2u ? 1.0 : 0.0);
}

public float3 TwigPosition(
    LeafRecord card,
    float3 dir,
    float3 side,
    float3 faceN,
    float2 uv,
    float3 sway,
    float4 windAxisAmp,
    float4 windPhaseTime,
    float cardScale = 1.0)
{
    float2 size = UnpackSize(card.PackedSize) * cardScale;
    float3 pos = card.Pos + sway + dir * (uv.y * size.x) + side * ((uv.x - 0.5) * size.y);

    // Subtle tip flutter anchored at uv.y == 0 so the twig base remains locked to its parent branch.
    float flutterAmp = windAxisAmp.w;
    if (flutterAmp > 1e-5 && uv.y > 0.0)
    {
        float phase = float(LeafVariation(card.Meta)) * 0.47 + dot(card.Pos.xz, float2(0.73, 0.59));
        float flutter = sin(windPhaseTime.y + phase) * flutterAmp * uv.y * min(size.x, 1.5);
        pos += faceN * flutter;
    }
    return pos;
}

public TwigSampleGrad TwigAtlasGrad(float2 uv, uint meta)
{
    uint variant = min(LeafSpecies(meta), 2u) * 2u + (LeafVariation(meta) & 1u);
    uint2 tile = uint2(variant & 3u, variant >> 2u);
    float2 tileSize = float2(TwigTileSize);
    float invAtlas = 1.0 / float(TwigAtlasSize);

    float2 dx = ddx(uv) * tileSize;
    float2 dy = ddy(uv) * tileSize;

    // Exact singular values of the 2x2 UV Jacobian keep oblique/rotated cards crisp along
    // their long axis instead of collapsing to the foreshortened narrow axis.
    float a = dot(dx, dx);
    float b = dot(dy, dy);
    float c = dot(dx, dy);
    float disc = sqrt(max((a - b) * (a - b) + 4.0 * c * c, 0.0));
    float pMax = sqrt(0.5 * (a + b + disc));
    float pMin = sqrt(max(0.5 * (a + b - disc), 0.0));
    float anisoFootprint = max(pMin, pMax * (1.0 / TwigMaxAnisotropy));

    // At mip 8 each 256x512 tile is 1x2 texels; cap before mip 9 where tiles merge.
    float lod = clamp(log2(max(anisoFootprint, 1.0)), 0.0, 8.0);
    float lodScale = anisoFootprint > 256.0 ? (256.0 / anisoFootprint) : 1.0;
    dx *= lodScale;
    dy *= lodScale;

    // Smooth inset avoids ceil(lod) snapping while keeping trilinear taps inside the tile.
    float inset = 0.5 * exp2(lod);
    float2 texel = clamp(uv * tileSize, float2(inset), tileSize - inset);

    // Clamp anisotropic filter half-span to the available distance to tile edges so
    // taps along the major axis never bleed into adjacent species tiles.
    float2 room = max(min(texel, tileSize - texel), float2(inset));
    float2 halfSpan = 0.5 * float2(length(float2(dx.x, dy.x)), length(float2(dx.y, dy.y)));
    float2 clampScale = min(float2(1.0), room / max(halfSpan, float2(1e-5)));
    dx *= clampScale;
    dy *= clampScale;

    TwigSampleGrad g;
    g.AtlasUv = (float2(tile * TwigTileSize) + texel) * invAtlas;
    g.Ddx = dx * invAtlas;
    g.Ddy = dy * invAtlas;
    g.Lod = lod;
    return g;
}

public float3 TwigAtlasShadowLocation(float2 uv, uint meta)
{
    uint variant = min(LeafSpecies(meta), 2u) * 2u + (LeafVariation(meta) & 1u);
    uint2 tile = uint2(variant & 3u, variant >> 2u);
    float2 tileSize = float2(TwigTileSize);
    float2 footprint = fwidth(uv) * tileSize;
    float lod = clamp(log2(max(max(footprint.x, footprint.y), 1.0)), 0.0, 8.0);
    float inset = 0.5 * exp2(lod);
    float2 texel = clamp(uv * tileSize, float2(inset), tileSize - inset);
    return float3((float2(tile * TwigTileSize) + texel) / float(TwigAtlasSize), lod);
}

public float TwigEdgeFade(float3 worldPos, float3 faceNormal, float3 cameraPos)
{
    float3 toCamera = cameraPos - worldPos;
    float invDist = rsqrt(max(dot(toCamera, toCamera), 1e-10));
    float ndv = abs(dot(faceNormal, toCamera * invDist));
    return smoothstep(0.06, 0.24, ndv);
}

public uint TwigSampleMask(float alpha, float lod, float edgeFade, float2 position, uint samples, uint meta)
{
    if (alpha < TwigAlphaFloor || edgeFade <= 0.0) return 0u;
    alpha = saturate(alpha * (1.0 + TwigMinifiedCoverageBoost * smoothstep(2.0, 6.0, lod))) * edgeFade;
    // Ordered rounding keeps the filtered coverage in aggregate, even when it is below one sample.
    return OrderedTreeSamples(alpha, position, samples, LeafVariation(meta));
}

public uint TwigCoverage(float alpha, float lod, float edgeFade, float weight, float2 position, uint samples, uint meta)
{
    uint coverage = TwigSampleMask(alpha, lod, edgeFade, position, samples, meta);
    coverage &= OrderedTreeSamples(weight, position, samples);
    return coverage;
}
