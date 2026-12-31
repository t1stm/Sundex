using OpenTK.Windowing.Common;
using Sundex.Reactive;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;

namespace Sundex.Editor;

// The Graphics panel: how the editor draws, kept between sessions and never saved with a level.
public sealed partial class EditorScene
{
    private const VistaFeatures TerrainDetailBits =
        VistaFeatures.MeadowColorMatch | VistaFeatures.MeadowDetail | VistaFeatures.L2Feathering;

    private const VegetationFeatures LeafEffectBits =
        VegetationFeatures.Transmission | VegetationFeatures.CuticleSpecular | VegetationFeatures.EllipsoidCrownNormals;

    private readonly record struct GraphicsQualityPreset(
        int Samples,
        RtGiQuality Gi,
        int ShadowInterval,
        VistaFeatures Vista,
        float Reach,
        float RayRange,
        bool ShadowMapSun,
        int GrassDensity,
        float GrassDistance,
        TreeDetail Trees,
        float Horizon,
        float NearTrees = 475f,
        float SunShadows = 130f,
        bool LeafEffects = true,
        bool Relief = true);

    private static readonly (string Name, GraphicsQualityPreset Value)[] QualityPresets =
    [
        ("Potato", new GraphicsQualityPreset(1, RtGiQuality.Off, 4, VistaFeatures.None, 32f, 180f, true,
            0, 110f, TreeDetail.Lowest, 1000f, 200f, 0f, false, false)),
        ("Low", new GraphicsQualityPreset(1, RtGiQuality.Off, 2, VistaFeatures.All, 32f, 180f, true,
            4, 180f, TreeDetail.Low, 2400f, Relief: false)),
        ("Medium", new GraphicsQualityPreset(2, RtGiQuality.CacheOnly, 2, VistaFeatures.All, 32f, 180f, true,
            8, 220f, TreeDetail.Medium, 3000f)),
        ("High", new GraphicsQualityPreset(4, RtGiQuality.FinalGatherHalfRes, 2, VistaFeatures.All, 32f, 180f, true,
            16, GpuGrass.MaxLod2Cutoff, TreeDetail.High, 3820f)),
        ("Ultra", new GraphicsQualityPreset(4, RtGiQuality.FinalGatherFullRes, 1, VistaFeatures.All, 64f, 360f, false,
            16, GpuGrass.MaxLod2Cutoff, TreeDetail.Ultra, 3820f))
    ];

    // What the user picked, by option id. Options that were never touched keep the renderer's own defaults.
    private Dictionary<string, string> _graphicsPicks = [];
    private IDisposable? _sliderApply;

