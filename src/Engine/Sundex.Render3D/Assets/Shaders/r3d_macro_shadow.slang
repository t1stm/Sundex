module r3d_macro_shadow;

import sundex_bindless;

public float MacroShadowCoverage(float3 worldPos, float2 origin, float4 axes, uint textureIndex, out float2 uv)
{
    float2 delta = worldPos.xz - origin;
    uv = float2(dot(delta, axes.xy), dot(delta, axes.zw));
    if (textureIndex == 0u) return 0.0;
    float2 edge = min(uv, 1.0 - uv);
    return smoothstep(0.0, 0.05, min(edge.x, edge.y));
}

public void EvalMacroSunShadow(float3 worldPos, float2 origin, float4 axes, uint textureIndex,
    out float terrainVis, out float macroVis)
{
    terrainVis = 1.0;
    macroVis = 1.0;
    float2 uv;
    float coverage = MacroShadowCoverage(worldPos, origin, axes, textureIndex, uv);
    if (coverage <= 0.0) return;

    float4 env = sxTextures[NonUniformResourceIndex(textureIndex - 1u)].SampleLevel(sxSamplers[0u], uv, 0.0);
    float terrain = smoothstep(-env.g, env.g, worldPos.y - env.r);
    float canopyPenumbra = max(env.g * 1.5, 1.5);
    float canopy = smoothstep(-canopyPenumbra, canopyPenumbra, worldPos.y - env.b);
    terrainVis = lerp(1.0, terrain, coverage);
    macroVis = lerp(1.0, terrain * lerp(1.0 - env.a, 1.0, canopy), coverage);
}
