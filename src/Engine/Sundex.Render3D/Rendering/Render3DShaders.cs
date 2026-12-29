using System.Reflection;
using Sundex.Core;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Render3D;

/// <summary>The renderer's shaders, compiled to bundles at build time and embedded in the assembly.</summary>
internal sealed class Render3DShaders : IDisposable
{
    private readonly List<Shader> _loaded = [];

    public Shader Depth { get; }
    public Shader DepthMesh { get; }
    public Shader DepthOpaque { get; }
    public Shader DepthOpaqueMesh { get; }
    public Shader DepthNormal { get; }
    public Shader DepthNormalMesh { get; }
    public Shader Forward { get; }
    public Shader ForwardMesh { get; }
    public Shader VisVertex { get; }
    public Shader VisMesh { get; }
    public Shader VisClassify { get; }
    public Shader VisBuildArgs { get; }
    public Shader VisCompact { get; }
    public Shader VisShadeGltf { get; }
    public Shader VisClassifyMsaa { get; }
    public Shader VisCompactMsaa { get; }
    public Shader VisShadeGltfMsaa { get; }
    public Shader VisComposite { get; }
    public Shader VisCompositeEdges { get; }
    public Shader VisVelocity { get; }
    public Shader VisEmitGltf { get; }
    public Shader VisEmitCustom { get; }
    public Shader VisEmitGltfMsaa { get; }
    public Shader VisEmitCustomMsaa { get; }
    public Shader Transparent { get; }
    public Shader TransparentRt { get; }
    public Shader Sky { get; }
    public Shader SkyLut { get; }
    public Shader Clouds { get; }
    public Shader Stars { get; }
    public Shader ExposureHistogram { get; }
    public Shader Cull { get; }
    public Shader CullFinalize { get; }
    public Shader HiZDepth { get; }
    public Shader HiZReduce { get; }
    public Shader ShadowTiles { get; }
    public Shader ShadowTilesWiden { get; }
    public Shader ContactShadows { get; }
    public Shader GtaoPrefilter { get; }
    public Shader GtaoMain { get; }
    public Shader GtaoDenoise { get; }
    public Shader ScreenDepth { get; }
    public Shader Ssgi { get; }
    public Shader SceneColorHistory { get; }
    public Shader SsrDepth { get; }
    public Shader Ssr { get; }
    public Shader SkyEnv { get; }
    public Shader VolumetricFog { get; }
    public Shader DepthCopy { get; }
    public Shader MsaaResolve { get; }
    public Shader Cluster { get; }
    public Shader ClusterDepthBounds { get; }
    public Shader TransparentSort { get; }
    public Shader Skinning { get; }
    public Shader ParticleSim { get; }
    public Shader ParticleDraw { get; }
    public Shader BloomPrefilter { get; }
    public Shader Kawase { get; }
    public Shader Tonemap { get; }
    public Shader RtDebug { get; }
    public Shader RtPathTracer { get; }
    public Shader RtCacheSparseUpdate { get; }
    public Shader RtCacheResolve { get; }
    public Shader RtFinalGather { get; }
    public Shader RtRestirGi { get; }
    public Shader RtPtRestir { get; }
    public Shader RtLightShadows { get; }
    public Shader RtSoftLightShadows { get; }
    public Shader RtFogLamps { get; }
    public Shader RtFogSky { get; }
    public Shader RtReflections { get; }
    public Shader PathGather { get; }
    public Shader RtGlossy { get; }
    public Shader RtGlossyTemporal { get; }
    public Shader RtGlossyResolve { get; }
    public Shader LightShadowMap { get; }
    public Shader LightShadows { get; }
    public Shader ShadingError { get; }
    public Shader ShadingRate { get; }
    public Shader RtDenoiseTemporal { get; }
    public Shader RtDenoiseAtrous { get; }
    public Shader RtDenoiseStabilize { get; }
    public Shader RtBilateralUpsample { get; }
    public Shader UpscaleInputs { get; }
    public Shader ProbeCaptureCopy { get; }
    public Shader ProbePrefilter { get; }

