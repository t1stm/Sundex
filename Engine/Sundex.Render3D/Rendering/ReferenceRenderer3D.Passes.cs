using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    private void CullPhase1(ICommandList cmd)
    {
        _culling.ResetLists(cmd);
        _culling.Cull(cmd, CullingPipeline3D.CullPhase1, _scene.OpaqueScene, _culling.Opaque, _culling.Phase1, _cullCamera);
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
            _culling.Cull(cmd, CullingPipeline3D.CullFrustum, _scene.OpaqueScene, _culling.Opaque, _culling.Cascades[c], _cullCascades[c]);
    }

    private void CullPhase2(ICommandList cmd)
    {
        _culling.Cull(cmd, CullingPipeline3D.CullPhase2, _scene.OpaqueScene, _culling.Opaque, _culling.Phase2, _cullCamera);
        _culling.Cull(cmd, CullingPipeline3D.CullFrustumAndHiZ, _scene.TransparentScene, _culling.TransparentBatches, _culling.Transparent, _cullCamera);
        _culling.ReadStats(cmd);
    }

    private void PrepareCustomGeometry(ICommandList cmd)
    {
        foreach (var custom in _scene.CustomGeometry)
            custom.Prepare(cmd, in _customContext);
    }

    private void DepthPrepass(ICommandList cmd, GPUTexture depth, DrawList list, bool clear, GPUTexture? resolve = null)
    {
        cmd.BeginPass(new PassDescription { Depth = new DepthAttachment(depth, Clear: clear ? 0f : null, Store: true, Resolve: resolve) });
        cmd.SetView(_viewProj);
        if (clear && _scene.CustomGeometry.Count > 0)
            cmd.PushUniforms(8, _frameData);
        for (var bucket = 0; bucket < 2; bucket++)
            DrawGeometry(cmd, _scene.OpaqueScene, _culling.Opaque, list, bucket, _depth[bucket], NoCascade);
        if (clear && _scene.CustomGeometry.Count > 0)
        {
            foreach (var custom in _scene.CustomGeometry)
                custom.DrawDepth(cmd, in _customContext);
        }
        cmd.EndPass();
    }

    private void ShadowCascade(ICommandList cmd, GPUTexture shadowMap, int cascade)
    {
        cmd.BeginPass(new PassDescription { Depth = new DepthAttachment(shadowMap, Clear: 0f, Store: true, Layer: cascade) });
        cmd.SetView(_cascades.LightViewProjections[cascade]);
        cmd.SetDepthBias(-1.5f, -2.0f);
        if (_scene.CustomGeometry.Count > 0)
            cmd.PushUniforms(8, _frameData);
        for (var bucket = 0; bucket < 2; bucket++)
            DrawGeometry(cmd, _scene.OpaqueScene, _culling.Opaque, _culling.Cascades[cascade], bucket, _shadow[bucket], (uint)cascade);
        if (_scene.CustomGeometry.Count > 0)
        {
            foreach (var custom in _scene.CustomGeometry)
                custom.DrawShadow(cmd, in _customContext, cascade);
        }
        cmd.EndPass();
    }

    private void ClusterLights(ICommandList cmd)
    {
        var lights = _scene.Lights;
        cmd.SetComputePipeline(_cluster);
        cmd.SetStorageBuffer(2, lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(4, lights.ClusterCountsBuffer, writable: true);
        cmd.SetStorageBuffer(5, lights.ClusterIndicesBuffer, writable: true);
        cmd.PushConstants(new ClusterPush
        {
            View = _view,
            Proj = new Vector4(_proj.X, _proj.Y, _proj.Z, _frameData.Cluster.X),
            LightCount = (uint)lights.Count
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
        _atmosphere.DispatchSkyLut(cmd, Atmosphere, _invViewProj, _prevUnjitteredVP,
            _customContext.Camera.Position, _scene.Lights, _time, _frameIndex);

    private void UpdateVolumetricClouds(ICommandList cmd) =>
        _atmosphere.DispatchClouds(cmd, Atmosphere, _invViewProj, _prevUnjitteredVP,
            _customContext.Camera.Position, _scene.Lights, _time, _frameIndex);

    private void OpaqueForward(ICommandList cmd, in PassResources res)
    {
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(res.GetTexture(_hHdr), Clear: new Vector4(0, 0, 0, 1));
        colors[1] = new ColorAttachment(res.GetTexture(_hVelocity), Clear: Vector4.Zero,
            Resolve: Multisampled ? res.GetTexture(_hVelocityResolved) : null);
        cmd.BeginPass(new PassDescription
        {
            Colors = colors,
            ColorCount = 2,
            Depth = new DepthAttachment(res.GetTexture(_hDepth), Store: true)
        });
        cmd.SetView(_viewProj);
        BindLighting(cmd, res);
        if (_scene.CustomGeometry.Count > 0)
            cmd.PushUniforms(8, _frameData);
        for (var bucket = 0; bucket < 2; bucket++)
        {
            DrawGeometry(cmd, _scene.OpaqueScene, _culling.Opaque, _culling.Phase1, bucket, _forward[bucket], NoCascade);
            DrawGeometry(cmd, _scene.OpaqueScene, _culling.Opaque, _culling.Phase2, bucket, _forward[bucket], NoCascade);
        }
        if (_scene.CustomGeometry.Count > 0)
        {
            foreach (var custom in _scene.CustomGeometry)
                custom.DrawForward(cmd, in _customContext);
        }
        cmd.EndPass();
    }

    private void SkyTransparentParticles(ICommandList cmd, in PassResources res)
    {
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(res.GetTexture(_hHdr), Clear: null,
            Resolve: Multisampled ? res.GetTexture(_hHdrResolved) : null);
        cmd.BeginPass(new PassDescription
        {
            Colors = colors,
            ColorCount = 1,
            Depth = new DepthAttachment(res.GetTexture(_hDepth), Store: true)
        });
        cmd.SetView(_viewProj);
        cmd.SetPipeline(_sky);
        cmd.SetTexture(2, _atmosphere.SkyLut, Sampler.LinearClamp);
        cmd.SetTexture(3, _atmosphere.CurrentClouds, Sampler.LinearClamp);
        cmd.PushConstants(new SkyPush
        {
            InvViewProj = _invViewProj,
            SunDirEnabled = new Vector4(_scene.Lights.SunDirection, Atmosphere.Enabled ? 1f : 0f),
            SunColorInt = new Vector4(_scene.Lights.SunColor, _scene.Lights.SunIntensity)
        });
        cmd.Draw(3);

        var batches = _culling.TransparentBatches;
        if (batches.BatchCount > 0)
        {
            var (first, count) = batches.Buckets[0];
            cmd.SetPipeline(_transparent);
            BindLighting(cmd, res);
            cmd.PushUniforms(8, _frameData);
            cmd.PushUniforms(9, Geometry(_scene.TransparentScene, batches, _culling.Transparent));
            cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
            cmd.PushConstants(new DrawPush { FirstBatch = (uint)first, Cascade = NoCascade });
            cmd.SetIndexBuffer(_scene.MeshPool.IndexBuffer);
            // ponytail: unsorted, so overlapping panes blend in instance order; sort or use OIT if scenes need it.
            cmd.DrawIndexedIndirectCount(_culling.Transparent.Commands!, first * SceneBatches.VertexCommandWords * sizeof(uint),
                batches.BucketCounts, 0, count);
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
        cmd.EndPass();
    }

    private void BindLighting(ICommandList cmd, in PassResources res)
    {
        var lights = _scene.Lights;
        cmd.SetStorageBuffer(3, lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(4, lights.ShadeBuffer, writable: false);
        cmd.SetStorageBuffer(5, lights.ClusterCountsBuffer, writable: false);
        cmd.SetStorageBuffer(6, lights.ClusterIndicesBuffer, writable: false);
        cmd.SetTexture(7, res.GetTexture(_hShadow), Sampler.ShadowCompare);
    }

    private void DrawGeometry(ICommandList cmd, GpuScene scene, SceneBatches batches, DrawList list, int bucket, Pipeline pipeline, uint cascade)
    {
        var (first, count) = batches.Buckets[bucket];
        if (count == 0 || list.Commands is null) return;

        cmd.SetPipeline(pipeline);
        cmd.PushUniforms(8, _frameData);
        cmd.PushUniforms(9, Geometry(scene, batches, list));
        cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
        cmd.PushConstants(new DrawPush { FirstBatch = (uint)first, Cascade = cascade });
        if (_culling.MeshShaders)
        {
            cmd.DrawMeshTasksIndirectCount(list.Commands, first * SceneBatches.MeshCommandWords * sizeof(uint),
                batches.BucketCounts, bucket * sizeof(uint), count);
        }
        else
        {
            cmd.SetIndexBuffer(_scene.MeshPool.IndexBuffer);
            cmd.DrawIndexedIndirectCount(list.Commands, first * SceneBatches.VertexCommandWords * sizeof(uint),
                batches.BucketCounts, bucket * sizeof(uint), count);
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
            Counters = list.Counters!.DeviceAddress
        };
    }
}
