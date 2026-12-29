using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    /// <summary>
    ///     Traces blurred reflections on surfaces that are smooth but no mirrors, such as wet roads and varnished wood. Needs
    ///     <see cref="RtReflections" /> and a final gather.
    /// </summary>
    public bool RtGlossyReflections { get; set; }

    private const float GlossyHistorySeconds = 0.27f;
    private const float GlossyMaxHistory = 48f; // frames

    [StructLayout(LayoutKind.Sequential)]
    private struct GlossyPush
    {
        public Matrix4 InvViewProj;
        public Vector4 CameraPos;
        public Vector2i FullSize;
        public Vector2i TraceSize;
        public uint FrameIndex;
        public uint HalfRes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GlossyTemporalInfo
    {
        public Matrix4 InvViewProj;
        public Matrix4 PrevViewProj;
        public Matrix4 PrevInvViewProj;
        public Vector4 CameraPos; // w = the angle of a full pixel, in radians
        public Vector2i FullSize;
        public Vector2i TraceSize;
        public uint FrameIndex;
        public uint PrevFrameIndex;
        public uint HalfRes;
        public uint HistoryValid;
        public float MaxHistory;
        public float DeltaTime;
        public float InvExposure;
        public uint Pad;
    }

    private ComputePipeline? _glossyPipeline, _glossyTemporalPipeline, _glossyResolvePipeline, _glossyResolveIndirectPipeline;
    private GPUTexture? _glossyRaw;
    private readonly GPUTexture?[] _glossyColor = new GPUTexture?[2];
    private readonly GPUTexture?[] _glossyMoments = new GPUTexture?[2];
    private readonly GPUTexture?[] _glossyDepthNormal = new GPUTexture?[2];
    private readonly GpuOnlyBuffer?[] _glossyActiveTiles = new GpuOnlyBuffer?[2];
    private int _glossySlot;
    private int _glossyFrame = -2; // the last one with a history
    private Matrix4 _glossyPrevInvViewProj;

    private bool RtGlossyActive => RtGlossyReflections && RtReflectionsActive && RtFinalGatherActive;

    // At the final gather's size, whose filter textures it borrows.
    private void PrepareGlossyReflections()
    {
        if (!RtGlossyActive || _rtFinalGather is not { TraceWidth: > 0 } gather)
        {
            DisposeGlossyReflections();
            return;
        }
        var (width, height) = (gather.TraceWidth, gather.TraceHeight);
        if (_glossyRaw is { } raw && raw.Width == width && raw.Height == height) return;
        DisposeGlossyReflections();
        _glossyRaw = RtFinalGather.CreateStorageTexture(width, height, TextureFormat.Rgba16Float);
        var tileCount = ((width + 7) / 8) * ((height + 7) / 8);
        for (var i = 0; i < 2; i++)
        {
            _glossyColor[i] = RtFinalGather.CreateStorageTexture(width, height, TextureFormat.Rgba16Float);
            _glossyMoments[i] = RtFinalGather.CreateStorageTexture(width, height, TextureFormat.Rgba16Float);
            _glossyDepthNormal[i] = RtFinalGather.CreateStorageTexture(width, height, TextureFormat.Rg32Uint);
            _glossyActiveTiles[i] = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, (4 + tileCount) * sizeof(uint));
        }
    }

    private void AddGlossyReflectionsPass(PassState state)
    {
        if (_glossyRaw is null) return;
        _graph.AddPass("RT_GlossyReflections", state,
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
                b.SideEffects();
            },
            static (cmd, in res, in s) => s.Renderer.TraceGlossyReflections(cmd, res));
    }

    private void TraceGlossyReflections(ICommandList cmd, in PassResources res)
    {
        var gather = _rtFinalGather!;
        var depth = res.GetTexture(_hSurfaceDepth);
        var normals = res.GetTexture(_hNormalRoughnessResolved);
        var previous = _glossySlot;
        _glossySlot ^= 1;
        var (color, moments, depthNormal, activeTiles) =
            (_glossyColor[_glossySlot]!, _glossyMoments[_glossySlot]!, _glossyDepthNormal[_glossySlot]!, _glossyActiveTiles[_glossySlot]!);
        var groupsX = (gather.TraceWidth + 7) / 8;
        var groupsY = (gather.TraceHeight + 7) / 8;
        var push = new GlossyPush
        {
            InvViewProj = _invViewProj,
            CameraPos = _frameData.CameraPosNear,
            FullSize = new Vector2i(gather.FullWidth, gather.FullHeight),
            TraceSize = new Vector2i(gather.TraceWidth, gather.TraceHeight),
            FrameIndex = (uint)_frameIndex,
            HalfRes = gather.HalfRes ? 1u : 0u
        };

        // Initialize indirect dispatch args to (1, 1, 1) and active tile count to 0 so 0-tile frames stay RADV-safe.
        cmd.FillBuffer(activeTiles, 0, 3 * sizeof(uint), 1u);
        cmd.FillBuffer(activeTiles, 3 * sizeof(uint), sizeof(uint), 0u);

        cmd.SetComputePipeline(_glossyPipeline ??= new ComputePipeline(_shaders.RtGlossy));
        cmd.SetTexture(2, depth, Sampler.NearestClamp);
        cmd.SetTexture(3, normals, Sampler.NearestClamp);
        cmd.SetStorageTexture(4, _glossyRaw!);
        cmd.SetStorageTexture(5, depthNormal);
        cmd.SetStorageBuffer(6, activeTiles, writable: true);
        BindReflections(cmd, res);
        cmd.PushConstants(push);
        cmd.Dispatch(groupsX, groupsY);

        cmd.SetComputePipeline(_glossyTemporalPipeline ??= new ComputePipeline(_shaders.RtGlossyTemporal));
        cmd.PushUniforms(1, new GlossyTemporalInfo
        {
            InvViewProj = _invViewProj,
            PrevViewProj = _prevViewProj,
            PrevInvViewProj = _glossyPrevInvViewProj,
            CameraPos = new Vector4(_frameData.CameraPosNear.Xyz, 2f / (gather.FullHeight * _frameData.ScreenProj.W)),
            FullSize = push.FullSize,
            TraceSize = push.TraceSize,
            FrameIndex = push.FrameIndex,
            PrevFrameIndex = push.FrameIndex - 1u,
            HalfRes = push.HalfRes,
            HistoryValid = _glossyFrame == _frameIndex - 1 ? 1u : 0u,
            MaxHistory = MathF.Min(1f / RtRadianceCache.SettledAlpha(_rtDt, GlossyHistorySeconds), GlossyMaxHistory),
            DeltaTime = _rtDt,
            InvExposure = 1f / MathF.Max(AppliedExposure, 1e-4f)
        });
        cmd.SetTexture(2, _glossyRaw!, Sampler.NearestClamp);
        cmd.SetTexture(3, depthNormal, Sampler.NearestClamp);
        cmd.SetTexture(4, normals, Sampler.NearestClamp);
        cmd.SetTexture(5, _glossyColor[previous]!, Sampler.NearestClamp);
        cmd.SetTexture(6, _glossyMoments[previous]!, Sampler.NearestClamp);
        cmd.SetTexture(7, _glossyDepthNormal[previous]!, Sampler.NearestClamp);
        cmd.SetStorageTexture(8, color);
        cmd.SetStorageTexture(9, moments);
        cmd.PushUniforms(10, _scene.Lights.Changes.Current);
        cmd.SetStorageBuffer(11, activeTiles, writable: false);
        cmd.DispatchIndirect(activeTiles, 0);
        _glossyPrevInvViewProj = _invViewProj;
        _glossyFrame = _frameIndex;

        var filtered = gather.Filter(cmd, color, moments, depthNormal, in _invViewProj, _frameData.CameraPosNear,
            push.FrameIndex, AppliedExposure, activeTiles);

        if (!gather.HalfRes)
        {
            cmd.SetComputePipeline(_glossyResolveIndirectPipeline ??= new ComputePipeline(_shaders.RtGlossyResolve,
                default(ShaderConstants).With("IndirectTiles", true)));
            cmd.SetTexture(2, depth, Sampler.NearestClamp);
            cmd.SetTexture(3, normals, Sampler.NearestClamp);
            cmd.SetTexture(4, filtered, Sampler.NearestClamp);
            cmd.SetTexture(5, depthNormal, Sampler.NearestClamp);
            cmd.SetStorageTexture(6, res.GetTexture(_hReflections));
            cmd.SetStorageBuffer(7, activeTiles, writable: false);
            cmd.PushConstants(push);
            cmd.DispatchIndirect(activeTiles, 0);
        }
        else
        {
            cmd.SetComputePipeline(_glossyResolvePipeline ??= new ComputePipeline(_shaders.RtGlossyResolve));
            cmd.SetTexture(2, depth, Sampler.NearestClamp);
            cmd.SetTexture(3, normals, Sampler.NearestClamp);
            cmd.SetTexture(4, filtered, Sampler.NearestClamp);
            cmd.SetTexture(5, depthNormal, Sampler.NearestClamp);
            cmd.SetStorageTexture(6, res.GetTexture(_hReflections));
            cmd.SetStorageBuffer(7, activeTiles, writable: false);
            cmd.PushConstants(push);
            cmd.Dispatch((gather.FullWidth + 7) / 8, (gather.FullHeight + 7) / 8);
        }
    }

    private void DisposeGlossyReflections()
    {
        _glossyRaw?.Dispose();
        _glossyRaw = null;
        for (var i = 0; i < 2; i++)
        {
            _glossyColor[i]?.Dispose();
            _glossyColor[i] = null;
            _glossyMoments[i]?.Dispose();
            _glossyMoments[i] = null;
            _glossyDepthNormal[i]?.Dispose();
            _glossyDepthNormal[i] = null;
            _glossyActiveTiles[i]?.Dispose();
            _glossyActiveTiles[i] = null;
        }
        _glossyFrame = -2;
    }
}
