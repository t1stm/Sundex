using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;

namespace Sundex.Render3D;

/// <summary>Per-frame camera, shadow cascade and timing state passed to <see cref="ICustomGeometry3D" /> hooks.</summary>
public readonly struct Render3DContext
{
    public required PerspectiveCamera Camera { get; init; }
    public required Scene3DData Scene { get; init; }
    public required Matrix4 View { get; init; }
    public required Matrix4 ViewProjection { get; init; }
    public required Matrix4 PrevViewProjection { get; init; }

    /// <summary>(width, height, P00, P11) for pixel-space LOD sizing.</summary>
    public required Vector4 ScreenProj { get; init; }

    public required ReadOnlyMemory<Matrix4> CascadeViewProjections { get; init; }
    public required float Time { get; init; }
    public required float DeltaTime { get; init; }
    public required int FrameIndex { get; init; }
    public required int Samples { get; init; }

    /// <summary>True when DepthPrepass has a NormalRoughness color attachment (Phase 6 Final Gather active).</summary>
    public bool WritesNormalRoughness { get; init; }

    /// <summary>True when a temporal upscaler resolves this frame, so its motion vectors need to be exact.</summary>
    public bool Upscaling { get; init; }
}

/// <summary>
///     Hooks custom GPU-driven geometry (such as compute-generated mesh shaders) into
///     <see cref="ReferenceRenderer3D" />: compute preparation before geometry passes, depth prepass, shadow
///     cascades, and opaque forward shading.
/// </summary>
public interface ICustomGeometry3D
{
    /// <summary>Runs compute preparation outside any render pass, before the depth prepass and shadow cascades.</summary>
    void Prepare(ICommandList commands, in Render3DContext context) { }

    /// <summary>Draws into the main camera depth prepass. View (binding 0) and Frame (binding 8) are bound.</summary>
    void DrawDepth(ICommandList commands, in Render3DContext context) { }

    /// <summary>Draws into shadow cascade <paramref name="cascade" />. View (binding 0) and Frame (binding 8) are bound.</summary>
    void DrawShadow(ICommandList commands, in Render3DContext context, int cascade) { }

    /// <summary>
    ///     Draws into the opaque forward pass (HDR color + velocity). View (binding 0), lighting and shadow map
    ///     (bindings 3..7), and Frame (binding 8) are bound.
    /// </summary>
    void DrawForward(ICommandList commands, in Render3DContext context) { }

    /// <summary>
    ///     Draws alpha-blended custom geometry into the sky/transparent pass (HDR color only, depth tested).
    ///     View (binding 0), lighting and shadow map (bindings 3..7), and transparent Frame (binding 8) are bound.
    /// </summary>
    void DrawTransparent(ICommandList commands, in Render3DContext context) { }
}
