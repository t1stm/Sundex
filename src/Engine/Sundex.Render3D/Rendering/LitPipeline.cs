using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Scene;

namespace Sundex.Render3D;

/// <summary>
///     A pipeline whose shader lights through <c>r3d_lighting</c>, with variants that leave out the light probes for
///     scenes that have none, the costly parts of the shading for <see cref="ReferenceRenderer3D.SimpleShading" />, and then the
///     motion vectors when no upscaler reads them.
/// </summary>
/// <param name="description">The pipeline, without those variants' constants.</param>
/// <param name="simpleDepth">The depth state with simple shading, for geometry that then has no depth prepass.</param>
public sealed class LitPipeline(PipelineDescription description, DepthState? simpleDepth = null)
{
    private readonly Pipeline[] _variants =
    [
        Variant(description, probes: false), Variant(description, probes: true),
        Variant(description with { Depth = simpleDepth ?? description.Depth }, probes: false, simple: true),
        Variant(description with { Depth = simpleDepth ?? description.Depth }, probes: true, simple: true),
        Variant(description with { Depth = simpleDepth ?? description.Depth }, probes: false, simple: true, motion: false),
        Variant(description with { Depth = simpleDepth ?? description.Depth }, probes: true, simple: true, motion: false)
    ];

    public Pipeline For(in Render3DContext context) => For(context.Scene, context.SimpleShading, context.Upscaling);

    internal Pipeline For(Scene3DData scene, bool simple, bool upscaling) =>
        _variants[(simple ? upscaling ? 2 : 4 : 0) + (scene.Probes.Count > 0 ? 1 : 0)];

    private static Pipeline Variant(PipelineDescription description, bool probes, bool simple = false, bool motion = true)
    {
        var constants = description.Constants;
        if (!probes) constants = constants.With("LightProbes", false);
        if (simple) constants = constants.With("SimpleShading", true);
        if (!motion) constants = constants.With("MotionVectors", false);
        return new Pipeline(description with { Constants = constants });
    }
}
