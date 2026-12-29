using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Render3D.Landscape;

/// <summary>
///     The compute pipelines that shade one kind of geometry in the visibility buffer, and that find its normals before. The shaders are
///     <paramref name="name" /> with <c>_shade</c> or <c>_emit</c>, and <c>_msaa</c> with multisampling.
/// </summary>
internal sealed class VisPipelines(ShaderPool shaders, string name)
{
    private readonly Shader[] _shaders =
    [
        shaders.GetOrLoad(name + "_shade"), shaders.GetOrLoad(name + "_shade_msaa"),
        shaders.GetOrLoad(name + "_emit"), shaders.GetOrLoad(name + "_emit_msaa")
    ];

    // Bit 0: multisampled, 1: its edges, 2: with light probes, 3: the normals, 4: reuses the normals and motion from emit.
    private readonly ComputePipeline?[] _pipelines = new ComputePipeline?[32];

    public ComputePipeline Get(bool emit, bool multisampled, bool edges, bool probes, bool reusePrepass = false)
    {
        var reuse = !emit && reusePrepass;
        ref var pipeline = ref _pipelines[(multisampled ? 1 : 0) | (edges ? 2 : 0) | (!emit && probes ? 4 : 0) | (emit ? 8 : 0) | (reuse ? 16 : 0)];
        if (pipeline is not null) return pipeline;
        var constants = default(ShaderConstants);
        if (edges) constants = constants.With("Edges", true);
        if (!emit && !probes) constants = constants.With("LightProbes", false);
        if (reuse) constants = constants.With("ReusePrepassNR", true);
        return pipeline = new ComputePipeline(_shaders[(emit ? 2 : 0) + (multisampled ? 1 : 0)], constants);
    }

    /// <summary>Compiles those that the shading of this frame needs.</summary>
    public void Warm(in PipelineWarmer3D warmer)
    {
        for (var edges = 0; edges < (warmer.Multisampled ? 2 : 1); edges++)
            warmer.Compute(Get(emit: false, warmer.Multisampled, edges == 1, warmer.LightProbes));
    }
}
