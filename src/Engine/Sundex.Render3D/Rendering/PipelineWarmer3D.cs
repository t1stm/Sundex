using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>Compiles the pipelines of custom geometry on worker threads, for <see cref="ICustomGeometry3D.WarmPipelines" />.</summary>
public readonly struct PipelineWarmer3D
{
    private readonly IGraphicsDevice _device;
    private readonly Scene3DData _scene;
    private readonly bool _simpleShading;
    private readonly bool _upscaling;
    private readonly AttachmentSignature _forward;

    /// <summary>
    ///     <see cref="ReferenceRenderer3D.VisBufferActive" />: geometry that supports it is shaded by
    ///     <see cref="ICustomGeometry3D.ShadeVisBuffer" /> instead of <see cref="ICustomGeometry3D.DrawForward" />.
    /// </summary>
    public bool VisBuffer { get; }

    public bool Multisampled { get; }
    public bool LightProbes => _scene.Probes.Count > 0;

    internal PipelineWarmer3D(IGraphicsDevice device, Scene3DData scene, int samples, bool shadingRate, bool simpleShading, bool upscaling, bool visBuffer)
    {
        VisBuffer = visBuffer;
        Multisampled = samples > 1;
        _device = device;
        _scene = scene;
        _simpleShading = simpleShading;
        _upscaling = upscaling;
        // The attachments of ReferenceRenderer3D's OpaqueForward pass.
        _forward = new AttachmentSignature(TextureFormat.Rgba16Float, HasDepth: true, samples,
            SecondColorFormat: TextureFormat.Rg16Float, ShadingRate: shadingRate);
    }

    public void Compute(ComputePipeline pipeline) => _device.WarmPipeline(pipeline);

    /// <summary>Warms a pipeline that <see cref="ICustomGeometry3D.DrawForward" /> draws with.</summary>
    public void Forward(Pipeline pipeline) => _device.WarmPipeline(pipeline, _forward);

    /// <inheritdoc cref="Forward(Pipeline)" />
    public void Forward(LitPipeline pipeline) => Forward(pipeline.For(_scene, _simpleShading, _upscaling));
}
