using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    private static readonly string[] CascadePassNames = ["ShadowCascade0", "ShadowCascade1", "ShadowCascade2", "ShadowCascade3"];

    private void AddPasses(int width, int height)
    {
        var scene = _scene;
        var rtActive = RtActive;
        var rtCacheActive = RtCacheActive;
        var indirectGiActive = IndirectGiActive;
        var rtDebugActive = RtDebugActive;
        var rtPathActive = RtPathTracerActive;
        _needsSceneColor = NeedsCustomSceneColor(scene, in _customContext);
        _needsSceneDepth = NeedsCustomSceneDepth(scene, in _customContext);
        _customPostProcessCount = !RtOverridesHdr && ShadingView == ShadingView.Lit ? CountCustomPostProcess(scene, in _customContext) : 0;
        const TextureUsage depthUsage = TextureUsage.DepthTarget | TextureUsage.Sampled;
        const TextureUsage hdrBaseUsage = TextureUsage.Sampled | TextureUsage.RenderTarget;
        var hdrResolvedUsage = RtOverridesHdr || Multisampled || VisBufferActive || _customPostProcessCount > 0
            ? hdrBaseUsage | TextureUsage.Storage
            : hdrBaseUsage;
        _hDepth = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Depth32Float, depthUsage, MsaaSamples));
        _hHdr = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rgba16Float,
            Multisampled ? hdrBaseUsage : hdrResolvedUsage, MsaaSamples));
        _hVelocityResolved = _graph.Import(LastVelocityTexture!);
        CreateVisBufferResources(width, height);
        // Multisampled depth resolves to a single sample for Hi-Z, and colour to one for post-processing.
        _hHiZDepth = Multisampled ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Depth32Float, depthUsage)) : _hDepth;
        _hHdrResolved = Multisampled ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rgba16Float, hdrResolvedUsage)) : _hHdr;
        _hSceneDepthCopy = _needsSceneDepth
            ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.R32Float, TextureUsage.Storage | TextureUsage.Sampled))
            : default;
        if (_customPostProcessCount > 0)
        {
            const TextureUsage postUsage = TextureUsage.Sampled | TextureUsage.RenderTarget | TextureUsage.Storage;
            _hHdrPostPing = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rgba16Float, postUsage));
            _hHdrPostPong = _customPostProcessCount > 1
                ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rgba16Float, postUsage))
                : default;
            _hHdrShaded = (_customPostProcessCount & 1) == 1 ? _hHdrPostPing : _hHdrPostPong;
        }
        else
        {
            _hHdrPostPing = default;
            _hHdrPostPong = default;
            _hHdrShaded = _hHdrResolved;
        }
        _hVelocity = Multisampled && (!VisBufferActive || scene.CustomGeometry.Count > 0)
            ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rg16Float, Samples: MsaaSamples))
            : _hVelocityResolved;
        _hShadow = _graph.Import(_cascades.ShadowMapArray);
        if (_buildShadowTiles || _frameData.ShadowTilesTexture != 0) _hShadowTiles = _graph.Import(_shadowTiles!);
        if (_contactShadowsActive) _hContactShadows = _graph.Import(_contactShadows!);
        if (_lightShadowsActive) _hLightShadows = _graph.Import(_lightShadows!);
        if (_softShadowsActive) _hSoftShadows = _graph.Import(_softShadows!);
        if (_lightMapsActive) _hLightMaps = _graph.Import(_lightMaps!.Maps);
        ImportShadingRate();
        if (_gtaoActive)
        {
            const TextureUsage gtaoUsage = TextureUsage.Storage | TextureUsage.Sampled;
            _hGtao = _graph.Import(_gtaoFinal!);
            if (_gtaoBentNormal is not null) _hGtaoBentNormal = _graph.Import(_gtaoBentNormal);
            var termFormat = _gtaoBentNormal is null ? TextureFormat.R8Unorm : TextureFormat.Rgba8Unorm;
            _hGtaoAo = _graph.CreateTexture(new TransientTexture(width, height, termFormat, gtaoUsage));
            _hGtaoEdges = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.R8Unorm, gtaoUsage));
            _hGtaoAoBlurred = Upscaling
                ? default
                : _graph.CreateTexture(new TransientTexture(width, height, termFormat, gtaoUsage));
        }
        // Ambient occlusion works from each pixel's nearest depth sample (screen_depth.slang). Contact shadows keep the
        // farthest: from the nearest, thin grass blades shadow their neighbours into dark speckle.
        _hScreenDepth = Multisampled && _gtaoActive
            ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.R32Float,
                TextureUsage.Storage | TextureUsage.Sampled))
            : _hHiZDepth;
        _hSurfaceDepth = _dominantDepth is not null ? _hDominantDepth : _hHiZDepth;
        _hGatherDepth = _ssgiActive && _dominantDepth is null ? _hScreenDepth : _hSurfaceDepth;
        CreateUpscaleTextures(width, height);
        // Bloom works from what Tonemap reads: the upscaled frame when an upscaler runs.
        var postWidth = Upscaling ? _outputSize.X : width;
        var postHeight = Upscaling ? _outputSize.Y : height;
        for (var i = 0; i < BloomLevels; i++)
            _hBloom[i] = _graph.CreateTexture(new TransientTexture(Math.Max(1, postWidth >> (i + 1)), Math.Max(1, postHeight >> (i + 1)), TextureFormat.Rgba16Float));
        _hClusterCounts = _graph.Import(scene.Lights.ClusterCountsBuffer);
        _hClusterIndices = _graph.Import(scene.Lights.ClusterIndicesBuffer);
        _hClusterDepthBounds = _graph.Import(scene.Lights.ClusterDepthBoundsBuffer);
        _hDecalClusterCounts = _graph.Import(scene.Decals.ClusterCountsBuffer);
        _hDecalClusterIndices = _graph.Import(scene.Decals.ClusterIndicesBuffer);
        _hProbeClusterCounts = _graph.Import(scene.Probes.ClusterCountsBuffer);
        _hProbeClusterIndices = _graph.Import(scene.Probes.ClusterIndicesBuffer);
        _hParticles = scene.Particles is null ? default : _graph.Import(scene.Particles.ParticleBuffer);
        _hPrevVisible = _graph.Import(_culling.PrevVisible.Commands!);
        _hNewlyVisible = _graph.Import(_culling.NewlyVisible.Commands!);
        _hTransparent = _graph.Import(_culling.Transparent.Commands!);
        _hTransparentVisible = _graph.Import(_culling.Transparent.VisibleEntries!);
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
            _hCascades[c] = _graph.Import(_culling.Cascades[c].Commands!);
        if (rtActive)
        {
            _hRtTlas = _graph.Import(_rtScene!.Tlas);
            _hRtInstances = _graph.Import(_rtScene.InstanceBuffer);
            _hRtRecords = _graph.Import(_rtScene.RecordBuffer);
            if (_lightShadowsTraced)
            {
                _hRtLightTlas = _graph.Import(_rtScene.LightTlas);
                _hRtLightInstances = _graph.Import(_rtScene.LightInstanceBuffer);
            }
        }
        if (rtCacheActive)
        {
            _hRtCacheKeyLo = _graph.Import(_rtCache!.HashKeyLo);
            _hRtCacheKeyHi = _graph.Import(_rtCache.HashKeyHi);
            _hRtCacheCells = _graph.Import(_rtCache.CellData);
            _hRtCacheCoords = _graph.Import(_rtCache.CellCoords);
            _hRtCacheLastUsed = _graph.Import(_rtCache.CellLastUsed);
            _hRtCacheAccumBounce = _graph.Import(_rtCache.AccumBounce);
            _hRtCacheMsme = _graph.Import(_rtCache.MsmeState);
            _hRtCacheAccumDirect = _rtCache.AccumDirect is not null ? _graph.Import(_rtCache.AccumDirect) : default;
            _hRtCacheGuides = _rtCache.Guides is not null ? _graph.Import(_rtCache.Guides) : default;
            _hRtCacheAccumGuides = _rtCache.AccumGuides is not null ? _graph.Import(_rtCache.AccumGuides) : default;
            _hRtCacheAccumGradients = _rtCache.AccumGradients is not null ? _graph.Import(_rtCache.AccumGradients) : default;
        }
        if (indirectGiActive)
        {
            _hNormalRoughnessResolved = _graph.Import(_rtFinalGather!.NormalRoughnessResolved);
            _hNormalRoughness = Multisampled
                ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rgba16Float,
                    TextureUsage.RenderTarget | TextureUsage.Sampled, MsaaSamples))
                : _hNormalRoughnessResolved;
            _hIndirectGi = _graph.Import(_rtFinalGather.IndirectGi);
        }

        var state = new PassState(this, 0);
        // With async compute, the compute passes follow each other, as one batch. After them come the passes that can run beside
        // it, and only then the first that reads what it writes. See GraphSchedule.
        var computeQueue = OrdersForCompute ? PassQueue.AsyncCompute : PassQueue.Graphics;
        var hasOpaque = scene.OpaqueScene.InstanceCount > 0 && _culling.Opaque.BatchCount > 0;
        var hasTransparent = scene.TransparentScene.InstanceCount > 0 && _culling.TransparentBatches.BatchCount > 0;
        var hasSkinned = _skinningDispatches.Count > 0;
        var hasGenericGeometry = hasOpaque || hasTransparent;
        _hasOpaqueGeometry = hasOpaque;
        _hasTransparentGeometry = hasTransparent;

        if (hasSkinned)
        {
            _hMeshPositions = _graph.Import(scene.MeshPool.PositionBuffer);
            _hMeshPrevPositions = _graph.Import(scene.MeshPool.PrevPositionBuffer);
            _hMeshAttributes = _graph.Import(scene.MeshPool.AttributeBuffer);
            _graph.AddPass("Skinning", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Write(r._hMeshPositions);
                    b.Write(r._hMeshPrevPositions);
                    b.Write(r._hMeshAttributes);
                    b.SideEffects();
                },
                static (cmd, in _, in s) => s.Renderer.DispatchSkinning(cmd));
        }

        if (hasOpaque)
        {
            _graph.AddPass("CullPrevVisible", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Write(r._hPrevVisible);
                    b.Write(r._hNewlyVisible);
                    b.Write(r._hTransparentVisible);
                    for (var c = 0; c < ShadowCascades.CascadeCount; c++)
                        if ((r._drawnCascades & (1u << c)) != 0) b.Write(r._hCascades[c]);
                },
                static (cmd, in _, in s) => s.Renderer.CullPrevVisible(cmd));
        }

        if (scene.CustomGeometry.Count > 0)
        {
            _graph.AddPass("CustomPrepare", state,
                static (ref b, in _) => b.SideEffects(),
                static (cmd, in _, in s) => s.Renderer.PrepareCustomGeometry(cmd));
        }

        if (_frameData.MacroShadowTexture != 0 && scene.SunShadowHeight is { } macro)
        {
            _hMacroShadow = _graph.Import(macro.Texture);
            if (macro.Update is { } update)
            {
                _graph.AddPass("MacroShadowHeight", (Handle: _graph.Import(macro.UpdateTarget ?? macro.Texture), Update: update),
                    static (ref b, in s) =>
                    {
                        b.Write(s.Handle);
                        b.SideEffects();
                    },
                    static (cmd, in _, in s) => s.Update(cmd));
            }
        }

        if (rtActive)
        {
            _graph.AddPass("RT_BlasMaintenance", state,
                static (ref b, in s) =>
                {
                    if (s.Renderer._skinningDispatches.Count > 0)
                        b.Read(s.Renderer._hMeshPositions, BufferAccess.AccelerationStructureInput);
                    b.SideEffects();
                },
                static (cmd, in _, in s) => s.Renderer.MaintainRtBlases(cmd));

            _graph.AddPass("RT_BuildTlas", state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hRtInstances, BufferAccess.AccelerationStructureInput);
                    b.Write(s.Renderer._hRtRecords, BufferAccess.StorageWrite);
                    b.Write(s.Renderer._hRtTlas);
                    if (s.Renderer._lightShadowsTraced)
                    {
                        b.Read(s.Renderer._hRtLightInstances, BufferAccess.AccelerationStructureInput);
                        b.Write(s.Renderer._hRtLightTlas);
                    }
                    b.SideEffects();
                },
                static (cmd, in _, in s) => s.Renderer.BuildRtTlas(cmd));
        }

        if (VisBufferActive) AddVisBufferPass("VisBufferPrevVisible", late: false);
        else _graph.AddPass("DepthPrepassPrevVisible", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Depth(r._hDepth, clear: 0f);
                if (r.Multisampled) b.Depth(r._hHiZDepth);
                if (r.IndirectGiActive)
                {
                    b.Color(r._hNormalRoughness, Vector4.Zero);
                    if (r.Multisampled) b.Color(r._hNormalRoughnessResolved);
                }
                if (r._hasOpaqueGeometry) b.Read(r._hPrevVisible, BufferAccess.Indirect);
            },
            static (cmd, in res, in s) =>
            {
                var r = s.Renderer;
                var resolve = r.Multisampled ? res.GetTexture(r._hHiZDepth) : null;
                var nr = r.IndirectGiActive ? res.GetTexture(r._hNormalRoughness) : null;
                var nrResolve = r.IndirectGiActive && r.Multisampled ? res.GetTexture(r._hNormalRoughnessResolved) : null;
                r.DepthPrepass(cmd, res.GetTexture(r._hDepth), r._culling.PrevVisible, clear: true, resolve, nr, nrResolve);
            });

        if (hasGenericGeometry || _customOcclusion)
        {
            _graph.AddPass("HiZBuild", state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hHiZDepth);
                    b.SideEffects();
                },
                static (cmd, in res, in s) =>
                    s.Renderer._culling.BuildHiZ(cmd, res.GetTexture(s.Renderer._hHiZDepth)));
        }

        if (hasGenericGeometry)
        {
            _graph.AddPass("CullNewlyVisible", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    if (r._hasOpaqueGeometry) b.Write(r._hNewlyVisible);
                    if (r._hasTransparentGeometry) b.Write(r._hTransparentVisible);
                },
                static (cmd, in _, in s) => s.Renderer.CullNewlyVisible(cmd));
        }

        if (hasTransparent)
        {
            _graph.AddPass("TransparentSort", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hTransparentVisible);
                    b.Write(r._hTransparent);
                },
                static (cmd, in _, in s) => s.Renderer.SortTransparents(cmd));
        }

        if (hasOpaque || _customTwoPhase)
        {
            if (VisBufferActive) AddVisBufferPass("VisBufferNewlyVisible", late: true);
            else _graph.AddPass("DepthPrepassNewlyVisible", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Depth(r._hDepth);
                    if (r.Multisampled) b.Depth(r._hHiZDepth);
                    if (r.IndirectGiActive)
                    {
                        b.Color(r._hNormalRoughness);
                        if (r.Multisampled) b.Color(r._hNormalRoughnessResolved);
                    }
                    if (r._hasOpaqueGeometry) b.Read(r._hNewlyVisible, BufferAccess.Indirect);
                },
                static (cmd, in res, in s) =>
                {
                    var r = s.Renderer;
                    var resolve = r.Multisampled ? res.GetTexture(r._hHiZDepth) : null;
                    var nr = r.IndirectGiActive ? res.GetTexture(r._hNormalRoughness) : null;
                    var nrResolve = r.IndirectGiActive && r.Multisampled ? res.GetTexture(r._hNormalRoughnessResolved) : null;
                    r.DepthPrepass(cmd, res.GetTexture(r._hDepth), r._culling.NewlyVisible, clear: false, resolve, nr, nrResolve);
                });
        }

        if (_customTwoPhase)
        {
            // The finished depth's pyramid: the forward pass culls by it, and the next frame's early cull reads it.
            _graph.AddPass("HiZBuildFinal", state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hHiZDepth);
                    b.SideEffects();
                },
                static (cmd, in res, in s) =>
                    s.Renderer._culling.BuildHiZ(cmd, res.GetTexture(s.Renderer._hHiZDepth), s.Renderer._culling.FinalHiZ!));
        }

        if (VisBufferActive && !OrdersForCompute) AddVisClassifyPasses(state, computeQueue);

        if (scene.CustomGeometry.Count > 0)
        {
            _graph.AddPass("CustomPrepareForward", state,
                static (ref b, in _) => b.SideEffects(),
                static (cmd, in _, in s) => s.Renderer.PrepareCustomForward(cmd));
        }

        if (VisBufferActive && OrdersForCompute) AddVisClassifyPasses(state, computeQueue);

        if (Multisampled && _gtaoActive)
        {
            _graph.AddPass("ScreenDepth", computeQueue, state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hDepth);
                    b.Write(s.Renderer._hScreenDepth);
                },
                static (cmd, in res, in s) => s.Renderer.ResolveScreenDepth(cmd, res.GetTexture(s.Renderer._hDepth),
                    res.GetTexture(s.Renderer._hScreenDepth)));
        }

        if (_contactShadowsActive)
        {
            _graph.AddPass("ContactShadows", computeQueue, state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hHiZDepth);
                    b.Write(s.Renderer._hContactShadows);
                },
                static (cmd, in res, in s) => s.Renderer.DrawContactShadows(cmd, res.GetTexture(s.Renderer._hHiZDepth)));
        }

        if (_gtaoActive)
        {
            _graph.AddPass("XeGTAO", computeQueue, state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hScreenDepth);
                    b.Write(r._hGtaoAo);
                    b.Write(r._hGtaoEdges);
                    if (!r.Upscaling) b.Write(r._hGtaoAoBlurred);
                    b.Write(r._hGtao);
                    if (r._gtaoBentNormal is not null) b.Write(r._hGtaoBentNormal);
                },
                static (cmd, in res, in s) => s.Renderer.DrawAmbientOcclusion(cmd, in res));
        }

        if (scene.Lights.Count > 0 || scene.Decals.Count > 0 || scene.Probes.Count > 0)
        {
            if (ClustersByDepth)
            {
                _graph.AddPass("ClusterDepthBounds", computeQueue, state,
                    static (ref b, in s) =>
                    {
                        b.Read(s.Renderer._hHiZDepth);
                        b.Write(s.Renderer._hClusterDepthBounds);
                    },
                    static (cmd, in res, in s) => s.Renderer.BuildClusterDepthBounds(cmd, res.GetTexture(s.Renderer._hHiZDepth)));
            }

            _graph.AddPass("ClusterLights", computeQueue, state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    if (r.ClustersByDepth)
                        b.Read(r._hClusterDepthBounds);
                    b.Write(r._hClusterCounts);
                    b.Write(r._hClusterIndices);
                    if (r._scene.Decals.Count > 0)
                    {
                        b.Write(r._hDecalClusterCounts);
                        b.Write(r._hDecalClusterIndices);
                    }
                    if (r._scene.Probes.Count > 0)
                    {
                        b.Write(r._hProbeClusterCounts);
                        b.Write(r._hProbeClusterIndices);
                    }
                },
                static (cmd, in _, in s) => s.Renderer.ClusterLights(cmd));
        }

        if (VisEmitsNormals) AddVisEmitPass(state, computeQueue);
        if (OrdersForCompute) AddParticleSimPass(state, computeQueue);
        else AddLightShadowPasses(state);

        // The shadow map is allocated on the first frame, so parallel recording starts on the second.
        var parallel = UseParallelShadows && _frameIndex > 1;
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
        {
            if ((_drawnCascades & (1u << c)) == 0) continue;
            _graph.AddPass(CascadePassNames[c], new PassState(this, parallel ? c | 0x100 : c),
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Depth(r._hShadow, clear: 0f);
                    if (r._hasOpaqueGeometry) b.Read(r._hCascades[s.Index & 0xFF], BufferAccess.Indirect);
                    if ((s.Index & 0x100) != 0) b.Parallel();
                    b.OverlapsCompute();
                },
                static (cmd, in res, in s) =>
                    s.Renderer.ShadowCascade(cmd, res.GetTexture(s.Renderer._hShadow), s.Index & 0xFF));
        }

        if (_buildShadowTiles)
        {
            _graph.AddPass("ShadowTiles", state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hShadow);
                    b.Write(s.Renderer._hShadowTiles);
                    b.OverlapsCompute();
                },
                static (cmd, in res, in s) => s.Renderer.BuildShadowTiles(cmd, res.GetTexture(s.Renderer._hShadow)));
        }

        if (!OrdersForCompute) AddParticleSimPass(state, computeQueue);

        if (Atmosphere.Enabled)
        {
            var skyChanged = _atmosphere.IsSkyLutDirty(Atmosphere, scene.Lights);
            if (skyChanged)
            {
                // The sky's passes only share the depth with the compute passes.
                _graph.AddPass("SkyLut", state,
                    static (ref b, in _) =>
                    {
                        b.SideEffects();
                        b.OverlapsCompute();
                    },
                    static (cmd, in _, in s) => s.Renderer.UpdateSkyLut(cmd));
            }
            AddSkyReflectionPass(state, skyChanged);

            _graph.AddPass("VolumetricClouds", state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hHiZDepth);
                    b.SideEffects();
                    b.OverlapsCompute();
                },
                static (cmd, in res, in s) => s.Renderer.UpdateVolumetricClouds(cmd, res));
        }

        if (OrdersForCompute) AddLightShadowPasses(state);

        if (rtCacheActive && _rtCache!.HasPendingClear)
        {
            _graph.AddPass("RT_CacheClear", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Write(r._hRtCacheKeyLo);
                    b.Write(r._hRtCacheKeyHi);
                    b.Write(r._hRtCacheCells);
                    b.Write(r._hRtCacheCoords);
                    b.Write(r._hRtCacheLastUsed);
                    b.Write(r._hRtCacheAccumBounce);
                    b.Write(r._hRtCacheMsme);
                    if (r._rtCache!.AccumDirect is not null) b.Write(r._hRtCacheAccumDirect);
                    if (r._rtCache.Guides is not null) b.Write(r._hRtCacheGuides);
                    if (r._rtCache.AccumGuides is not null) b.Write(r._hRtCacheAccumGuides);
                    if (r._rtCache.AccumGradients is not null) b.Write(r._hRtCacheAccumGradients);
                },
                static (cmd, in _, in s) => s.Renderer.DispatchRtCacheClear(cmd));
        }

        // Sparse cache updater runs only when FinalGather / PathTraced is not active (CacheOnly / reflections-only).
        // When FinalGather / PathTraced is active, path-driven SHaRC deposits happen directly inside RT_FinalGather
        // and RT_CacheResolve runs immediately after RT_FinalGather.
        if (rtCacheActive && !RtFinalGatherActive)
        {
            var cachePasses = (int)_rtCache!.ResolvePassCount(_rtDt, _scene.Lights.Changes);
            for (var p = 0; p < cachePasses; p++)
            {
                var passState = new PassState(this, (cachePasses << 8) | p);
                _graph.AddPass("RT_CacheSparseUpdate", passState,
                    static (ref b, in s) =>
                    {
                        var r = s.Renderer;
                        b.Read(r._hRtTlas);
                        b.Read(r._hRtRecords, BufferAccess.Storage);
                        b.Read(r._hShadow);
                        if (r._frameData.MacroShadowTexture != 0) b.Read(r._hMacroShadow);
                        b.Read(r._hHiZDepth);
                        b.Read(r._hRtCacheCells);
                        b.Write(r._hRtCacheKeyLo);
                        b.Write(r._hRtCacheKeyHi);
                        b.Write(r._hRtCacheCoords);
                        b.Write(r._hRtCacheLastUsed);
                        b.Write(r._hRtCacheAccumBounce);
                        if (r.RtCacheDirectDepositActive) b.Write(r._hRtCacheAccumDirect);
                        if (r._rtCache!.Guiding && r._rtCache.AccumGuides is not null) b.Write(r._hRtCacheAccumGuides);
                        if (r._rtCache.Gradients && r._rtCache.AccumGradients is not null) b.Write(r._hRtCacheAccumGradients);
                    },
                    static (cmd, in res, in s) => s.Renderer.DispatchRtCacheSparseUpdate(cmd, res, s.Index & 0xFF, s.Index >> 8));

                _graph.AddPass("RT_CacheResolve", passState,
                    static (ref b, in s) =>
                    {
                        var r = s.Renderer;
                        b.Write(r._hRtCacheKeyLo);
                        b.Write(r._hRtCacheKeyHi);
                        b.Write(r._hRtCacheCells);
                        b.Write(r._hRtCacheCoords);
                        b.Write(r._hRtCacheLastUsed);
                        b.Write(r._hRtCacheAccumBounce);
                        b.Write(r._hRtCacheMsme);
                        if (r.RtCacheDirectDepositActive) b.Write(r._hRtCacheAccumDirect);
                        if (r._rtCache!.Guiding && r._rtCache.Guides is not null) b.Write(r._hRtCacheGuides);
                        if (r._rtCache.Guiding && r._rtCache.AccumGuides is not null) b.Write(r._hRtCacheAccumGuides);
                        if (r._rtCache.Gradients && r._rtCache.AccumGradients is not null) b.Write(r._hRtCacheAccumGradients);
                    },
                    static (cmd, in _, in s) => s.Renderer.DispatchRtCacheResolve(cmd, s.Index & 0xFF, s.Index >> 8));
            }
        }

        if (_ssgiActive)
        {
            _graph.AddPass("SSGI", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hScreenDepth);
                    b.Read(r._hGatherDepth);
                    b.Read(r._hNormalRoughnessResolved);
                    b.Read(r._hGtao); // written with the depths and bent normals
                    b.Read(r._hGtaoBentNormal);
                    if (r._scene.Probes.Count > 0)
                    {
                        b.Read(r._hProbeClusterCounts);
                        b.Read(r._hProbeClusterIndices);
                    }
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.DispatchSsgi(cmd, res));
        }
        else if (indirectGiActive)
        {
            _graph.AddPass("RT_FinalGather", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hRtTlas);
                    b.Read(r._hRtRecords, BufferAccess.Storage);
                    b.Read(r._hShadow);
                    if (r._frameData.MacroShadowTexture != 0) b.Read(r._hMacroShadow);
                    b.Read(r._hSurfaceDepth);
                    b.Read(r._hNormalRoughnessResolved);
                    b.Read(r._hRtCacheCells);
                    if (r._rtCache?.Guides is not null) b.Read(r._hRtCacheGuides);
                    if (r.RtPathsAveraged)
                    {
                        b.Read(r._hRtCacheKeyLo);
                        b.Read(r._hRtCacheKeyHi);
                        b.Color(r._hIndirectGi);
                    }
                    else
                    {
                        b.Write(r._hRtCacheKeyLo);
                        b.Write(r._hRtCacheKeyHi);
                        b.Write(r._hRtCacheCoords);
                        b.Write(r._hRtCacheLastUsed);
                        b.Write(r._hRtCacheAccumBounce);
                        if (r.RtCacheDirectDepositActive) b.Write(r._hRtCacheAccumDirect);
                        if (r._rtCache!.Guiding && r._rtCache.AccumGuides is not null) b.Write(r._hRtCacheAccumGuides);
                        if (r._rtCache.Gradients && r._rtCache.AccumGradients is not null) b.Write(r._hRtCacheAccumGradients);
                    }
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.DispatchRtFinalGather(cmd, res));

            if (!RtPathsAveraged)
            {
                _graph.AddPass("RT_CacheResolve", state,
                    static (ref b, in s) =>
                    {
                        var r = s.Renderer;
                        b.Write(r._hRtCacheKeyLo);
                        b.Write(r._hRtCacheKeyHi);
                        b.Write(r._hRtCacheCells);
                        b.Write(r._hRtCacheCoords);
                        b.Write(r._hRtCacheLastUsed);
                        b.Write(r._hRtCacheAccumBounce);
                        b.Write(r._hRtCacheMsme);
                        if (r.RtCacheDirectDepositActive) b.Write(r._hRtCacheAccumDirect);
                        if (r._rtCache!.Guiding && r._rtCache.Guides is not null) b.Write(r._hRtCacheGuides);
                        if (r._rtCache.Guiding && r._rtCache.AccumGuides is not null) b.Write(r._hRtCacheAccumGuides);
                        if (r._rtCache.Gradients && r._rtCache.AccumGradients is not null) b.Write(r._hRtCacheAccumGradients);
                    },
                    static (cmd, in _, in s) => s.Renderer.DispatchRtCacheResolve(cmd, 0, 1));
            }

            if (RtGatherMode == RtGatherMode.Reuse && !RtPathsActive)
            {
                _graph.AddPass("RT_GatherReuse", state,
                    static (ref b, in s) =>
                    {
                        var r = s.Renderer;
                        b.Read(r._hRtTlas);
                        b.Read(r._hRtRecords, BufferAccess.Storage);
                        b.Read(r._hSurfaceDepth);
                        b.Read(r._hNormalRoughnessResolved);
                        b.SideEffects();
                    },
                    static (cmd, in res, in s) => s.Renderer.DispatchRtGatherReuse(cmd, res));
            }
            else if (RtPathRestirActive && _ptReservoirs[0] is not null)
            {
                _graph.AddPass("RT_PtRestir", state,
                    static (ref b, in s) =>
                    {
                        var r = s.Renderer;
                        b.Read(r._hRtTlas);
                        b.Read(r._hRtRecords, BufferAccess.Storage);
                        b.Read(r._hSurfaceDepth);
                        b.Read(r._hNormalRoughnessResolved);
                        b.SideEffects();
                    },
                    static (cmd, in res, in s) => s.Renderer.DispatchPtRestirSpatial(cmd, res));
            }
        }

        if (indirectGiActive && !RtPathsAveraged)
        {
            _graph.AddPass("RT_DenoiseTemporal", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hGatherDepth);
                    b.Read(r._hNormalRoughnessResolved);
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.DispatchRtDenoiseTemporal(cmd, res));

            _graph.AddPass("RT_DenoiseAtrous", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hNormalRoughnessResolved);
                    if (!r.IndirectGiHalfRes) b.Color(r._hIndirectGi);
                    b.SideEffects();
                },
                static (cmd, in _, in s) => s.Renderer.DispatchRtDenoiseAtrous(cmd));

            if (IndirectGiHalfRes)
            {
                _graph.AddPass("RT_BilateralUpsample", state,
                    static (ref b, in s) =>
                    {
                        var r = s.Renderer;
                        b.Read(r._hGatherDepth);
                        b.Read(r._hNormalRoughnessResolved);
                        b.Color(r._hIndirectGi);
                        b.SideEffects();
                    },
                    static (cmd, in res, in s) => s.Renderer.DispatchRtBilateralUpsample(cmd, res));
            }
        }

        AddFogPass(state);
        AddReflectionsPass(state);
        AddShadingRatePass(state);
        if (VisBufferActive) AddVisShadePasses(state);
        if (!VisBufferActive || scene.CustomGeometry.Count > 0)
        {
            _graph.AddPass(VisBufferActive ? "OpaqueForwardHybridFallback" : "OpaqueForward", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Color(r._hHdr, r.VisBufferActive ? null : new Vector4(0, 0, 0, 1));
                    b.Color(r._hVelocity, r is { VisBufferActive: true, Multisampled: false } ? null : Vector4.Zero);
                    if (r is { VisBufferActive: false, Multisampled: true }) b.Color(r._hVelocityResolved);
                    b.Depth(r._hDepth, readOnly: !r.SimpleShading);
                    if (r._shadingRateActive) b.Read(r._hShadingRates);
                    if (r._hasOpaqueGeometry)
                    {
                        b.Read(r._hPrevVisible, BufferAccess.Indirect);
                        b.Read(r._hNewlyVisible, BufferAccess.Indirect);
                    }
                    r.ReadLighting(ref b);
                },
                static (cmd, in res, in s) => s.Renderer.OpaqueForward(cmd, res));
            if (VisBufferActive && Multisampled) AddVisVelocityPass(state);
        }

        if (_needsSceneColor || _needsSceneDepth)
        {
            _graph.AddPass("Sky", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Color(r._hHdr);
                    b.Depth(r._hDepth, readOnly: true);
                    if (r._fog is not null) b.Read(r._hFog);
                },
                static (cmd, in res, in s) => s.Renderer.DrawSkyPass(cmd, res));

            _graph.AddPass("OpaqueColorSnapshot", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    if (r._needsSceneColor)
                    {
                        b.Read(r._hHdr);
                        b.Write(r._hOpaqueColor);
                    }
                    if (r._needsSceneDepth)
                    {
                        b.Read(r._hHiZDepth);
                        b.Write(r._hSceneDepthCopy);
                    }
                },
                static (cmd, in res, in s) => s.Renderer.OpaqueColorSnapshot(cmd, res));

            _graph.AddPass("TransparentParticles", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Color(r._hHdr);
                    if (r._needsSceneColor) b.Read(r._hOpaqueColor);
                    else if (r.Upscaling) b.Write(r._hOpaqueColor);
                    if (r._needsSceneDepth) b.Read(r._hSceneDepthCopy);
                    if (r._fog is not null) b.Read(r._hFog);
                    b.Depth(r._hDepth, readOnly: true);
                    b.Read(r._hShadow);
                    if (r._frameData.ShadowTilesTexture != 0) b.Read(r._hShadowTiles);
                    if (r._lightShadowsActive) b.Read(r._hLightShadows);
                    if (r._softShadowsActive) b.Read(r._hSoftShadows);
                    if (r._frameData.MacroShadowTexture != 0) b.Read(r._hMacroShadow);
                    b.Read(r._hClusterCounts);
                    b.Read(r._hClusterIndices);
                    if (r._scene.Probes.Count > 0)
                    {
                        b.Read(r._hProbeClusterCounts);
                        b.Read(r._hProbeClusterIndices);
                    }
                    if (r._hasTransparentGeometry) b.Read(r._hTransparent, BufferAccess.Indirect);
                    if (r._scene.Particles is not null) b.Read(r._hParticles);
                    if (r.RtCacheActive)
                    {
                        b.Read(r._hRtCacheKeyLo);
                        b.Read(r._hRtCacheKeyHi);
                        b.Read(r._hRtCacheCells);
                    }
                    if (r.RtReflectionsActive) r.ReadReflectedScene(ref b);
                },
                static (cmd, in res, in s) => s.Renderer.TransparentParticlesPass(cmd, res));
        }
        else
        {
            _graph.AddPass("SkyTransparentParticles", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Color(r._hHdr);
                    if (r.Upscaling) b.Write(r._hOpaqueColor);
                    if (r._fog is not null) b.Read(r._hFog);
                    b.Depth(r._hDepth, readOnly: true);
                    b.Read(r._hShadow);
                    if (r._frameData.ShadowTilesTexture != 0) b.Read(r._hShadowTiles);
                    if (r._lightShadowsActive) b.Read(r._hLightShadows);
                    if (r._softShadowsActive) b.Read(r._hSoftShadows);
                    if (r._frameData.MacroShadowTexture != 0) b.Read(r._hMacroShadow);
                    b.Read(r._hClusterCounts);
                    b.Read(r._hClusterIndices);
                    if (r._scene.Probes.Count > 0)
                    {
                        b.Read(r._hProbeClusterCounts);
                        b.Read(r._hProbeClusterIndices);
                    }
                    if (r._hasTransparentGeometry) b.Read(r._hTransparent, BufferAccess.Indirect);
                    if (r._scene.Particles is not null) b.Read(r._hParticles);
                    if (r.RtCacheActive)
                    {
                        b.Read(r._hRtCacheKeyLo);
                        b.Read(r._hRtCacheKeyHi);
                        b.Read(r._hRtCacheCells);
                    }
                    if (r.RtReflectionsActive) r.ReadReflectedScene(ref b);
                },
                static (cmd, in res, in s) => s.Renderer.SkyTransparentParticles(cmd, res));
        }

        if (Multisampled && !RtOverridesHdr)
        {
            _graph.AddPass("MsaaResolve", state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hHdr);
                    b.Write(s.Renderer._hHdrResolved);
                },
                static (cmd, in res, in s) => s.Renderer.ResolveMsaaHdr(cmd, res.GetTexture(s.Renderer._hHdr),
                    res.GetTexture(s.Renderer._hHdrResolved)));
        }

        AddSceneHistoryPass(state);

        if (_customPostProcessCount > 0)
        {
            _graph.AddPass("CustomPostProcess", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hHdrResolved);
                    b.Read(r._hHiZDepth);
                    b.Write(r._hHdrPostPing);
                    if (r._customPostProcessCount > 1) b.Write(r._hHdrPostPong);
                },
                static (cmd, in res, in s) => s.Renderer.DrawCustomPostProcess(cmd, res));
        }

        if (rtDebugActive)
        {
            _graph.AddPass("RT_DebugView", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hRtTlas);
                    b.Read(r._hRtRecords, BufferAccess.Storage);
                    b.Color(r._hHdrResolved);
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.DispatchRtDebug(cmd, res));
        }
        else if (rtPathActive)
        {
            _graph.AddPass("RT_PathTracer", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hRtTlas);
                    if (r._frameData.MacroShadowTexture != 0) b.Read(r._hMacroShadow);
                    b.Read(r._hRtRecords, BufferAccess.Storage);
                    b.Color(r._hHdrResolved);
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.DispatchRtPathTracer(cmd, res));
        }

        AddExposurePass(state);
        AddShadingErrorPass(state);
        AddUpscalePasses(state);

        _graph.AddPass("Bloom", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hPostColor);
                foreach (var h in s.Renderer._hBloom) b.Color(h, Vector4.Zero);
            },
            static (cmd, in res, in s) => s.Renderer.Bloom(cmd, res));

        _graph.AddPass("Tonemap", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hPostColor);
                b.Read(s.Renderer._hBloom[0]);
                b.SideEffects();
            },
            static (cmd, in res, in s) => s.Renderer.Tonemap(cmd, res));

        if (HasOverlay(scene))
        {
            _graph.AddPass("Overlay", state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hHiZDepth);
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.DrawOverlays(cmd, res));
        }
    }

    private void AddLightShadowPasses(PassState state)
    {
        if (_lightShadowsTraced)
        {
            _graph.AddPass("RT_LightShadows", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hRtLightTlas);
                    b.Read(r._hRtRecords, BufferAccess.Storage);
                    b.Read(r._hSurfaceDepth);
                    if (r.RtFinalGatherActive) b.Read(r._hNormalRoughnessResolved);
                    b.Read(r._hClusterCounts);
                    b.Read(r._hClusterIndices);
                    b.Write(r._hLightShadows);
                    if (r._softShadowsActive) b.Write(r._hSoftShadows);
                },
                static (cmd, in res, in s) => s.Renderer.TraceLightShadows(cmd, res));

            if (_softShadowsActive)
            {
                _graph.AddPass("RT_SoftLightShadows", state,
                    static (ref b, in s) =>
                    {
                        var r = s.Renderer;
                        b.Read(r._hSurfaceDepth);
                        b.Read(r._hNormalRoughnessResolved);
                        b.Write(r._hSoftShadows);
                    },
                    static (cmd, in res, in s) => s.Renderer.SoftenLightShadows(cmd, res));
            }
        }
        else if (_lightMapsActive)
        {
            if (_lightMaps!.DrawsThisFrame)
            {
                _graph.AddPass("LightShadowMaps", state,
                    static (ref b, in s) => b.Depth(s.Renderer._hLightMaps),
                    static (cmd, in _, in s) => s.Renderer._lightMaps!.Draw(cmd));
            }

            _graph.AddPass("LightShadows", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hLightMaps);
                    b.Read(r._hHiZDepth);
                    b.Read(r._hClusterCounts);
                    b.Read(r._hClusterIndices);
                    b.Write(r._hLightShadows);
                },
                static (cmd, in res, in s) => s.Renderer.LookUpLightShadows(cmd, res));
        }
    }

    private void AddParticleSimPass(PassState state, PassQueue queue)
    {
        if (_scene.Particles is null) return;
        _graph.AddPass("ParticleSim", queue, state,
            static (ref b, in s) => b.Write(s.Renderer._hParticles),
            static (cmd, in _, in s) => s.Renderer.SimulateParticles(cmd));
    }

    private static bool HasOverlay(Scene3DData scene)
    {
        foreach (var custom in scene.CustomGeometry)
            if (custom.DrawsOverlay) return true;
        return false;
    }

    private static bool NeedsCustomSceneColor(Scene3DData scene, in Render3DContext context)
    {
        foreach (var custom in scene.CustomGeometry)
            if (custom.NeedsSceneColor(in context)) return true;
        return false;
    }

    private static bool NeedsCustomSceneDepth(Scene3DData scene, in Render3DContext context)
    {
        foreach (var custom in scene.CustomGeometry)
            if (custom.NeedsSceneDepth(in context)) return true;
        return false;
    }

    private static int CountCustomPostProcess(Scene3DData scene, in Render3DContext context)
    {
        var count = 0;
        foreach (var custom in scene.CustomGeometry)
            if (custom.ShouldDrawPostProcess(in context)) count++;
        return count;
    }

    // What r3d_lighting reads to shade an opaque surface.
    private void ReadLighting(ref PassBuilder b)
    {
        b.Read(_hShadow);
        if (_frameData.ShadowTilesTexture != 0) b.Read(_hShadowTiles);
        if (_contactShadowsActive) b.Read(_hContactShadows);
        if (_lightShadowsActive) b.Read(_hLightShadows);
        if (_softShadowsActive) b.Read(_hSoftShadows);
        if (_gtaoActive) b.Read(_hGtao);
        if (_gtaoActive && _gtaoBentNormal is not null) b.Read(_hGtaoBentNormal);
        if (_fog is not null) b.Read(_hFog);
        if (_frameData.MacroShadowTexture != 0) b.Read(_hMacroShadow);
        b.Read(_hClusterCounts);
        b.Read(_hClusterIndices);
        if (_scene.Decals.Count > 0)
        {
            b.Read(_hDecalClusterCounts);
            b.Read(_hDecalClusterIndices);
        }
        if (_scene.Probes.Count > 0)
        {
            b.Read(_hProbeClusterCounts);
            b.Read(_hProbeClusterIndices);
        }
        if (RtCacheActive)
        {
            b.Read(_hRtCacheKeyLo);
            b.Read(_hRtCacheKeyHi);
            b.Read(_hRtCacheCells);
        }
        if (IndirectGiActive)
        {
            b.Read(_hIndirectGi);
            b.Read(_hNormalRoughnessResolved);
        }
        if (_reflections is not null) b.Read(_hReflections);
    }
}
