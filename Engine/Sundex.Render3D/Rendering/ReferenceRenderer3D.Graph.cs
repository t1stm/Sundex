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
        const TextureUsage depthUsage = TextureUsage.DepthTarget | TextureUsage.Sampled;
        _hDepth = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Depth32Float, depthUsage, Samples));
        _hHdr = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rgba16Float, Samples: Samples));
        _hVelocityResolved = _graph.Import(LastVelocityTexture!);
        // Multisampled depth resolves to a single sample for Hi-Z, and colour to one for post-processing.
        _hHiZDepth = Multisampled ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Depth32Float, depthUsage)) : _hDepth;
        _hHdrResolved = Multisampled ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rgba16Float)) : _hHdr;
        _hVelocity = Multisampled
            ? _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rg16Float, Samples: Samples))
            : _hVelocityResolved;
        _hShadow = _graph.Import(_cascades.ShadowMapArray);
        for (var i = 0; i < BloomLevels; i++)
            _hBloom[i] = _graph.CreateTexture(new TransientTexture(Math.Max(1, width >> (i + 1)), Math.Max(1, height >> (i + 1)), TextureFormat.Rgba16Float));
        _hClusterCounts = _graph.Import(scene.Lights.ClusterCountsBuffer);
        _hClusterIndices = _graph.Import(scene.Lights.ClusterIndicesBuffer);
        _hParticles = scene.Particles is null ? default : _graph.Import(scene.Particles.ParticleBuffer);
        _hPhase1 = _graph.Import(_culling.Phase1.Commands!);
        _hPhase2 = _graph.Import(_culling.Phase2.Commands!);
        _hTransparent = _graph.Import(_culling.Transparent.Commands!);
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
            _hCascades[c] = _graph.Import(_culling.Cascades[c].Commands!);

        var state = new PassState(this, 0);
        var computeQueue = UseAsyncCompute ? PassQueue.AsyncCompute : PassQueue.Graphics;

        _graph.AddPass("CullPhase1", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Write(r._hPhase1);
                b.Write(r._hPhase2);
                b.Write(r._hTransparent);
                foreach (var h in r._hCascades) b.Write(h);
            },
            static (cmd, in _, in s) => s.Renderer.CullPhase1(cmd));

        if (scene.CustomGeometry.Count > 0)
        {
            _graph.AddPass("CustomPrepare", state,
                static (ref b, in _) => b.SideEffects(),
                static (cmd, in _, in s) => s.Renderer.PrepareCustomGeometry(cmd));
        }

        _graph.AddPass("DepthPrepass1", state,
            static (ref b, in s) =>
            {
                b.Depth(s.Renderer._hDepth, clear: 0f);
                if (s.Renderer.Multisampled) b.Depth(s.Renderer._hHiZDepth);
                b.Read(s.Renderer._hPhase1, BufferAccess.Indirect);
            },
            static (cmd, in res, in s) =>
            {
                var r = s.Renderer;
                var resolve = r.Multisampled ? res.GetTexture(r._hHiZDepth) : null;
                r.DepthPrepass(cmd, res.GetTexture(r._hDepth), r._culling.Phase1, clear: true, resolve);
            });

        _graph.AddPass("HiZBuild", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hHiZDepth);
                b.SideEffects();
            },
            static (cmd, in res, in s) =>
                s.Renderer._culling.BuildHiZ(cmd, res.GetTexture(s.Renderer._hHiZDepth)));

        _graph.AddPass("CullPhase2", state,
            static (ref b, in s) =>
            {
                b.Write(s.Renderer._hPhase2);
                b.Write(s.Renderer._hTransparent);
            },
            static (cmd, in _, in s) => s.Renderer.CullPhase2(cmd));

        _graph.AddPass("DepthPrepass2", state,
            static (ref b, in s) =>
            {
                b.Depth(s.Renderer._hDepth);
                b.Read(s.Renderer._hPhase2, BufferAccess.Indirect);
            },
            static (cmd, in res, in s) =>
                s.Renderer.DepthPrepass(cmd, res.GetTexture(s.Renderer._hDepth), s.Renderer._culling.Phase2, clear: false));

        _graph.AddPass("ClusterLights", computeQueue, state,
            static (ref b, in s) =>
            {
                b.Write(s.Renderer._hClusterCounts);
                b.Write(s.Renderer._hClusterIndices);
            },
            static (cmd, in _, in s) => s.Renderer.ClusterLights(cmd));

        // The shadow map is allocated on the first frame, so parallel recording starts on the second.
        var parallel = UseParallelShadows && _frameIndex > 1;
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
        {
            _graph.AddPass(CascadePassNames[c], new PassState(this, parallel ? c | 0x100 : c),
                static (ref b, in s) =>
                {
                    b.Depth(s.Renderer._hShadow, clear: 0f);
                    b.Read(s.Renderer._hCascades[s.Index & 0xFF], BufferAccess.Indirect);
                    if ((s.Index & 0x100) != 0) b.Parallel();
                },
                static (cmd, in res, in s) =>
                    s.Renderer.ShadowCascade(cmd, res.GetTexture(s.Renderer._hShadow), s.Index & 0xFF));
        }

        if (scene.Particles is not null)
        {
            _graph.AddPass("ParticleSim", computeQueue, state,
                static (ref b, in s) => b.Write(s.Renderer._hParticles),
                static (cmd, in _, in s) => s.Renderer.SimulateParticles(cmd));
        }

        if (Atmosphere.Enabled)
        {
            _graph.AddPass("SkyLut", state,
                static (ref b, in _) => b.SideEffects(),
                static (cmd, in _, in s) => s.Renderer.UpdateSkyLut(cmd));

            _graph.AddPass("VolumetricClouds", state,
                static (ref b, in _) => b.SideEffects(),
                static (cmd, in _, in s) => s.Renderer.UpdateVolumetricClouds(cmd));
        }

        _graph.AddPass("OpaqueForward", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Color(r._hHdr, new Vector4(0, 0, 0, 1));
                b.Color(r._hVelocity, Vector4.Zero);
                if (r.Multisampled) b.Color(r._hVelocityResolved);
                b.Depth(r._hDepth, readOnly: true);
                b.Read(r._hShadow);
                b.Read(r._hClusterCounts);
                b.Read(r._hClusterIndices);
                b.Read(r._hPhase1, BufferAccess.Indirect);
                b.Read(r._hPhase2, BufferAccess.Indirect);
            },
            static (cmd, in res, in s) => s.Renderer.OpaqueForward(cmd, res));

        _graph.AddPass("SkyTransparentParticles", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Color(r._hHdr);
                if (r.Multisampled) b.Color(r._hHdrResolved);
                b.Depth(r._hDepth, readOnly: true);
                b.Read(r._hShadow);
                b.Read(r._hClusterCounts);
                b.Read(r._hClusterIndices);
                b.Read(r._hTransparent, BufferAccess.Indirect);
                if (r._scene.Particles is not null) b.Read(r._hParticles);
            },
            static (cmd, in res, in s) => s.Renderer.SkyTransparentParticles(cmd, res));

        _graph.AddPass("Bloom", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hHdrResolved);
                foreach (var h in s.Renderer._hBloom) b.Color(h, Vector4.Zero);
            },
            static (cmd, in res, in s) => s.Renderer.Bloom(cmd, res));

        _graph.AddPass("Tonemap", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hHdrResolved);
                b.Read(s.Renderer._hBloom[0]);
                b.SideEffects();
            },
            static (cmd, in res, in s) => s.Renderer.Tonemap(cmd, res));
    }
}