    private void SetUpGraphics()
    {
        var world = _runtime.World;
        var upscalers = new List<(string, Upscaler)> { ("Off", Upscaler.Off) };
        if (_renderer.UpscalerUnavailableReason(Upscaler.Fsr3) is null) upscalers.Add(("FSR 3", Upscaler.Fsr3));
        if (_renderer.UpscalerUnavailableReason(Upscaler.Fsr4) is null) upscalers.Add(("FSR 4", Upscaler.Fsr4));

        var options = new List<GraphicsOption>
        {
            GraphicsOption.Create("vsync", "VSync", () => Runtime.Host.VSync != VSyncMode.Off,
                on => Runtime.Host.VSync = on ? VSyncMode.On : VSyncMode.Off, ("Off", false), ("On", true)),
            GraphicsOption.CreateSlider("renderScale", "Render scale", () => _renderer.RenderScale,
                scale => _renderer.RenderScale = scale, 33, 100),
            GraphicsOption.Create("upscaler", "Upscaler", () => _renderer.Upscaler,
                upscaler => _renderer.Upscaler = upscaler, [.. upscalers]),
            GraphicsOption.Create("upscaleSharpness", "Upscaler sharpness", () => _renderer.UpscaleSharpness,
                sharp => _renderer.UpscaleSharpness = sharp,
                ("0%", 0f), ("25%", 0.25f), ("50%", 0.5f), ("75%", 0.75f), ("100%", 1f)),
            GraphicsOption.Create("antiAliasing", "Anti-aliasing", () => _renderer.Samples,
                samples => _renderer.Samples = samples, ("Off", 1), ("2x", 2), ("4x", 4), ("8x", 8)),
            GraphicsOption.Create("ambientOcclusion", "Ambient occlusion", () => _renderer.AmbientOcclusion,
                on => _renderer.AmbientOcclusion = on, ("Off", false), ("On", true)),
            GraphicsOption.Create("bentNormals", "Directional occlusion", () => _renderer.BentNormals,
                on => _renderer.BentNormals = on, ("Off", false), ("On", true)),
            GraphicsOption.Create("screenSpaceGi", "Screen-space bounced light", () => _renderer.ScreenSpaceGi,
                on => _renderer.ScreenSpaceGi = on, ("Off", false), ("On", true)),
            GraphicsOption.Create("screenSpaceReflections", "Screen-space reflections", () => _renderer.ScreenSpaceReflections,
                on => _renderer.ScreenSpaceReflections = on, ("Off", false), ("On", true)),
            GraphicsOption.Create("skyReflections", "Sky reflections", () => _renderer.SkyReflections,
                on => _renderer.SkyReflections = on, ("Off", false), ("On", true)),
            GraphicsOption.Create("lightShadowMaps", "Lamp shadows", () => _renderer.LightShadowMaps,
                on => _renderer.LightShadowMaps = on, ("Off", false), ("On", true)),
            GraphicsOption.Create("bloom", "Bloom", () => _renderer.BloomIntensity > 0f,
                on => _renderer.BloomIntensity = on ? MathF.Max(0.5f, ActiveLevel.Environment.BloomIntensity) : 0f,
                ("Off", false), ("On", true)),
            GraphicsOption.Create("sunShadows", "Sun shadow distance", () => _renderer.SunShadowDistance,
                metres => _renderer.SunShadowDistance = metres, ("Off", 0f), ("40 m", 40f), ("80 m", 80f), ("130 m", 130f)),
            GraphicsOption.Create("sunShadowSoftness", "Soft sun shadows", () => _renderer.SunShadowSoftness,
                softness => _renderer.SunShadowSoftness = softness, ("Off", 0f), ("Sun", 1f), ("Softer", 2f)),
            GraphicsOption.Create("contactShadows", "Contact shadows", () => _renderer.ContactShadows,
                on => _renderer.ContactShadows = on, ("Off", false), ("On", true)),
            GraphicsOption.Create("farShadowUpdates", "Far shadow updates", () => _renderer.LastCascadeUpdateInterval,
                interval => _renderer.LastCascadeUpdateInterval = interval, ("Every frame", 1), ("Every 2nd", 2), ("Every 4th", 4)),
            GraphicsOption.Create("terrainDetail", "Terrain detail",
                () => (_runtime.VistaFeatures & TerrainDetailBits) == TerrainDetailBits,
                on => _runtime.VistaFeatures = on ? _runtime.VistaFeatures | TerrainDetailBits : _runtime.VistaFeatures & ~TerrainDetailBits,
                ("Off", false), ("On", true)),
            GraphicsOption.Create("forestEdges", "Forest edges and rock",
                () => (_runtime.VistaFeatures & VistaFeatures.Placement) == VistaFeatures.Placement,
                on => _runtime.VistaFeatures = on ? _runtime.VistaFeatures | VistaFeatures.Placement : _runtime.VistaFeatures & ~VistaFeatures.Placement,
                ("Off", false), ("On", true)),
            GraphicsOption.Create("valleyHaze", "Valley haze",
                () => (_runtime.VistaFeatures & VistaFeatures.ValleyHaze) == VistaFeatures.ValleyHaze,
                on => _runtime.VistaFeatures = on ? _runtime.VistaFeatures | VistaFeatures.ValleyHaze : _runtime.VistaFeatures & ~VistaFeatures.ValleyHaze,
                ("Off", false), ("On", true)),
            GraphicsOption.Create("cloudQuarterRate", "Cloud updates", () => _renderer.Atmosphere.CloudQuarterRate,
                quarter => _renderer.Atmosphere.CloudQuarterRate = quarter, ("Every frame", false), ("Every 4th", true)),
            GraphicsOption.Create("volumetricFog", "Volumetric fog", () => _renderer.Atmosphere.VolumetricFog,
                fog => _renderer.Atmosphere.VolumetricFog = fog, ("Off", FogVolume.Off), ("Coarse", FogVolume.Coarse), ("Fine", FogVolume.Fine)),
            GraphicsOption.Create("fogLampStrength", "Lamp beams in fog", () => _renderer.Atmosphere.FogLampStrength,
                strength => _renderer.Atmosphere.FogLampStrength = strength, ("Off", 0f), ("Real", 1f), ("Strong", 10f)),
            GraphicsOption.Create("surfaceRelief", "Surface relief", () => world.SurfaceRelief, on => world.SurfaceRelief = on, ("Off", false), ("On", true)),
            GraphicsOption.Create("treeDetail", "Tree detail", () => world.TreeDetail, detail => world.TreeDetail = detail,
                ("Lowest", TreeDetail.Lowest), ("Low", TreeDetail.Low), ("Medium", TreeDetail.Medium), ("High", TreeDetail.High), ("Ultra", TreeDetail.Ultra)),
            GraphicsOption.Create("nearTrees", "Full tree distance", () => world.NearTreeDistance,
                metres => world.NearTreeDistance = metres, ("200 m", 200f), ("320 m", 320f), ("475 m", 475f)),
            GraphicsOption.Create("grassDensity", "Near grass", () => world.GrassDetailRanks,
                ranks => world.GrassDetailRanks = ranks, ("0%", 0), ("25%", 4), ("50%", 8), ("75%", 12), ("100%", 16)),
            GraphicsOption.Create("grassDistance", "Grass draw distance", () => GpuGrass.Lod2Cutoff,
                dist => GpuGrass.Lod2Cutoff = dist, ("110 m", 110f), ("180 m", 180f), ("220 m", 220f), ("255 m", GpuGrass.MaxLod2Cutoff)),
            GraphicsOption.Create("forestDistance", "Forest distance", () => world.ForestHorizon,
                metres => world.ForestHorizon = metres, ("1 km", 1000f), ("2.4 km", 2400f), ("3 km", 3000f), ("Full", 3820f)),
            GraphicsOption.Create("leafEffects", "Leaf effects",
                () => (world.Vegetation & LeafEffectBits) == LeafEffectBits,
                on => world.Vegetation = on ? world.Vegetation | LeafEffectBits : world.Vegetation & ~LeafEffectBits,
                ("Off", false), ("On", true)),
            GraphicsOption.Create("asyncCompute", "Async compute", () => _renderer.UseAsyncCompute,
                on => _renderer.UseAsyncCompute = on, ("Off", false), ("On", true)),
            GraphicsOption.Create("parallelShadows", "Parallel shadows", () => _renderer.UseParallelShadows,
                on => _renderer.UseParallelShadows = on, ("Off", false), ("On", true))
        };
        if (_renderer.SupportsVariableRateShading)
        {
            options.Add(GraphicsOption.Create("variableRateShading", "Variable rate shading", () => _renderer.VariableRateShading,
                on => _renderer.VariableRateShading = on, ("Off", false), ("On", true)));
        }
        if (_renderer.SupportsRayTracing)
        {
            options.Insert(5, GraphicsOption.Create("rayTracedLighting", "Ray-traced lighting", () => _renderer.RtGiQuality,
                quality => _renderer.RtGiQuality = quality, ("Off", RtGiQuality.Off), ("Low", RtGiQuality.CacheOnly),
                ("Medium", RtGiQuality.FinalGatherHalfRes), ("High", RtGiQuality.FinalGatherFullRes),
                ("Path traced", RtGiQuality.PathTraced)));
            options.Insert(6, GraphicsOption.Create("rtReach", "Detailed lighting reach", () => _renderer.RtFinalGatherMaxDistance,
                dist => _renderer.RtFinalGatherMaxDistance = dist, ("16 m", 16f), ("32 m", 32f), ("64 m", 64f)));
            options.Insert(7, GraphicsOption.Create("rtRayRange", "Bounce ray range", () => _renderer.RtFinalGatherRayMaxDistance,
                dist => _renderer.RtFinalGatherRayMaxDistance = dist, ("90 m", 90f), ("180 m", 180f), ("360 m", 360f)));
            options.Insert(8, GraphicsOption.Create("rtBounceSun", "Sun in bounced light", () => _renderer.RtUseShadowMapForBounceSun,
                sm => _renderer.RtUseShadowMapForBounceSun = sm, ("Shadow map", true), ("Ray traced", false)));
            options.Insert(9, GraphicsOption.Create("rtLightShadows", "Ray-traced lamp shadows", () => _renderer.RtLightShadows,
                on => _renderer.RtLightShadows = on, ("Off", false), ("On", true)));
            options.Insert(10, GraphicsOption.Create("rtLightShadowSoftness", "Soft lamp shadows", () => _renderer.RtLightShadowSoftness,
                softness => _renderer.RtLightShadowSoftness = softness, ("Off", 0f), ("Real", 1f), ("Soft", 2f)));
            options.Insert(10, GraphicsOption.Create("rtCacheDirectLight", "Cached light in bounces", () => _renderer.RtCacheDirectLight,
                on => _renderer.RtCacheDirectLight = on, ("Off", false), ("On", true)));
            options.Insert(11, GraphicsOption.Create("rtCacheGradients", "Curved surfaces in bounces", () => _renderer.RtCacheGradients,
                on => _renderer.RtCacheGradients = on, ("Off", false), ("On", true)));
            options.Insert(10, GraphicsOption.Create("rtReflections", "Ray-traced reflections", () => _renderer.RtReflections,
                on => _renderer.RtReflections = on, ("Off", false), ("On", true)));
            options.Insert(11, GraphicsOption.Create("rtGlossyReflections", "Blurred reflections", () => _renderer.RtGlossyReflections,
                on => _renderer.RtGlossyReflections = on, ("Off", false), ("On", true)));
            options.Insert(12, GraphicsOption.Create("rtTreeDetail", "Detailed trees in bounces", () => world.RtTreeDetailDistance,
                metres => world.RtTreeDetailDistance = metres, ("24 m", 24f), ("48 m", 48f), ("80 m", 80f), ("120 m", 120f)));
            options.Insert(8, GraphicsOption.Create("rtGatherMode", "Bounce rays per pixel", () => _renderer.RtGatherMode,
                mode => _renderer.RtGatherMode = mode, ("Up to 4", RtGatherMode.Rays4), ("Up to 2", RtGatherMode.Rays2), ("1, shared", RtGatherMode.Reuse)));
            options.Add(GraphicsOption.Create("rtDebugMode", "Ray tracing view", () => _renderer.RtDebugMode,
                mode => _renderer.RtDebugMode = mode,
                ("Off", RtDebugMode.Off), ("Normals", RtDebugMode.PrimaryNormals),
                ("Geometry", RtDebugMode.GeometryKind), ("Reference", RtDebugMode.ReferencePathTracer),
                ("Averaged paths", RtDebugMode.AveragedPaths)));
        }

        _graphicsPicks = EditorSession.LoadGraphics();
        foreach (var option in options)
            if (option.Id != "rtDebugMode" && _graphicsPicks.TryGetValue(option.Id, out var choice) && !SetByEnvironment(option.Id))
                option.Apply(choice);

        _state.GraphicsOptions.Value = options;
        RefreshGraphicsUi();

        _state.OnPickGraphicsPreset = presetName =>
        {
            var idx = Array.FindIndex(QualityPresets, p => p.Name == presetName);
            if (idx < 0) return;
            var preset = ForThisGpu(QualityPresets[idx].Value);
            ApplyGraphics($"Quality preset: {presetName}", () =>
            {
                _renderer.Samples = preset.Samples;
                _renderer.RtGiQuality = preset.Gi;
                _renderer.LastCascadeUpdateInterval = preset.ShadowInterval;
                _runtime.VistaFeatures = preset.Vista;
                _renderer.RtFinalGatherMaxDistance = preset.Reach;
                _renderer.RtFinalGatherRayMaxDistance = preset.RayRange;
                _renderer.RtUseShadowMapForBounceSun = preset.ShadowMapSun;
                world.GrassDetailRanks = preset.GrassDensity;
                GpuGrass.Lod2Cutoff = preset.GrassDistance;
                world.TreeDetail = preset.Trees;
                world.SurfaceRelief = preset.Relief;
                world.ForestHorizon = preset.Horizon;
                world.NearTreeDistance = preset.NearTrees;
                _renderer.SunShadowDistance = preset.SunShadows;
                world.Vegetation = preset.LeafEffects ? world.Vegetation | LeafEffectBits : world.Vegetation & ~LeafEffectBits;
                foreach (var opt in options)
                {
                    opt.Refresh();
                    if (opt.Id != "rtDebugMode" && !string.IsNullOrEmpty(opt.Picked.Peek))
                        _graphicsPicks[opt.Id] = opt.Picked.Peek;
                }
            });
        };

        _state.OnPickGraphics = (option, choice) =>
        {
            var slider = option.Range is not null;
            // The slider also reports the values it is given.
            if (slider && option.Picked.Peek == choice) return;
            option.Picked.Value = choice;
            if (slider)
            {
                // It applies where the drag rests: a new render size remakes every target.
                _sliderApply?.Dispose();
                _sliderApply = Frame.After(200, Pick);
            }
            else Pick();

            void Pick() => ApplyGraphics($"{option.Label}: {choice}", () =>
            {
                option.Apply(choice);
                if (option.Id != "rtDebugMode")
                    _graphicsPicks[option.Id] = choice;
            });
        };
        _state.OnResetGraphics = () => ApplyGraphics("Default graphics settings", () =>
        {
            foreach (var option in options) option.Restore();
            _graphicsPicks.Clear();
        });
    }

