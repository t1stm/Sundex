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
        var hdrResolvedUsage = RtOverridesHdr || Multisampled || _customPostProcessCount > 0
            ? hdrBaseUsage | TextureUsage.Storage
            : hdrBaseUsage;
        _hDepth = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Depth32Float, depthUsage, MsaaSamples));
        _hHdr = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rgba16Float,
            Multisampled ? hdrBaseUsage : hdrResolvedUsage, MsaaSamples));
        _hVelocityResolved = _graph.Import(LastVelocityTexture!);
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
        _hVelocity = Multisampled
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
        _hGatherDepth = _ssgiActive ? _hScreenDepth : _hHiZDepth;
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
        _hPhase1 = _graph.Import(_culling.Phase1.Commands!);
        _hPhase2 = _graph.Import(_culling.Phase2.Commands!);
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
            _hRtCacheMeta = _graph.Import(_rtCache.CellMeta);
            _hRtCacheLastUsed = _graph.Import(_rtCache.CellLastUsed);
            _hRtCacheActiveList = _graph.Import(_rtCache.ActiveCellList);
            _hRtCacheDispatchArgs = _graph.Import(_rtCache.DispatchArgs);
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
        var computeQueue = UseAsyncCompute ? PassQueue.AsyncCompute : PassQueue.Graphics;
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
            _graph.AddPass("CullPhase1", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Write(r._hPhase1);
                    b.Write(r._hPhase2);
                    b.Write(r._hTransparentVisible);
                    for (var c = 0; c < ShadowCascades.CascadeCount; c++)
                        if ((r._drawnCascades & (1u << c)) != 0) b.Write(r._hCascades[c]);
                },
                static (cmd, in _, in s) => s.Renderer.CullPhase1(cmd));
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

        _graph.AddPass("DepthPrepass1", state,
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
                if (r._hasOpaqueGeometry) b.Read(r._hPhase1, BufferAccess.Indirect);
            },
            static (cmd, in res, in s) =>
            {
                var r = s.Renderer;
                var resolve = r.Multisampled ? res.GetTexture(r._hHiZDepth) : null;
                var nr = r.IndirectGiActive ? res.GetTexture(r._hNormalRoughness) : null;
                var nrResolve = r.IndirectGiActive && r.Multisampled ? res.GetTexture(r._hNormalRoughnessResolved) : null;
                r.DepthPrepass(cmd, res.GetTexture(r._hDepth), r._culling.Phase1, clear: true, resolve, nr, nrResolve);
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
            _graph.AddPass("CullPhase2", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    if (r._hasOpaqueGeometry) b.Write(r._hPhase2);
                    if (r._hasTransparentGeometry) b.Write(r._hTransparentVisible);
                },
                static (cmd, in _, in s) => s.Renderer.CullPhase2(cmd));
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
            _graph.AddPass("DepthPrepass2", state,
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
                    if (r._hasOpaqueGeometry) b.Read(r._hPhase2, BufferAccess.Indirect);
                },
                static (cmd, in res, in s) =>
                {
                    var r = s.Renderer;
                    var resolve = r.Multisampled ? res.GetTexture(r._hHiZDepth) : null;
                    var nr = r.IndirectGiActive ? res.GetTexture(r._hNormalRoughness) : null;
                    var nrResolve = r.IndirectGiActive && r.Multisampled ? res.GetTexture(r._hNormalRoughnessResolved) : null;
                    r.DepthPrepass(cmd, res.GetTexture(r._hDepth), r._culling.Phase2, clear: false, resolve, nr, nrResolve);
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

        if (scene.CustomGeometry.Count > 0)
        {
            _graph.AddPass("CustomPrepareForward", state,
                static (ref b, in _) => b.SideEffects(),
                static (cmd, in _, in s) => s.Renderer.PrepareCustomForward(cmd));
        }

        if (Multisampled && _gtaoActive)
        {
            _graph.AddPass("ScreenDepth", state,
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
            _graph.AddPass("ContactShadows", state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hHiZDepth);
                    b.Write(s.Renderer._hContactShadows);
                },
                static (cmd, in res, in s) => s.Renderer.DrawContactShadows(cmd, res.GetTexture(s.Renderer._hHiZDepth)));
        }

        if (_gtaoActive)
        {
            _graph.AddPass("XeGTAO", state,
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
                _graph.AddPass("ClusterDepthBounds", state,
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

        if (_lightShadowsTraced)
        {
            _graph.AddPass("RT_LightShadows", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hRtLightTlas);
                    b.Read(r._hRtRecords, BufferAccess.Storage);
                    b.Read(r._hHiZDepth);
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
                        b.Read(r._hHiZDepth);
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
                },
                static (cmd, in res, in s) => s.Renderer.BuildShadowTiles(cmd, res.GetTexture(s.Renderer._hShadow)));
        }

        if (scene.Particles is not null)
        {
            _graph.AddPass("ParticleSim", computeQueue, state,
                static (ref b, in s) => b.Write(s.Renderer._hParticles),
                static (cmd, in _, in s) => s.Renderer.SimulateParticles(cmd));
        }

        if (Atmosphere.Enabled)
        {
            var skyChanged = _atmosphere.IsSkyLutDirty(Atmosphere, scene.Lights);
            if (skyChanged)
            {
                _graph.AddPass("SkyLut", state,
                    static (ref b, in _) => b.SideEffects(),
                    static (cmd, in _, in s) => s.Renderer.UpdateSkyLut(cmd));
            }
            AddSkyReflectionPass(state, skyChanged);

            _graph.AddPass("VolumetricClouds", state,
                static (ref b, in s) =>
                {
                    b.Read(s.Renderer._hHiZDepth);
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.UpdateVolumetricClouds(cmd, res));
        }

        if (rtCacheActive)
        {
            if (_frameIndex % RenderRates.CacheSeedFrames == 0)
            {
                _graph.AddPass("RT_CacheSeed", state,
                    static (ref b, in s) =>
                    {
                        var r = s.Renderer;
                        b.Read(r._hRtTlas);
                        b.Read(r._hRtRecords, BufferAccess.Storage);
                        b.Read(r._hHiZDepth);
                        b.Write(r._hRtCacheKeyLo);
                        b.Write(r._hRtCacheKeyHi);
                        b.Write(r._hRtCacheCells);
                        b.Write(r._hRtCacheMeta);
                        b.Write(r._hRtCacheLastUsed);
                    },
                    static (cmd, in res, in s) => s.Renderer.DispatchRtCacheSeed(cmd, res));
            }

            _graph.AddPass("RT_CacheEvict", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hRtCacheMeta);
                    b.Write(r._hRtCacheKeyLo);
                    b.Write(r._hRtCacheKeyHi);
                    b.Write(r._hRtCacheCells);
                    b.Write(r._hRtCacheLastUsed);
                    b.Write(r._hRtCacheActiveList);
                    b.Write(r._hRtCacheDispatchArgs);
                },
                static (cmd, in _, in s) => s.Renderer.DispatchRtCacheEvict(cmd));

            _graph.AddPass("RT_CacheUpdate", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hRtTlas);
                    b.Read(r._hRtRecords, BufferAccess.Storage);
                    b.Read(r._hShadow);
                    if (r._frameData.MacroShadowTexture != 0) b.Read(r._hMacroShadow);
                    b.Read(r._hRtCacheActiveList);
                    b.Read(r._hRtCacheDispatchArgs, BufferAccess.Indirect);
                    b.Write(r._hRtCacheKeyLo);
                    b.Write(r._hRtCacheKeyHi);
                    b.Write(r._hRtCacheCells);
                    b.Write(r._hRtCacheMeta);
                    b.Write(r._hRtCacheLastUsed);
                },
                static (cmd, in res, in s) => s.Renderer.DispatchRtCacheUpdate(cmd, res));
        }

        if (_ssgiActive)
        {
            _graph.AddPass("SSGI", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hScreenDepth);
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
                static (cmd, in _, in s) => s.Renderer.DispatchSsgi(cmd));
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
                    b.Read(r._hHiZDepth);
                    b.Read(r._hNormalRoughnessResolved);
                    b.Read(r._hRtCacheKeyLo);
                    b.Read(r._hRtCacheKeyHi);
                    b.Read(r._hRtCacheCells);
                    if (r.RtPathsAveraged) b.Color(r._hIndirectGi);
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.DispatchRtFinalGather(cmd, res));

            if (RtGatherMode == RtGatherMode.Reuse && !RtPathsActive)
            {
                _graph.AddPass("RT_GatherReuse", state,
                    static (ref b, in s) =>
                    {
                        var r = s.Renderer;
                        b.Read(r._hRtTlas);
                        b.Read(r._hRtRecords, BufferAccess.Storage);
                        b.Read(r._hHiZDepth);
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
                        b.Read(r._hHiZDepth);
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
        _graph.AddPass("OpaqueForward", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Color(r._hHdr, new Vector4(0, 0, 0, 1));
                b.Color(r._hVelocity, Vector4.Zero);
                if (r.Multisampled) b.Color(r._hVelocityResolved);
                b.Depth(r._hDepth, readOnly: !r.SimpleShading);
                b.Read(r._hShadow);
                if (r._frameData.ShadowTilesTexture != 0) b.Read(r._hShadowTiles);
                if (r._contactShadowsActive) b.Read(r._hContactShadows);
                if (r._lightShadowsActive) b.Read(r._hLightShadows);
                if (r._softShadowsActive) b.Read(r._hSoftShadows);
                if (r._gtaoActive) b.Read(r._hGtao);
                if (r._gtaoActive && r._gtaoBentNormal is not null) b.Read(r._hGtaoBentNormal);
                if (r._shadingRateActive) b.Read(r._hShadingRates);
                if (r._fog is not null) b.Read(r._hFog);
                if (r._frameData.MacroShadowTexture != 0) b.Read(r._hMacroShadow);
                b.Read(r._hClusterCounts);
                b.Read(r._hClusterIndices);
                if (r._scene.Decals.Count > 0)
                {
                    b.Read(r._hDecalClusterCounts);
                    b.Read(r._hDecalClusterIndices);
                }
                if (r._scene.Probes.Count > 0)
                {
                    b.Read(r._hProbeClusterCounts);
                    b.Read(r._hProbeClusterIndices);
                }
                if (r._hasOpaqueGeometry)
                {
                    b.Read(r._hPhase1, BufferAccess.Indirect);
                    b.Read(r._hPhase2, BufferAccess.Indirect);
                }
                if (r.RtCacheActive)
                {
                    b.Read(r._hRtCacheKeyLo);
                    b.Read(r._hRtCacheKeyHi);
                    b.Read(r._hRtCacheCells);
                }
                if (r.IndirectGiActive)
                {
                    b.Read(r._hIndirectGi);
                    b.Read(r._hNormalRoughnessResolved);
                }
                if (r._reflections is not null) b.Read(r._hReflections);
            },
            static (cmd, in res, in s) => s.Renderer.OpaqueForward(cmd, res));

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
}
