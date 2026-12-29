using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    /// <summary>
    ///     Lets light bounce between the surfaces on screen while RT GI is off, for GPUs without ray tracing. It needs
    ///     <see cref="AmbientOcclusion" />, turns on <see cref="BentNormals" />, and does nothing with <see cref="SimpleShading" />.
    /// </summary>
    public bool ScreenSpaceGi { get; set; }

    private const float SsgiRadius = 4f;
    private const float SsgiThickness = 0.35f;
    // Past this distance in meters a bounce is a few pixels wide, so the ambient light takes over.
    private const float SsgiFadeEnd = 64f;
    // As displayed: how bright one pixel of the last frame counts at most.
    private const float SceneHistoryMaxBrightness = 16f;
    private const int SceneHistoryMips = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct SsgiInfo
    {
        public Vector2 NdcToViewMul, NdcToViewAdd;
        public Vector2i FullSize, TraceSize;
        public float Radius, MaxPixels, Thickness, MaxDistance;
        public uint FrameIndex, HistoryValid, DepthMips, Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SceneHistoryPush
    {
        public Vector2i FullSize, HalfSize;
        public float Near, MaxLuminance;
        public uint Pad0, Pad1;
    }

    // The last frame's finished colors at half resolution, which surfaces send their light from (scene_color_history.slang).
    private GPUTexture? _sceneHistory;
    private Scene3DData? _sceneHistoryScene;
    private int _sceneHistoryFrame = -2;
    private bool _ssgiActive;
    private ComputePipeline? _ssgi, _sceneHistoryPipeline;
    // The depth the final gather's denoiser works from: the one its light was gathered from.
    private TextureHandle _hGatherDepth;

    private bool ScreenSpaceGiWanted => ScreenSpaceGi && AmbientOcclusion && !SimpleShading && !RtCacheActive && !RtOverridesHdr;

    // Whether opaque surfaces read their indirect light from the final gather's texture, ray traced or not.
    private bool IndirectGiActive => RtFinalGatherActive || _ssgiActive;
    private bool IndirectGiHalfRes => _ssgiActive || RtFinalGatherHalfRes;

    private bool SceneHistoryValid => _sceneHistoryFrame == _frameIndex - 1 && ReferenceEquals(_sceneHistoryScene, _scene);

    // Runs after PrepareAmbientOcclusion, whose depths and bent normals it reads.
    private void PrepareIndirectGi(int width, int height)
    {
        var wasScreenSpace = _ssgiActive;
        // The history's smallest mip has to be a pixel.
        _ssgiActive = ScreenSpaceGiWanted && Math.Min(width, height) >= 1 << SceneHistoryMips && _gtaoActive && _gtaoBentNormal is { BindlessIndex: >= 0 };
        if (_ssgiActive != wasScreenSpace) _rtFinalGather?.InvalidateHistory();
        if (_ssgiActive) _rtFinalGather ??= new RtFinalGather(_shaders);
        if (IndirectGiActive) _rtFinalGather!.BeginFrame(_device, width, height, IndirectGiHalfRes, _ssgiActive || RtPathsActive ? RtGatherMode.Rays4 : RtGatherMode);
        else _rtFinalGather?.InvalidateHistory();

        if (!_ssgiActive)
        {
            _sceneHistory?.Dispose();
            _sceneHistory = null;
            return;
        }
        var (historyWidth, historyHeight) = ((width + 1) / 2, (height + 1) / 2);
        if (_sceneHistory is not null && _sceneHistory.Width == historyWidth && _sceneHistory.Height == historyHeight) return;
        _sceneHistory?.Dispose();
        _sceneHistory = CreateGtaoTexture(historyWidth, historyHeight, SceneHistoryMips, TextureFormat.Rgba16Float);
        _sceneHistoryFrame = -2;
    }

    // _sceneHistory was drawn with the last frame's jitter, so ssgi and ssr look it up with that frame's jittered matrix.
    private FrameData SceneHistoryFrameData()
    {
        var frame = _frameData;
        frame.PrevViewProj = _prevViewProj;
        return frame;
    }

    // XeGTAO's constants know nothing of the jitter that this frame's depth was drawn with.
    private Vector2 JitteredNdcToViewAdd(in GtaoConstants consts) =>
        consts.NdcToViewAdd - _jitterPixels * consts.NdcToViewMulXPixelSize;

    private void DispatchSsgi(ICommandList cmd, in PassResources res)
    {
        var gather = _rtFinalGather!;
        var gtao = GtaoConstantsFor(gather.FullWidth, gather.FullHeight);
        cmd.SetComputePipeline(_ssgi ??= new ComputePipeline(_shaders.Ssgi));
        cmd.PushUniforms(8, SceneHistoryFrameData());
        cmd.PushUniforms(10, new SsgiInfo
        {
            NdcToViewMul = gtao.NdcToViewMul,
            NdcToViewAdd = JitteredNdcToViewAdd(gtao),
            FullSize = gtao.ViewportSize,
            TraceSize = new Vector2i(gather.TraceWidth, gather.TraceHeight),
            Radius = SsgiRadius,
            MaxPixels = 0.75f * gather.FullHeight,
            Thickness = SsgiThickness,
            MaxDistance = _frameData.RtFgFadeEnd + 3f,
            FrameIndex = (uint)_frameIndex,
            HistoryValid = SceneHistoryValid ? 1u : 0u,
            DepthMips = GtaoDepthMips
        });
        cmd.SetTexture(11, _gtaoViewDepth!, Sampler.NearestClamp);
        cmd.SetTexture(12, gather.NormalRoughnessResolved, Sampler.NearestClamp);
        cmd.SetTexture(13, _gtaoBentNormal!, Sampler.NearestClamp);
        cmd.SetTexture(14, _sceneHistory!, Sampler.NearestClamp);
        cmd.SetStorageTexture(15, gather.RawGather);
        cmd.SetTexture(16, res.GetTexture(_hGatherDepth), Sampler.NearestClamp);
        cmd.Dispatch((gather.TraceWidth + 7) / 8, (gather.TraceHeight + 7) / 8);
    }

    // Goes before the custom post-process passes, so that outlines and color grades don't light the scene.
    private void AddSceneHistoryPass(PassState state)
    {
        if (_sceneHistory is null) return;
        _graph.AddPass("SceneColorHistory", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hHdrResolved);
                b.Read(s.Renderer._hScreenDepth);
                b.SideEffects();
            },
            static (cmd, in res, in s) => s.Renderer.KeepSceneHistory(cmd, res));
    }

    private void KeepSceneHistory(ICommandList cmd, in PassResources res)
    {
        var color = res.GetTexture(_hHdrResolved);
        var history = _sceneHistory!;
        cmd.SetComputePipeline(_sceneHistoryPipeline ??= new ComputePipeline(_shaders.SceneColorHistory));
        cmd.SetTexture(2, color, Sampler.NearestClamp);
        cmd.SetTexture(3, res.GetTexture(_hScreenDepth), Sampler.NearestClamp);
        for (var mip = 0; mip < SceneHistoryMips; mip++) cmd.SetStorageTexture(4 + mip, history, mip);
        cmd.PushConstants(new SceneHistoryPush
        {
            FullSize = new Vector2i(color.Width, color.Height),
            HalfSize = new Vector2i(history.Width, history.Height),
            Near = _frameData.CameraPosNear.W,
            MaxLuminance = SceneHistoryMaxBrightness / MathF.Max(AppliedExposure, 1e-4f)
        });
        cmd.Dispatch((history.Width + 15) / 16, (history.Height + 15) / 16);
        _sceneHistoryFrame = _frameIndex;
        _sceneHistoryScene = _scene;
    }
}