    private GraphicsQualityPreset CurrentQualityPreset() => new(
        _renderer.Samples,
        _renderer.RtGiQuality,
        _renderer.LastCascadeUpdateInterval,
        _runtime.VistaFeatures,
        _renderer.RtFinalGatherMaxDistance,
        _renderer.RtFinalGatherRayMaxDistance,
        _renderer.RtUseShadowMapForBounceSun,
        _runtime.World.GrassDetailRanks,
        GpuGrass.Lod2Cutoff,
        _runtime.World.TreeDetail,
        _runtime.World.ForestHorizon,
        _runtime.World.NearTreeDistance,
        _renderer.SunShadowDistance,
        (_runtime.World.Vegetation & LeafEffectBits) == LeafEffectBits,
        _runtime.World.SurfaceRelief);

    private GraphicsQualityPreset ForThisGpu(GraphicsQualityPreset preset) =>
        _renderer.SupportsRayTracing ? preset : preset with { Gi = RtGiQuality.Off };

    private void ApplyGraphics(string what, Action apply)
    {
        _state.StatusMessage.Value = $"{what}. The window can pause the first time, while shaders compile.";
        // Later, so the message is on screen before the pause.
        Frame.After(50, () =>
        {
            apply();
            RefreshGraphicsUi();
            // Saved once a frame has drawn with it, so a setting that crashes the editor doesn't come back.
            Frame.Post(() =>
            {
                _state.StatusMessage.Value = what;
                SaveGraphics();
            });
        });
    }

