// Shared binding-free GPU scene layouts imported by both raster (r3d_common) and ray-tracing (r3d_rt_hit) shaders
// so both sides stay binary-identical to ReferenceRenderer3D.FrameData and MaterialTable.MaterialRecord.
module r3d_types;

__exported import r3d_shadow_receivers;

public struct FrameData
{
    public float4x4 PrevViewProj;
    public float4x4 ViewMatrix;
    public float4x4 CascadeVP[4];
    public float4 CascadeBias;
    public float4 CameraPosNear;      // xyz, near plane
    public float4 SunDirIntensity;    // direction light travels, intensity
    public float4 SunColor;           // rgb, w = scale on the haze glow around the key light
    public float4 AmbientSky;         // rgb, intensity
    public float4 AmbientGround;      // rgb, w = surface weathering strength multiplier
    public float4 ScreenProj;         // width, height, P00, P11
    public float4 Cluster;            // far, 1 / log(far / near), tangent of the sun's angular radius for its shadows' penumbras or 0, bindless index plus one of the fog volume (volumetric_fog) or 0
    public uint4 Counts;              // light count, ShadingView, one in this many pixels has light shadows (1 or 2), bindless index plus one of the filtered sky (sky_env) or 0
    public float4 AtmosphereFog;      // x = hazeDensity, y = heightFalloff, z = baseHeight, w = mieStrength
    public float4 CloudShadowInfo;    // xy = windOffsetXZ, z = cloudCoverage, w = cloudShadowStrength
    public float4 HorizonColor;       // rgb = physical horizon in-scatter color, w = cloudAltitude
    public float4 ZenithColor;        // rgb = physical zenith color, w = time
    public float4 ValleyHaze;         // density, inverse height scale, base altitude, cool tint
    public uint CustomLightingFeatures;
    public float LastCascadeFadeFraction;
    public float LastCascadePlaneBias; // maximum correction in shadow depth units
    public float CloudShadowContrast;
    public uint64_t RtCacheKeyLoAddr;
    public uint64_t RtCacheKeyHiAddr;
    public uint64_t RtCacheCellAddr;
    public uint RtGiFlags;            // bit 0: world-space radiance cache active, bit 1: per-pixel final gather active, bit 2: and it comes from the screen (ssgi), bit 3: traced reflections come from the screen (ssr)
    public uint RtFrameIndex;
    public uint RtIndirectGiTex;      // bindless index into sxTextures[] for denoised final-gather GI
    public uint RtNormalRoughnessTex; // bindless index into sxTextures[] for resolved world normal + roughness
    public float RtFgFadeStart;       // distance (m) where final gather begins cross-fading into world-space cache
    public float RtFgFadeEnd;         // distance (m) where final gather finishes cross-fading into world-space cache
    public float4 MacroShadowAxes; // right / width, forward / length
    public float2 MacroShadowOrigin;
    public uint MacroShadowTexture; // bindless index plus one
    public uint ShadowTilesTexture; // bindless index plus one: each cascade tile's caster depth range (shadow_tiles)
    // This frame's view-projection without the sub-pixel jitter. Motion vectors use it, so they hold
    // only the scene's motion and an upscaler can remove the jitter itself.
    public float4x4 ViewProjNoJitter;
    // Where the culled shadow cascades hold every caster (r3d_shadow_receivers).
    public ShadowReceivers Receivers;
    public uint ContactShadowTexture; // bindless index plus one: the sun's screen-space contact shadows (contact_shadows)
    public uint AmbientOcclusionTexture; // bindless index plus one: screen-space ambient occlusion (gtao_denoise)
    public float AmbientOcclusionReach;  // meters of view depth a fragment may be from where the AO was computed
    public float RtLightSourceRadius;    // meters around a point or spot light where geometry does not block its rays
    public uint64_t DecalTableAddr;
    public uint64_t DecalClusterCountsAddr;
    public uint64_t DecalClusterIndicesAddr;
    public uint64_t ProbeTableAddr;
    public uint64_t ProbeClusterCountsAddr;
    public uint64_t ProbeClusterIndicesAddr;
    public uint4 DecalProbeCounts; // x = DecalCount, y = ProbeCount, z = traced reflections' bindless index plus one, w = the same for the bent normals (gtao_denoise)
    public uint64_t LightShadowsAddr; // the point and spot lights' shadow bits per pixel (r3d_rt_light_shadows or light_shadows), or 0
    public float LightShadowFadeStart; // meters from the camera where those shadows start to fade, and where they end
    public float LightShadowFadeEnd;
    public float4 PrevCameraPos; // xyz, last frame's CameraPosNear
    public uint4 SoftLights; // indices of the lights whose traced shadows are softened (r3d_rt_soft_light_shadows), or ~0
    public uint64_t SoftShadowsAddr; // those shadows per pixel, or 0
    public float MipLodBiasScale; // two to the power of the material sampler's level-of-detail bias, which an upscaler lowers
    public uint DominantDepthTexture; // bindless index plus one of the depth of the surface that covers most of each pixel, or 0
};

public struct MaterialRecord
{
    public float4 BaseColorFactor;
    public float4 EmissiveAndRoughness; // xyz = emissive, w = roughness
    public uint BaseColorTex;
    public uint NormalTex;
    public uint MrTex;
    public uint EmissiveTex;
    public float MetallicFactor;
    public float AlphaCutoff;
    public uint AlphaMode;
    public float DitherFade;
    public uint HeightTex;
    public float HeightDepth;
    public uint Pad0;
    public uint Pad1;
};