    /// <param name="taskShaders">Whether meshlets are culled in a task stage; otherwise the mesh stage does it.</param>
    public Render3DShaders(bool taskShaders = true)
    {
        var noTask = taskShaders ? "" : "_notask";
        Depth = Load("depth");
        DepthMesh = Load("depth_mesh" + noTask);
        DepthOpaque = Load("depth_opaque");
        DepthOpaqueMesh = Load("depth_opaque_mesh" + noTask);
        DepthNormal = Load("depth_normal");
        DepthNormalMesh = Load("depth_normal_mesh" + noTask);
        Forward = Load("forward");
        ForwardMesh = Load("forward_mesh" + noTask);
        VisVertex = Load("vis_vertex");
        VisMesh = Load("vis_mesh" + noTask);
        VisClassify = Load("vis_classify");
        VisBuildArgs = Load("vis_build_args");
        VisCompact = Load("vis_compact");
        VisShadeGltf = Load("vis_shade_gltf");
        VisClassifyMsaa = Load("vis_classify_msaa");
        VisCompactMsaa = Load("vis_compact_msaa");
        VisShadeGltfMsaa = Load("vis_shade_gltf_msaa");
        VisComposite = Load("vis_composite");
        VisCompositeEdges = Load("vis_composite_edges");
        VisVelocity = Load("vis_velocity");
        VisEmitGltf = Load("vis_emit_gltf");
        VisEmitCustom = Load("vis_emit_custom");
        VisEmitGltfMsaa = Load("vis_emit_gltf_msaa");
        VisEmitCustomMsaa = Load("vis_emit_custom_msaa");
        Transparent = Load("transparent");
        TransparentRt = Load("transparent_rt");
        Sky = Load("sky");
        SkyLut = Load("sky_lut");
        Clouds = Load("clouds");
        Stars = Load("stars");
        ExposureHistogram = Load("exposure_histogram");
        Cull = Load("cull");
        CullFinalize = Load("cull_finalize");
        HiZDepth = Load("hiz_depth");
        HiZReduce = Load("hiz_reduce");
        ShadowTiles = Load("shadow_tiles");
        ShadowTilesWiden = Load("shadow_tiles_widen");
        ContactShadows = Load("contact_shadows");
        GtaoPrefilter = Load("gtao_prefilter");
        GtaoMain = Load("gtao_main");
        GtaoDenoise = Load("gtao_denoise");
        ScreenDepth = Load("screen_depth");
        Ssgi = Load("ssgi");
        SceneColorHistory = Load("scene_color_history");
        SsrDepth = Load("ssr_depth");
        Ssr = Load("ssr");
        SkyEnv = Load("sky_env");
        VolumetricFog = Load("volumetric_fog");
        DepthCopy = Load("depth_copy");
        MsaaResolve = Load("msaa_resolve");
        Cluster = Load("cluster");
        ClusterDepthBounds = Load("cluster_depth_bounds");
        TransparentSort = Load("transparent_sort");
        Skinning = Load("skinning");
        ParticleSim = Load("particle_sim");
        ParticleDraw = Load("particle_draw");
        BloomPrefilter = Load("bloom_prefilter");
        Tonemap = Load("tonemap");
        RtDebug = Load("r3d_rt_debug");
        RtPathTracer = Load("r3d_rt_pathtracer");
        RtCacheSparseUpdate = Load("r3d_rt_cache_sparse_update");
        RtCacheResolve = Load("r3d_rt_cache_resolve");
        RtFinalGather = Load("r3d_rt_final_gather");
        RtRestirGi = Load("r3d_rt_restir_gi");
        RtPtRestir = Load("r3d_rt_pt_restir");
        RtLightShadows = Load("r3d_rt_light_shadows");
        RtSoftLightShadows = Load("r3d_rt_soft_light_shadows");
        RtFogLamps = Load("r3d_rt_fog_lamps");
        RtFogSky = Load("r3d_rt_fog_sky");
        RtReflections = Load("r3d_rt_reflections");
        PathGather = Load("path_gather");
        RtGlossy = Load("r3d_rt_glossy");
        RtGlossyTemporal = Load("r3d_rt_glossy_temporal");
        RtGlossyResolve = Load("r3d_rt_glossy_resolve");
        LightShadowMap = Load("light_shadow_map");
        LightShadows = Load("light_shadows");
        ShadingError = Load("shading_error");
        ShadingRate = Load("shading_rate");
        RtDenoiseTemporal = Load("r3d_rt_denoise_temporal");
        RtDenoiseAtrous = Load("r3d_rt_denoise_atrous");
        RtDenoiseStabilize = Load("r3d_rt_denoise_stabilize");
        RtBilateralUpsample = Load("r3d_rt_bilateral_upsample");
        UpscaleInputs = Load("upscale_inputs");
        ProbeCaptureCopy = Load("probe_capture_copy");
        ProbePrefilter = Load("probe_prefilter");
        // The 2D path's dual Kawase pass, from Sundex.Core.
        Kawase = Load(typeof(Renderable).Assembly, "Sundex.Core.Assets.Shaders.Blur.kawase.snx.shader", "kawase");
    }

    /// <summary>Loads one of this assembly's shader bundles by file name.</summary>
    public static Shader LoadOwned(string name) =>
        LoadBundle(typeof(Render3DShaders).Assembly, $"Sundex.Render3D.Assets.Shaders.{name}.snx.shader", name);

    private Shader Load(string name) => Track(LoadOwned(name));
    private Shader Load(Assembly assembly, string resource, string name) => Track(LoadBundle(assembly, resource, name));

    private Shader Track(Shader shader)
    {
        _loaded.Add(shader);
        return shader;
    }

    private static Shader LoadBundle(Assembly assembly, string resource, string name)
    {
        using var stream = assembly.GetManifestResourceStream(resource)
                           ?? throw new InvalidOperationException($"Shader bundle '{resource}' isn't embedded in {assembly.GetName().Name}.");
        return new Shader(null, name, ShaderBundle.Read(stream));
    }

    public void Dispose()
    {
        foreach (var shader in _loaded) shader.Dispose();
    }
}
