using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    /// <summary>
    ///     Ray-traced reflections on smooth surfaces, such as water, window glass and polished metal. They need
    ///     <see cref="RtGiQuality" /> on, as they trace the same scene, and on opaque surfaces a final gather too.
    /// </summary>
    public bool RtReflections { get; set; } = true;

    [StructLayout(LayoutKind.Sequential)]
    private struct ReflectionPush
    {
        public Matrix4 InvViewProj;
        public Vector4 CameraPos;
        public uint Width, Height;
        public uint Glossy;
    }

    private Pipeline? _transparentRt;
    private ComputePipeline? _reflectionsPipeline;
    private GPUTexture? _reflections; // on opaque surfaces (r3d_rt_reflections or ssr)
    private TextureHandle _hReflections;

    private bool RtReflectionsActive => RtReflections && RtCacheActive;

    private void PrepareReflections(int width, int height)
    {
        var active = RtReflectionsActive && RtFinalGatherActive || SsrActive;
        if (_reflections is not null && active && _reflections.Width == width && _reflections.Height == height)
            return;
        _reflections?.Dispose();
        _reflections = null;
        if (!active) return;
        _reflections = new GPUTexture
        {
            Width = width,
            Height = height,
            Format = TextureFormat.Rgba16Float,
            Usage = TextureUsage.Storage | TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };
        _device.RegisterBindless(_reflections);
    }

    private void AddReflectionsPass(PassState state)
    {
        if (_reflections is null) return;
        if (SsrActive)
        {
            AddScreenSpaceReflectionsPass(state);
            return;
        }
        _hReflections = _graph.Import(_reflections);
        _graph.AddPass("RT_Reflections", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                r.ReadReflectedScene(ref b);
                b.Read(r._hShadow);
                if (r._frameData.MacroShadowTexture != 0) b.Read(r._hMacroShadow);
                b.Read(r._hSurfaceDepth);
                b.Read(r._hNormalRoughnessResolved);
                b.Read(r._hRtCacheKeyLo);
                b.Read(r._hRtCacheKeyHi);
                b.Read(r._hRtCacheCells);
                b.Color(r._hReflections);
            },
            static (cmd, in res, in s) => s.Renderer.TraceReflections(cmd, res));
        AddGlossyReflectionsPass(state);
    }

    private void ReadReflectedScene(ref PassBuilder b)
    {
        b.Read(_hRtTlas);
        b.Read(_hRtRecords, BufferAccess.Storage);
    }

    /// <summary>Binds what r3d_rt_reflection.slang reads, at bindings 20 to 28 of the pipeline that is set.</summary>
    private void BindReflections(ICommandList cmd, in PassResources res)
    {
        var lights = _scene.Lights;
        cmd.SetAccelerationStructure(20, res.GetAccelerationStructure(_hRtTlas));
        cmd.SetStorageBuffer(21, res.GetBuffer(_hRtRecords), writable: false);
        cmd.SetStorageBuffer(22, _scene.Materials.Buffer, writable: false);
        cmd.SetStorageBuffer(23, lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(24, lights.ShadeBuffer, writable: false);
        cmd.SetStorageBuffer(25, lights.GridBuffer, writable: false);
        cmd.SetTexture(26, res.GetTexture(_hShadow), Sampler.ShadowCompare);
        cmd.SetTexture(27, _atmosphere.SkyLut, Sampler.LinearMipmapRepeat);
        cmd.PushUniforms(28, in _frameData);
    }

    private void TraceReflections(ICommandList cmd, in PassResources res)
    {
        var output = res.GetTexture(_hReflections);
        cmd.SetComputePipeline(_reflectionsPipeline ??= new ComputePipeline(_shaders.RtReflections));
        cmd.SetTexture(2, res.GetTexture(_hSurfaceDepth), Sampler.NearestClamp);
        cmd.SetTexture(3, res.GetTexture(_hNormalRoughnessResolved), Sampler.NearestClamp);
        cmd.SetStorageTexture(4, output);
        BindReflections(cmd, res);
        cmd.PushConstants(new ReflectionPush
        {
            InvViewProj = _invViewProj,
            CameraPos = _frameData.CameraPosNear,
            Width = (uint)output.Width,
            Height = (uint)output.Height,
            Glossy = RtGlossyActive ? 1u : 0u
        });
        cmd.Dispatch((output.Width + 7) / 8, (output.Height + 7) / 8);
    }
}
