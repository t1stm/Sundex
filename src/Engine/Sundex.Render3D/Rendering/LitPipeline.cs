using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Scene;

namespace Sundex.Render3D;

/// <summary>
///     A pipeline whose shader lights through <c>r3d_lighting</c>, with a variant that leaves out the light probes for
///     scenes that have none.
/// </summary>
public sealed class LitPipeline(PipelineDescription description)
{
    private readonly Pipeline _withProbes = new(description);
    private readonly Pipeline _withoutProbes = new(description with { Constants = description.Constants.With("LightProbes", false) });

    public Pipeline For(Scene3DData scene) => scene.Probes.Count > 0 ? _withProbes : _withoutProbes;
}
