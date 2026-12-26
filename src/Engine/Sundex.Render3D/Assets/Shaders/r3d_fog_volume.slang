// How to read the fog volume (volumetric_fog). It has no bindings, for shaders with their own like sky.
module r3d_fog_volume;

import sundex_bindless;
__exported import r3d_fog_slices;

// The volume's slices lie side by side in one 2D texture, so every lit shader can read it without a binding of its own.
public static const uint FogTilesPerRow = 8u;

// Light scattered to the camera up to a view depth, and how much of the light from behind that passes. fogTexture is the
// volume's bindless index plus one, or 0.
public float4 LoadFog(uint fogTexture, float2 uv, float viewDepth)
{
    if (fogTexture == 0u || viewDepth <= 0.0) return float4(0.0, 0.0, 0.0, 1.0);
    // Turnip asks for the size before it tests for 0 above, so the index must be valid without a volume too.
    uint index = max(fogTexture, 1u) - 1u;
    float2 atlas;
    sxTextures[NonUniformResourceIndex(index)].GetDimensions(atlas.x, atlas.y);
    float2 tile = atlas / float(FogTilesPerRow);
    float2 inTile = clamp(uv * tile, 0.5, tile - 0.5);
    // A texel holds the fog up to where its slice ends.
    float slice = min(FogSliceOf(viewDepth), float(FogSlices));
    float texel = max(slice - 1.0, 0.0);
    uint near = uint(texel);
    uint far = min(near + 1u, FogSlices - 1u);
    float4 a = sxTextures[NonUniformResourceIndex(index)].SampleLevel(sxSamplers[0u],
        (float2(near % FogTilesPerRow, near / FogTilesPerRow) * tile + inTile) / atlas, 0.0);
    float4 b = sxTextures[NonUniformResourceIndex(index)].SampleLevel(sxSamplers[0u],
        (float2(far % FogTilesPerRow, far / FogTilesPerRow) * tile + inTile) / atlas, 0.0);
    return lerp(float4(0.0, 0.0, 0.0, 1.0), lerp(a, b, frac(texel)), saturate(slice));
}
