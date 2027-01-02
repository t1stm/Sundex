using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    private void PrepareSkinning(ICommandList cmd, Scene3DData scene)
    {
        _skinningDispatches.Clear();
        _jointPaletteScratch.Clear();
        if (scene.SkinnedInstances.Count == 0) return;

        foreach (var entry in scene.SkinnedInstances)
        {
            if (entry.VertexCount == 0) continue;
            if (!entry.NeedsSkinning && !entry.PrevPositionStale && entry.HasSkinnedOnce) continue;

            var offset = (uint)_jointPaletteScratch.Count;
            var palette = entry.JointPalette;
            for (var i = 0; i < palette.Length; i++)
                _jointPaletteScratch.Add(palette[i]);

            entry.Asset.EnsureUploaded(cmd);
            _skinningDispatches.Add((entry, offset));
        }

        if (_skinningDispatches.Count == 0) return;
        _jointPaletteBuffer.SetData(CollectionsMarshal.AsSpan(_jointPaletteScratch));
        cmd.SetStorageBuffer(5, _jointPaletteBuffer, writable: false);
    }

    private void DispatchSkinning(ICommandList cmd)
    {
        if (_skinningDispatches.Count == 0) return;
        var pool = _scene.MeshPool;
        cmd.SetComputePipeline(_skinning);
        cmd.SetStorageBuffer(2, pool.PositionBuffer, writable: true);
        cmd.SetStorageBuffer(3, pool.AttributeBuffer, writable: true);
        cmd.SetStorageBuffer(4, pool.PrevPositionBuffer, writable: true);
        cmd.SetStorageBuffer(5, _jointPaletteBuffer, writable: false);

        foreach (var (entry, jointOffset) in _skinningDispatches)
        {
            var asset = entry.Asset;
            cmd.SetStorageBuffer(6, asset.BindPositions, writable: false);
            cmd.SetStorageBuffer(7, asset.BindAttributes, writable: false);
            cmd.SetStorageBuffer(8, asset.Joints, writable: false);
            cmd.SetStorageBuffer(9, asset.Weights, writable: false);
            cmd.PushConstants(new SkinPush
            {
                VertexCount = entry.VertexCount,
                DstFirstVertex = entry.DstFirstVertex,
                JointOffset = jointOffset,
                FirstFrame = entry.HasSkinnedOnce ? 0u : 1u
            });
            cmd.Dispatch(((int)entry.VertexCount + 63) / 64);
            entry.HasSkinnedOnce = true;
            entry.PrevPositionStale = entry.NeedsSkinning;
            entry.NeedsSkinning = false;
        }
    }

    private void CullPrevVisible(ICommandList cmd)
    {
        _culling.ResetLists(cmd);
        _culling.Cull(cmd, CullingPipeline3D.CullPrevVisible, _scene.OpaqueScene, _culling.Opaque, _culling.PrevVisible, _cullCamera);
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
        {
            if ((_drawnCascades & (1u << c)) == 0) continue;
            _culling.Cull(cmd, CullingPipeline3D.CullFrustum, _scene.OpaqueScene, _culling.Opaque, _culling.Cascades[c], _cullCascades[c], (uint)c);
        }
    }

    private void CullNewlyVisible(ICommandList cmd)
    {
        if (!_hasOpaqueGeometry)
            _culling.ResetLists(cmd);
        _culling.Cull(cmd, CullingPipeline3D.CullNewlyVisible, _scene.OpaqueScene, _culling.Opaque, _culling.NewlyVisible, _cullCamera);
        _culling.Cull(cmd, CullingPipeline3D.CullFrustumAndHiZ, _scene.TransparentScene, _culling.TransparentBatches, _culling.Transparent, _cullCamera);
        _culling.ReadStats(cmd);
    }

    private void SortTransparents(ICommandList cmd) =>
        _culling.SortTransparents(cmd, _scene.TransparentScene.InstanceCount);

    private void PrepareCustomGeometry(ICommandList cmd)
    {
        cmd.PushUniforms(8, _frameData);
        foreach (var custom in _scene.CustomGeometry)
            custom.Prepare(cmd, in _customContext);
    }

    private void PrepareCustomForward(ICommandList cmd)
    {
        cmd.PushUniforms(8, _frameData);
        foreach (var custom in _scene.CustomGeometry)
            custom.PrepareForward(cmd, in _customContext);
    }

    private void MaintainRtBlases(ICommandList cmd) =>
        _rtScene!.MaintainBlases(cmd, in _customContext);

    private void BuildRtTlas(ICommandList cmd) =>
        _rtScene!.BuildTlas(cmd, in _customContext, _lightShadowsTraced);

    private void DispatchRtCacheClear(ICommandList cmd) =>
        _rtCache!.DispatchClear(cmd, _scene.Lights.Changes, _frameData.CameraPosNear.Xyz, (uint)_frameIndex);

    private void DispatchRtCacheSparseUpdate(ICommandList cmd, in PassResources res, int pass, int totalPasses)
    {
        var depthTex = res.GetTexture(_hHiZDepth);
        var discreteToggle = _scene.Lights.Changes.HasDiscreteToggle;
        _rtCache!.DispatchSparseUpdate(
            cmd,
            res.GetAccelerationStructure(_hRtTlas),
            res.GetBuffer(_hRtRecords),
            _scene.Materials.Buffer,
            _scene.Lights.BoundsBuffer,
            _scene.Lights.ShadeBuffer,
            _scene.Lights.GridBuffer,
            _atmosphere.SkyLut,
            depthTex,
            res.GetTexture(_hShadow),
            _scene.Lights.Changes,
            in _frameData,
            in _invViewProj,
            (uint)depthTex.Width,
            (uint)depthTex.Height,
            _rtDt / Math.Max(totalPasses, 1),
            (uint)_frameIndex,
            (uint)_rtScene!.RecordCount,
            Atmosphere.Enabled,
            RtUseShadowMapForBounceSun,
            RtCacheDirectLight,
            (uint)pass,
            dropStaleBounce: pass == 0 && discreteToggle,
            forceCoarseDeposit: discreteToggle);
    }

    private bool RtCacheDirectDepositActive =>
        RtCacheDirectLight && _rtCache?.AccumDirect is not null
        && (!RtPathsActive || RtPath.CacheFrom <= Math.Clamp(RtPath.MaxHits, 1u, 16u));

    private void DispatchRtCacheResolve(ICommandList cmd, int pass, int totalPasses)
    {
        var runTombstoneCleanup = pass == totalPasses - 1 && (_frameIndex & 3) == 0;
        _rtCache!.DispatchResolve(
            cmd,
            _scene.Lights.Changes,
            in _frameData,
            _frameData.CameraPosNear.Xyz,
            _rtDt,
            _rtDt / Math.Max(totalPasses, 1),
            (uint)_frameIndex,
            (uint)_rtScene!.RecordCount,
            RtCacheDirectDepositActive,
            RtGiQuality == RtGiQuality.CacheOnly,
            (uint)pass,
            runTombstoneCleanup);
    }

    private void DispatchRtFinalGather(ICommandList cmd, in PassResources res)
    {
        if (RtPathsActive)
        {
            TracePaths(cmd, res);
            return;
        }
        _rtFinalGather!.DispatchFinalGather(
            cmd,
            res.GetAccelerationStructure(_hRtTlas),
            res.GetBuffer(_hRtRecords),
            _scene.Materials.Buffer,
            _scene.Lights.BoundsBuffer,
            _scene.Lights.ShadeBuffer,
            _scene.Lights.GridBuffer,
            _atmosphere.SkyLut,
            res.GetTexture(_hSurfaceDepth),
            res.GetTexture(_hShadow),
            _scene.Lights.Changes,
            _rtCache!,
            in _frameData,
            in _invViewProj,
            in _prevViewProj,
            _rtDt,
            (uint)_frameIndex,
            (uint)_rtScene!.RecordCount,
            Atmosphere.Enabled,
            RtUseShadowMapForBounceSun,
            RtCacheDirectLight,
            GatherDarkness,
            Math.Clamp(RtFinalGatherRayMaxDistance, 8f, 300f));
    }

    private void DispatchRtGatherReuse(ICommandList cmd, in PassResources res)
    {
        _rtFinalGather!.DispatchReuse(
            cmd,
            res.GetAccelerationStructure(_hRtTlas),
            res.GetBuffer(_hRtRecords),
            _scene.Materials.Buffer,
            res.GetTexture(_hSurfaceDepth),
            in _invViewProj,
            _frameData.CameraPosNear,
            (uint)_frameIndex,
            (uint)_rtScene!.RecordCount);
    }

    private void DispatchRtDenoiseTemporal(ICommandList cmd, in PassResources res)
    {
        _rtFinalGather!.DispatchTemporal(
            cmd,
            res.GetTexture(_hGatherDepth),
            _scene.Lights.Changes,
            _rtDt,
            AppliedExposure,
            in _invViewProj,
            in _prevViewProj,
            _frameData.CameraPosNear,
            (uint)_frameIndex,
            _frameData.RtFgFadeEnd + 3f,
            GatherDarkness);
    }

    private void DispatchRtDenoiseAtrous(ICommandList cmd)
    {
        _rtFinalGather!.DispatchAtrous(
            cmd,
            _scene.Lights.Changes,
            _rtDt,
            in _invViewProj,
            in _prevViewProj,
            _frameData.CameraPosNear,
            (uint)_frameIndex,
            GatherDarkness,
            AppliedExposure,
            _scene.Lights.Changes.HasDiscreteToggle);
    }

    private void DispatchRtBilateralUpsample(ICommandList cmd, in PassResources res)
    {
        _rtFinalGather!.DispatchBilateralUpsample(
            cmd,
            res.GetTexture(_hGatherDepth),
            in _invViewProj,
            _frameData.CameraPosNear,
            (uint)_frameIndex,
            _frameData.RtFgFadeEnd + 3f,
            RtCacheActive);
    }

    private void DispatchRtDebug(ICommandList cmd, in PassResources res)
    {
        var dst = res.GetTexture(_hHdrResolved);
        cmd.SetComputePipeline(_rtDebug!);
        cmd.SetAccelerationStructure(0, res.GetAccelerationStructure(_hRtTlas));
        cmd.SetStorageBuffer(1, res.GetBuffer(_hRtRecords), writable: false);
        cmd.SetStorageTexture(2, dst);
        cmd.SetStorageBuffer(3, _scene.Materials.Buffer, writable: false);
        cmd.PushConstants(new RtDebugPush
        {
            InvViewProj = _invViewProj,
            CameraPosNear = _frameData.CameraPosNear,
            Width = (uint)dst.Width,
            Height = (uint)dst.Height,
            Mode = (uint)RtDebugMode,
            RecordCount = (uint)_rtScene!.RecordCount
        });
        cmd.Dispatch((dst.Width + 7) / 8, (dst.Height + 7) / 8);
    }

    // Counts the frames that show the same, for an average over them. 1 starts a new one.
    private void CountStillFrame()
    {
        var recordCount = _rtScene!.RecordCount;
        var lightCount = _scene.Lights.Count;
        var sunDir = _scene.Lights.SunDirection;

        var opaqueChangeVer = _scene.OpaqueScene.ChangeVersion;
        var transparentChangeVer = _scene.TransparentScene.ChangeVersion;
        var reset = _rtPathFrameCount == 0
                    || !MatricesClose(in _unjitteredVP, in _rtPathLastVP)
                    || (sunDir - _rtPathLastSunDir).LengthSquared > 1e-10f
                    || recordCount != _rtPathLastRecordCount
                    || opaqueChangeVer != _rtPathLastOpaqueChangeVersion
                    || transparentChangeVer != _rtPathLastTransparentChangeVersion
                    || lightCount != _rtPathLastLightCount
                    || _frameData.MacroShadowTexture != _rtPathLastMacroShadowTexture;
        if (reset)
        {
            _rtPathFrameCount = 1u;
            _rtPathLastVP = _unjitteredVP;
            _rtPathLastSunDir = sunDir;
            _rtPathLastRecordCount = recordCount;
            _rtPathLastOpaqueChangeVersion = opaqueChangeVer;
            _rtPathLastTransparentChangeVersion = transparentChangeVer;
            _rtPathLastLightCount = lightCount;
            _rtPathLastMacroShadowTexture = _frameData.MacroShadowTexture;
        }
        else
        {
            _rtPathFrameCount++;
        }
    }

    private void DispatchRtPathTracer(ICommandList cmd, in PassResources res)
    {
        var dst = res.GetTexture(_hHdrResolved);
        CountStillFrame();

        cmd.SetComputePipeline(_rtPathTracer!);
        cmd.SetAccelerationStructure(0, res.GetAccelerationStructure(_hRtTlas));
        cmd.SetStorageBuffer(1, res.GetBuffer(_hRtRecords), writable: false);
        cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
        cmd.SetStorageBuffer(3, _scene.Lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(4, _scene.Lights.ShadeBuffer, writable: false);
        cmd.SetTexture(5, _atmosphere.SkyLut, Sampler.LinearMipmapRepeat);
        cmd.SetStorageTexture(6, _rtPathAccum!);
        cmd.SetStorageTexture(7, dst);
        cmd.PushUniforms(8, _frameData);
        cmd.SetStorageBuffer(9, _scene.Lights.GridBuffer, writable: false);
        cmd.PushConstants(new RtPathPush
        {
            InvViewProj = _unjitteredInvViewProj,
            Width = (uint)dst.Width,
            Height = (uint)dst.Height,
            FrameCount = _rtPathFrameCount,
            RecordCount = (uint)_rtScene!.RecordCount,
            AtmosphereEnabled = Atmosphere.Enabled ? 1u : 0u,
            MaxBounces = 4u
        });
        cmd.Dispatch((dst.Width + 7) / 8, (dst.Height + 7) / 8);
    }

    private static bool MatricesClose(in Matrix4 a, in Matrix4 b)
    {
        const float eps = 1e-5f;
        return MathF.Abs(a.M11 - b.M11) <= eps && MathF.Abs(a.M12 - b.M12) <= eps && MathF.Abs(a.M13 - b.M13) <= eps && MathF.Abs(a.M14 - b.M14) <= eps
            && MathF.Abs(a.M21 - b.M21) <= eps && MathF.Abs(a.M22 - b.M22) <= eps && MathF.Abs(a.M23 - b.M23) <= eps && MathF.Abs(a.M24 - b.M24) <= eps
            && MathF.Abs(a.M31 - b.M31) <= eps && MathF.Abs(a.M32 - b.M32) <= eps && MathF.Abs(a.M33 - b.M33) <= eps && MathF.Abs(a.M34 - b.M34) <= eps
            && MathF.Abs(a.M41 - b.M41) <= eps && MathF.Abs(a.M42 - b.M42) <= eps && MathF.Abs(a.M43 - b.M43) <= eps && MathF.Abs(a.M44 - b.M44) <= eps;
    }

    private void DepthPrepass(
        ICommandList cmd,
        GPUTexture depth,
        DrawList list,
        bool clear,
        GPUTexture? resolve = null,
        GPUTexture? normalRoughness = null,
        GPUTexture? normalRoughnessResolve = null)
    {
        var pass = new PassDescription
        {
            Depth = new DepthAttachment(depth, Clear: clear ? 0f : null, Store: true, Resolve: resolve)
        };
        if (normalRoughness is not null)
        {
            var colors = new ColorAttachments();
            colors[0] = new ColorAttachment(normalRoughness, Clear: clear ? Vector4.Zero : null, Resolve: normalRoughnessResolve);
            pass = pass with { Colors = colors, ColorCount = 1 };
        }
        cmd.BeginPass(pass);
        cmd.SetView(_viewProj);
        // The early prepass draws all custom geometry; the late one, only what occlusion culling held back.
        var drawsCustom = _scene.CustomGeometry.Count > 0 && (clear || _customTwoPhase);
        if (drawsCustom)
            cmd.PushUniforms(8, _frameData);
        var depthPipelines = normalRoughness is not null ? _depthNormal : _depth;
        for (var bucket = 0; bucket < 2; bucket++)
            DrawGeometry(cmd, _scene.OpaqueScene, _culling.Opaque, list, bucket, depthPipelines[bucket], NoCascade,
                onlyDepth: normalRoughness is null);
        if (drawsCustom) DrawCustomDepth(cmd, late: !clear);
        cmd.EndPass();
    }

    // With visBuffer, without what goes into the visibility buffer in the same pass.
    private void DrawCustomDepth(ICommandList cmd, bool late, bool visBuffer = false)
    {
        foreach (var custom in _scene.CustomGeometry)
        {
            var inVisBuffer = visBuffer && InVisBuffer(custom);
            if (late) custom.DrawDepthLate(cmd, in _customContext);
            else if (inVisBuffer && !_customTwoPhase) custom.DrawRestDepth(cmd, in _customContext);
            else if (inVisBuffer || !visBuffer || !(_hasVisFallbackDepth && custom.HasVisFallbackDepth))
                custom.DrawDepth(cmd, in _customContext);
        }
    }

    private void ShadowCascade(ICommandList cmd, GPUTexture shadowMap, int cascade)
    {
        cmd.BeginPass(new PassDescription { Depth = new DepthAttachment(shadowMap, Clear: 0f, Store: true, Layer: cascade) });
        cmd.SetView(_cascades.LightViewProjections[cascade]);
        cmd.SetDepthBias(-1.5f, -2.0f);
        if (_scene.CustomGeometry.Count > 0)
            cmd.PushUniforms(8, _frameData);
        for (var bucket = 0; bucket < 2; bucket++)
            DrawGeometry(cmd, _scene.OpaqueScene, _culling.Opaque, _culling.Cascades[cascade], bucket, _shadow[bucket], (uint)cascade, onlyDepth: true);
        if (_scene.CustomGeometry.Count > 0)
        {
            foreach (var custom in _scene.CustomGeometry)
                custom.DrawShadow(cmd, in _customContext, cascade);
        }
        cmd.EndPass();
    }

    private void BuildClusterDepthBounds(ICommandList cmd, GPUTexture depth)
    {
        cmd.SetComputePipeline(_clusterDepthBounds);
        cmd.SetTexture(2, depth, Sampler.NearestClamp);
        cmd.SetStorageBuffer(3, _scene.Lights.ClusterDepthBoundsBuffer, writable: true);
        cmd.PushConstants(new ClusterDepthBoundsPush
        {
            Size = new Vector2i(depth.Width, depth.Height),
            NearPlane = _proj.Z
        });
        cmd.Dispatch(LightTable.ClusterX, LightTable.ClusterY, 1);
    }

    private void ClusterLights(ICommandList cmd)
    {
        var lights = _scene.Lights;
        var decals = _scene.Decals;
        var probes = _scene.Probes;
        cmd.SetComputePipeline(_cluster);
        cmd.SetStorageBuffer(2, lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(4, lights.ClusterCountsBuffer, writable: true);
        cmd.SetStorageBuffer(5, lights.ClusterIndicesBuffer, writable: true);
        cmd.SetStorageBuffer(6, lights.ClusterDepthBoundsBuffer, writable: false);
        cmd.PushUniforms(8, new ClusterExtras
        {
            DecalBoundsAddr = decals.Count > 0 ? decals.BoundsBuffer.DeviceAddress : 0UL,
            DecalCountsAddr = decals.Count > 0 ? decals.ClusterCountsBuffer.DeviceAddress : 0UL,
            DecalIndicesAddr = decals.Count > 0 ? decals.ClusterIndicesBuffer.DeviceAddress : 0UL,
            ProbeBoundsAddr = probes.Count > 0 ? probes.BoundsBuffer.DeviceAddress : 0UL,
            ProbeCountsAddr = probes.Count > 0 ? probes.ClusterCountsBuffer.DeviceAddress : 0UL,
            ProbeIndicesAddr = probes.Count > 0 ? probes.ClusterIndicesBuffer.DeviceAddress : 0UL
        });
        cmd.PushConstants(new ClusterPush
        {
            View = _view,
            Proj = new Vector4(_proj.X, _proj.Y, _proj.Z, _frameData.Cluster.X),
            LightCount = (uint)lights.Count,
            UseDepthBounds = ClustersByDepth ? 1u : 0u,
            DecalCount = (uint)decals.Count,
            ProbeCount = (uint)probes.Count
        });
        cmd.Dispatch((LightTable.TotalClusters + 63) / 64);
    }

    private void SimulateParticles(ICommandList cmd)
    {
        var particles = _scene.Particles!;
        cmd.SetComputePipeline(_particleSim);
        cmd.SetStorageBuffer(2, particles.ParticleBuffer, writable: true);
        cmd.PushConstants(particles.BuildSimPush(_time, _dt, (uint)_frameIndex));
        cmd.Dispatch(particles.Count / ParticleSystem3D.BlockSize);
    }

    private void UpdateSkyLut(ICommandList cmd) =>
        _atmosphere.DispatchSkyLut(cmd, Atmosphere, _scene.Lights);

    private void UpdateVolumetricClouds(ICommandList cmd, in PassResources res) =>
        _atmosphere.DispatchClouds(cmd, Atmosphere, _clipToWorldDirection, _viewProj,
            _customContext.Camera.Position, _scene.Lights, _time, _frameIndex, res.GetTexture(_hHiZDepth), _needsSceneColor);

    // After the visibility buffer's shading, it draws what that leaves out: custom geometry.
    private void OpaqueForward(ICommandList cmd, in PassResources res)
    {
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(res.GetTexture(_hHdr), Clear: VisBufferActive ? null : new Vector4(0, 0, 0, 1));
        // Multisampled, the visibility buffer's pixels already have their motion, which an average would replace (AddVisVelocityPass).
        colors[1] = new ColorAttachment(res.GetTexture(_hVelocity), Clear: VisBufferActive && !Multisampled ? null : Vector4.Zero,
            Resolve: Multisampled && !VisBufferActive ? res.GetTexture(_hVelocityResolved) : null);
        cmd.BeginPass(new PassDescription
        {
            Colors = colors,
            ColorCount = 2,
            Depth = new DepthAttachment(res.GetTexture(_hDepth), Store: true),
            ShadingRate = _shadingRateActive ? res.GetTexture(_hShadingRates) : null
        });
        cmd.SetView(_viewProj);
        BindLighting(cmd, res);
        if (_scene.CustomGeometry.Count > 0)
            cmd.PushUniforms(8, _frameData);
        for (var bucket = VisBufferActive ? 2 : 0; bucket < 2; bucket++)
        {
            DrawGeometry(cmd, _scene.OpaqueScene, _culling.Opaque, _culling.PrevVisible, bucket, _forward[bucket].For(in _customContext), NoCascade);
            DrawGeometry(cmd, _scene.OpaqueScene, _culling.Opaque, _culling.NewlyVisible, bucket, _forward[bucket].For(in _customContext), NoCascade);
        }
        if (_scene.CustomGeometry.Count > 0)
        {
            foreach (var custom in _scene.CustomGeometry)
                if (InVisBuffer(custom)) custom.DrawRestForward(cmd, in _customContext);
                else custom.DrawForward(cmd, in _customContext);
        }
        cmd.EndPass();
    }

    private void DrawSkyPass(ICommandList cmd, in PassResources res)
    {
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(res.GetTexture(_hHdr), Clear: null);
        cmd.BeginPass(new PassDescription
        {
            Colors = colors,
            ColorCount = 1,
            Depth = new DepthAttachment(res.GetTexture(_hDepth), Store: true)
        });
        cmd.SetView(_viewProj);
        DrawSkyAndStars(cmd);
        cmd.EndPass();
    }

    private void OpaqueColorSnapshot(ICommandList cmd, in PassResources res)
    {
        if (_needsSceneColor)
        {
            var hdr = res.GetTexture(_hHdr);
            var opaque = res.GetTexture(_hOpaqueColor);
            if (Multisampled)
            {
                ResolveMsaaHdr(cmd, hdr, opaque);
            }
            else
            {
                cmd.BeginPass(new PassDescription(Target: hdr));
                cmd.CopyFromTarget(new Box2i(0, 0, RenderSize.X, RenderSize.Y), opaque);
                cmd.EndPass();
            }
        }
        if (_needsSceneDepth)
        {
            CopySceneDepth(cmd, res.GetTexture(_hHiZDepth), res.GetTexture(_hSceneDepthCopy));
        }
    }

    private void TransparentParticlesPass(ICommandList cmd, in PassResources res)
    {
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(res.GetTexture(_hHdr), Clear: null);
        cmd.BeginPass(new PassDescription
        {
            Colors = colors,
            ColorCount = 1,
            Depth = new DepthAttachment(res.GetTexture(_hDepth), Store: true)
        });
        cmd.SetView(_viewProj);

        if (!_needsSceneColor && Upscaling)
        {
            cmd.BeginPass(new PassDescription(Target: res.GetTexture(_hHdr)));
            cmd.CopyFromTarget(new Box2i(0, 0, RenderSize.X, RenderSize.Y), res.GetTexture(_hOpaqueColor));
            cmd.EndPass();
        }

        var transparentContext = _customContext with
        {
            SceneColor = _needsSceneColor ? res.GetTexture(_hOpaqueColor) : null,
            SceneDepth = _needsSceneDepth ? res.GetTexture(_hSceneDepthCopy) : null
        };
        DrawTransparentsAndParticles(cmd, res, in transparentContext);
        cmd.EndPass();
    }

    private void SkyTransparentParticles(ICommandList cmd, in PassResources res)
    {
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(res.GetTexture(_hHdr), Clear: null);
        cmd.BeginPass(new PassDescription
        {
            Colors = colors,
            ColorCount = 1,
            Depth = new DepthAttachment(res.GetTexture(_hDepth), Store: true)
        });
        cmd.SetView(_viewProj);
        DrawSkyAndStars(cmd);

        // The upscaler's reactive mask compares the frame before and after transparents. CopyFromTarget reads a
        // pass's Target, not its colour attachments, so a nested pass names the frame as one; ending it resumes this pass.
        if (Upscaling)
        {
            cmd.BeginPass(new PassDescription(Target: res.GetTexture(_hHdr)));
            cmd.CopyFromTarget(new Box2i(0, 0, RenderSize.X, RenderSize.Y), res.GetTexture(_hOpaqueColor));
            cmd.EndPass();
        }

        DrawTransparentsAndParticles(cmd, res, in _customContext);
        cmd.EndPass();
    }

    private void DrawSkyAndStars(ICommandList cmd)
    {
        var sky = SkyUniformsForFrame();
        var night = Atmosphere is { Enabled: true, Celestial: not null } ? _nightSky : null;
        cmd.SetPipeline(_sky);
        cmd.PushUniforms(1, in sky);
        cmd.SetTexture(2, _atmosphere.SkyLut, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(3, _atmosphere.CurrentClouds, Sampler.LinearClamp);
        // Without a night sky the shader never reads these, but they must be bound.
        cmd.SetTexture(4, night?.Moon ?? _atmosphere.SkyLut, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(5, night?.MilkyWay ?? _atmosphere.SkyLut, Sampler.LinearMipmapRepeat);
        cmd.Draw(3);

        if (night is { PointCount: > 0 })
        {
            cmd.SetPipeline(night.Pipeline);
            cmd.PushUniforms(1, in sky);
            cmd.SetTexture(2, _atmosphere.SkyLut, Sampler.LinearMipmapRepeat);
            cmd.SetTexture(3, _atmosphere.CurrentClouds, Sampler.LinearClamp);
            cmd.SetStorageBuffer(6, night.Stars, writable: false);
            cmd.Draw(night.PointCount * 6);
        }
    }

    private void DrawTransparentsAndParticles(ICommandList cmd, in PassResources res, in Render3DContext customContext)
    {
        var batches = _culling.TransparentBatches;
        var hasCustom = _scene.CustomGeometry.Count > 0;
        if (batches.BatchCount > 0 || hasCustom)
        {
            if (RtReflectionsActive)
            {
                cmd.SetPipeline(_transparentRt ??= new Pipeline(new PipelineDescription(_shaders.TransparentRt, [], BlendMode.Alpha)
                {
                    Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual)
                }));
                BindReflections(cmd, res);
            }
            else cmd.SetPipeline(_transparent.For(_scene, SimpleShading, Upscaling));
            BindLighting(cmd, res);
            // Transparents sample the Phase 5 world-space cache rather than opaque screen-space final gather,
            // and aren't in the depth prepass that contact shadows and ambient occlusion were built from.
            var transparentFrame = _frameData;
            transparentFrame.RtGiFlags &= ~30u;
            transparentFrame.ContactShadowTexture = 0u;
            transparentFrame.AmbientOcclusionTexture = 0u;
            transparentFrame.BentNormalTexture = 0u;
            transparentFrame.RtReflectionTex = 0u;
            cmd.PushUniforms(8, transparentFrame);

            if (batches.BatchCount > 0 && _scene.TransparentScene.InstanceCount > 0)
            {
                cmd.PushUniforms(9, Geometry(_scene.TransparentScene, batches, _culling.Transparent));
                cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
                cmd.PushConstants(new DrawPush { FirstBatch = 0u, Cascade = NoCascade });
                cmd.SetIndexBuffer(_scene.MeshPool.IndexBuffer);
                cmd.DrawIndexedIndirectCount(
                    _culling.Transparent.Commands!, 0,
                    _culling.Transparent.Counters!, 0,
                    _scene.TransparentScene.InstanceCount);
            }

            if (hasCustom)
            {
                foreach (var custom in _scene.CustomGeometry)
                    custom.DrawTransparent(cmd, in customContext);
            }
        }

        if (_scene.Particles is { } particles)
        {
            cmd.SetPipeline(_particles);
            cmd.PushConstants(new ParticleSystem3D.DrawPush
            {
                Particles = particles.ParticleBuffer.DeviceAddress,
                Count = (uint)particles.Count,
                Right = new Vector4(_cameraRight, particles.Size),
                Up = new Vector4(_cameraUp, 0f),
                Color = new Vector4(particles.Color, particles.Intensity)
            });
            cmd.Draw(particles.Count * 6);
        }
    }

    /// <summary>The moon disc's mean radiance over the moonlight it casts: far below the real ratio, so maria show.</summary>
    private const float MoonDiscScale = 40f;

    /// <summary>Earthshine on the moon's dark side over the sun's radiance.</summary>
    private const float EarthshineFraction = 0.012f;

    /// <summary>The sky pass's and the stars' uniforms. Without a celestial sky, the sun disc follows the scene's sun light.</summary>
    private SkyUniforms SkyUniformsForFrame()
    {
        var lights = _scene.Lights;
        var u = new SkyUniforms
        {
            ClipToWorldDirection = _clipToWorldDirection,
            SunDirEnabled = new Vector4(lights.SunDirection, Atmosphere.Enabled ? 1f : 0f),
            SunColorInt = new Vector4(lights.SunColor, lights.SunIntensity),
            Screen = new Vector4(0f, 0f, 0f, FogTexture)
        };
        if (Atmosphere.Celestial is not { } celestial || _nightSky is not { } night) return u;

        var sun = celestial.SunRadiance * CelestialSky.Transmittance(-celestial.SunDirection);
        var sunIntensity = MathF.Max(sun.X, MathF.Max(sun.Y, sun.Z));
        var moonAir = CelestialSky.Transmittance(-celestial.MoonDirection);
        var rotation = celestial.StarRotation;
        u.SunDirEnabled = new Vector4(celestial.SunDirection, u.SunDirEnabled.W);
        u.SunColorInt = sunIntensity > 0f ? new Vector4(sun / sunIntensity, sunIntensity) : Vector4.Zero;
        u.MoonDirCelestial = new Vector4(celestial.MoonDirection, 1f);
        u.MoonRadiance = new Vector4(celestial.MoonRadiance * moonAir * (MoonDiscScale / night.MoonMeanAlbedo),
            Luminance(celestial.SunRadiance) * Luminance(moonAir) * (EarthshineFraction / night.MoonMeanAlbedo));
        u.StarRow0 = new Vector4(rotation.Row0, celestial.NightSkyBrightness);
        u.StarRow1 = new Vector4(rotation.Row1, MathF.Max(Luminance(AtmosphereSystem.NightSkyFloor) * Atmosphere.SkyIntensity, 1e-6f));
        u.StarRow2 = new Vector4(rotation.Row2, _time);
        u.Screen = new Vector4(RenderSize.X, RenderSize.Y, 2f / (_proj.Y * RenderSize.Y), FogTexture);
        return u;
    }

    private static float Luminance(Vector3 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    private void BindLighting(ICommandList cmd, in PassResources res)
    {
        var lights = _scene.Lights;
        cmd.SetStorageBuffer(3, lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(4, lights.ShadeBuffer, writable: false);
        cmd.SetStorageBuffer(5, lights.ClusterCountsBuffer, writable: false);
        cmd.SetStorageBuffer(6, lights.ClusterIndicesBuffer, writable: false);
        cmd.SetTexture(7, res.GetTexture(_hShadow), Sampler.ShadowCompare);
    }

    private void DrawGeometry(ICommandList cmd, GpuScene scene, SceneBatches batches, DrawList list, int bucket, Pipeline pipeline, uint cascade,
        bool onlyDepth = false)
    {
        var (first, count) = batches.Buckets[bucket];
        if (count == 0 || list.Commands is null) return;

        cmd.SetPipeline(pipeline);
        cmd.PushUniforms(8, _frameData);
        cmd.PushUniforms(9, Geometry(scene, batches, list));
        cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
        if (_culling.MeshShaders)
        {
            cmd.PushConstants(new DrawPush { FirstBatch = (uint)(batches.BatchCount + first), Cascade = cascade });
            cmd.DrawMeshTasksIndirectCount(list.Commands, first * SceneBatches.MeshCommandWords * sizeof(uint),
                list.Counters!, (batches.BatchCount * 2 + bucket) * sizeof(uint), count);
        }
        else
        {
            cmd.PushConstants(new DrawPush { FirstBatch = (uint)first, Cascade = cascade });
            cmd.SetIndexBuffer(onlyDepth ? _scene.MeshPool.DepthIndexBuffer : _scene.MeshPool.IndexBuffer);
            cmd.DrawIndexedIndirectCount(list.Commands, first * SceneBatches.VertexCommandWords * sizeof(uint),
                list.Counters!, (batches.BatchCount * 2 + bucket) * sizeof(uint), count);
        }
    }

    private GeometryData Geometry(GpuScene scene, SceneBatches batches, DrawList list)
    {
        var pool = _scene.MeshPool;
        return new GeometryData
        {
            Positions = pool.PositionBuffer.DeviceAddress,
            Attributes = pool.AttributeBuffer.DeviceAddress,
            Transforms = scene.TransformBuffer.DeviceAddress,
            PrevTransforms = scene.PrevTransformBuffer.DeviceAddress,
            MaterialIndices = scene.MaterialIndexBuffer.DeviceAddress,
            InstanceIds = list.InstanceIds!.DeviceAddress,
            Meshlets = pool.MeshletBuffer.DeviceAddress,
            MeshletVertices = pool.MeshletVertexBuffer.DeviceAddress,
            MeshletTriangles = pool.MeshletTriangleBuffer.DeviceAddress,
            Batches = batches.Batches.DeviceAddress,
            Counters = list.Counters!.DeviceAddress,
            PrevPositions = pool.PrevPositionBuffer.DeviceAddress,
            MeshletMorphs = pool.MeshletMorphBuffer.DeviceAddress
        };
    }
}