    // A variable set for this run wins over the saved choice.
    private static bool SetByEnvironment(string id) => id switch
    {
        "vsync" => SundexEnvironment.VSync is not null,
        "renderScale" => SundexEnvironment.RenderScale is not null,
        "upscaler" => SundexEnvironment.Upscaler is not null,
        "rayTracedLighting" => SundexEnvironment.RtGi is not null,
        _ => false
    };

    private void RefreshGraphicsUi()
    {
        var current = CurrentQualityPreset();
        var presetIdx = Array.FindIndex(QualityPresets, p => ForThisGpu(p.Value) == current);
        _state.GraphicsPreset.Value = presetIdx >= 0 ? QualityPresets[presetIdx].Name : "Custom";

        var gi = _renderer.RtGiQuality;
        var finalGather = gi >= RtGiQuality.FinalGatherHalfRes;
        foreach (var option in _state.GraphicsOptions.Peek)
        {
            option.Refresh();
            option.Note.Value = option.Id switch
            {
                "upscaler" when _renderer.UpscalerUnavailableReason(Upscaler.Fsr4) is { } reason => $"{reason}.",
                "upscaleSharpness" when _renderer.Upscaler == Upscaler.Off => "Only used while the upscaler is on.",
                "farShadowUpdates" when _renderer.SunShadowDistance <= 0f => "Turn on sun shadows first.",
                "antiAliasing" when _renderer.Upscaler != Upscaler.Off => "Not used while the upscaler is on.",
                "ambientOcclusion" when gi != RtGiQuality.Off => "Not used while ray-traced lighting is on.",
                "bentNormals" when gi != RtGiQuality.Off => "Not used while ray-traced lighting is on.",
                "screenSpaceGi" or "screenSpaceReflections" when gi != RtGiQuality.Off => "Not used while ray-traced lighting is on.",
                "bentNormals" or "screenSpaceGi" when !_renderer.AmbientOcclusion => "Turn on ambient occlusion first.",
                "screenSpaceReflections" when !_renderer.ScreenSpaceGi => "Turn on screen-space bounced light first.",
                "bentNormals" when _renderer.ScreenSpaceGi => "Screen-space bounced light always uses it.",
                "fogLampStrength" when _renderer.Atmosphere.VolumetricFog == FogVolume.Off => "Turn on volumetric fog first.",
                "fogLampStrength" when gi != RtGiQuality.Off && !_renderer.RtLightShadows => "Turn on ray-traced lamp shadows first.",
                "fogLampStrength" when gi == RtGiQuality.Off && !_renderer.LightShadowMaps => "Turn on lamp shadows first.",
                "lightShadowMaps" when gi != RtGiQuality.Off => "Not used while ray-traced lighting is on.",
                "rtLightShadows" or "rtReflections" or "rtCacheGradients" when gi == RtGiQuality.Off => "Turn on ray-traced lighting first.",
                "rtReflections" when !finalGather => "Only on water and see-through glass below Medium ray-traced lighting.",
                "rtGlossyReflections" when gi == RtGiQuality.Off => "Turn on ray-traced lighting first.",
                "rtGlossyReflections" when !_renderer.RtReflections => "Turn on ray-traced reflections first.",
                "rtGlossyReflections" when !finalGather => "Needs Medium ray-traced lighting or better.",
                "rtLightShadowSoftness" when gi == RtGiQuality.Off => "Turn on ray-traced lighting first.",
                "rtLightShadowSoftness" when !_renderer.RtLightShadows => "Turn on ray-traced lamp shadows first.",
                "rtLightShadowSoftness" when !finalGather => "Needs Medium ray-traced lighting or better.",
                "rtReach" or "rtRayRange" or "rtGatherMode" when !finalGather => "Needs Medium ray-traced lighting or better.",
                "rtGatherMode" when gi == RtGiQuality.PathTraced => "Not used by path-traced lighting.",
                "rtDebugMode" when _renderer.RtDebugMode == RtDebugMode.AveragedPaths && gi != RtGiQuality.PathTraced =>
                    "Averaged paths needs path-traced lighting.",
                "rtBounceSun" when gi == RtGiQuality.Off => "Turn on ray-traced lighting first.",
                _ => ""
            };
        }
    }

    private void SaveGraphics()
    {
        try
        {
            EditorSession.SaveGraphics(_graphicsPicks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "Couldn't save the graphics settings");
        }
    }
}
