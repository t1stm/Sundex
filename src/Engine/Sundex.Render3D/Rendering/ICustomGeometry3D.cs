using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>Per-frame camera, shadow cascade and timing state passed to <see cref="ICustomGeometry3D" /> hooks.</summary>
public readonly struct Render3DContext
{
    public required PerspectiveCamera Camera { get; init; }
    public required Scene3DData Scene { get; init; }
    public required Matrix4 View { get; init; }
    public required Matrix4 ViewProjection { get; init; }
    public required Matrix4 PrevViewProjection { get; init; }

    /// <summary>This frame's view-projection without the sub-pixel jitter, for drawing over the resolved frame.</summary>
    public Matrix4 ViewProjectionNoJitter { get; init; }

    /// <summary>(width, height, P00, P11) for pixel-space LOD sizing.</summary>
    public required Vector4 ScreenProj { get; init; }

    public required ReadOnlyMemory<Matrix4> CascadeViewProjections { get; init; }
    public required float Time { get; init; }
    public required float DeltaTime { get; init; }
    public required int FrameIndex { get; init; }
    public required int Samples { get; init; }

    /// <summary>True when DepthPrepass has a NormalRoughness color attachment (Phase 6 Final Gather active).</summary>
    public bool WritesNormalRoughness { get; init; }

    /// <summary>
    ///     How far from the camera the point and spot lights cast ray-traced shadows, in meters; 0 when they cast none.
    ///     Trees near those lights join the traced scene as <see cref="RtRayMask.TreeStemDetail" /> and
    ///     <see cref="RtRayMask.TreeLeafDetail" />.
    /// </summary>
    public float LightShadowDistance { get; init; }

    /// <summary>
    ///     True when the point and spot lights' shadows come from shadow maps, so the geometry that
    ///     <see cref="ICustomGeometry3D.CollectLightShadowCasters" /> hands out has to be ready.
    /// </summary>
    public bool LightShadowMaps { get; init; }

    /// <summary>
    ///     True when smooth surfaces trace their reflections. <see cref="ICustomGeometry3D.DrawTransparent" /> then finds what
    ///     r3d_rt_reflection.slang reads at bindings 20 to 28.
    /// </summary>
    public bool RtReflections { get; init; }

    /// <summary>As <see cref="ReferenceRenderer3D.SimpleShading" />, for <see cref="LitPipeline.For(in Render3DContext)" />.</summary>
    public bool SimpleShading { get; init; }

    /// <summary>True when a temporal upscaler resolves this frame, so its motion vectors need to be exact.</summary>
    public bool Upscaling { get; init; }

    /// <summary>
    ///     Where the sun's cascades are read. Casters whose shadow can't reach it may be left out of the culled cascades
    ///     (<see cref="ShadowReceivers3D.CulledCascades" />, zero without <see cref="ReferenceRenderer3D.ShadowReceiverCulling" />).
    /// </summary>
    public ShadowReceivers3D ShadowReceivers { get; init; }

    /// <summary>
    ///     Last frame's Hi-Z pyramid of the finished depth, for culling what to draw in <see cref="ICustomGeometry3D.DrawDepth" />;
    ///     null unless occlusion culling is <see cref="CustomOcclusion.TwoPhase" />, or when last frame has none to give. Each texel holds the farthest reversed-Z
    ///     depth it covers; sample it with <see cref="Sampler.MinReduction" />.
    /// </summary>
    public GPUTexture? OcclusionHistory { get; init; }

    /// <summary>The unjittered view-projection <see cref="OcclusionHistory" /> was drawn with.</summary>
    public Matrix4 OcclusionHistoryViewProjection { get; init; }

    /// <summary>
    ///     True while the history is frozen: the late and forward culls test against it too, so what it hid stays hidden
    ///     as the camera moves.
    /// </summary>
    public bool OcclusionFrozen { get; init; }

    /// <summary>
    ///     This frame's Hi-Z pyramid of the early depth prepass, for <see cref="ICustomGeometry3D.DrawDepthLate" />; null
    ///     without occlusion culling. It is built after <see cref="ICustomGeometry3D.DrawDepth" />.
    /// </summary>
    public GPUTexture? OcclusionDepth { get; init; }

    /// <summary>
    ///     This frame's Hi-Z pyramid of the finished depth, for culling <see cref="ICustomGeometry3D.DrawForward" />; null
    ///     without occlusion culling. It is built after <see cref="ICustomGeometry3D.DrawDepthLate" />, or without a late
    ///     prepass is <see cref="OcclusionDepth" />.
    /// </summary>
    public GPUTexture? OcclusionFinalDepth { get; init; }

    /// <summary>
    ///     Single-sample linear HDR opaque + sky color snapshot, populated in <see cref="ICustomGeometry3D.DrawTransparent" />
    ///     when any registered custom geometry returns true from <see cref="ICustomGeometry3D.NeedsSceneColor" />.
    /// </summary>
    public GPUTexture? SceneColor { get; init; }

    /// <summary>
    ///     The scene's single-sample reversed-Z depth: populated in <see cref="ICustomGeometry3D.DrawTransparent" /> when
    ///     <see cref="ICustomGeometry3D.NeedsSceneDepth" /> is requested, in <see cref="ICustomGeometry3D.DrawPostProcess" />,
    ///     and in <see cref="ICustomGeometry3D.DrawOverlay" /> (where it may be smaller than the overlay target when upscaled).
    /// </summary>
    public GPUTexture? SceneDepth { get; init; }

    /// <summary>Atmosphere sky-view LUT (<c>256×128 Rgba16Float</c>) for reflections and underwater sky transmittance.</summary>
    public GPUTexture? SkyLut { get; init; }

    /// <summary>
    ///     Volumetric clouds texture for environment reflections. There are clouds behind opaque geometry only when
    ///     any registered custom geometry returns true from <see cref="ICustomGeometry3D.NeedsSceneColor" />.
    /// </summary>
    public GPUTexture? Clouds { get; init; }
}

/// <summary>How <see cref="ReferenceRenderer3D" /> helps custom geometry cull itself by occlusion.</summary>
public enum CustomOcclusion
{
    Off,

    /// <summary>A Hi-Z pyramid of the depth prepass, for culling the forward pass.</summary>
    Forward,

    /// <summary>
    ///     s&amp;box-style two-phase culling: the depth prepass culls by last frame's depth, a late depth prepass draws
    ///     what that hid wrongly, and the forward pass culls by the finished depth.
    /// </summary>
    TwoPhase
}

/// <summary>
///     Hooks custom GPU-driven geometry (such as compute-generated mesh shaders) into
///     <see cref="ReferenceRenderer3D" />: compute preparation before geometry passes, depth prepass, shadow
///     cascades, opaque forward shading, and an overlay over the finished frame.
/// </summary>
public interface ICustomGeometry3D
{
    /// <summary>
    ///     Names the pipelines that are slow to compile, so that they compile side by side rather than one by one as they
    ///     are first used. Runs before the first <see cref="Prepare" /> and when the forward pass's attachments change.
    /// </summary>
    void WarmPipelines(in PipelineWarmer3D warmer) { }

    /// <summary>Runs compute preparation outside any render pass, before the depth prepass and shadow cascades.</summary>
    void Prepare(ICommandList commands, in Render3DContext context) { }

    /// <summary>
    ///     Runs compute outside any render pass after <see cref="Render3DContext.OcclusionFinalDepth" /> is built, for what
    ///     only <see cref="DrawForward" /> draws.
    /// </summary>
    void PrepareForward(ICommandList commands, in Render3DContext context) { }

    /// <summary>Draws into the main camera depth prepass. View (binding 0) and Frame (binding 8) are bound.</summary>
    void DrawDepth(ICommandList commands, in Render3DContext context) { }

    /// <summary>
    ///     With <see cref="CustomOcclusion.TwoPhase" /> occlusion culling, draws into the late depth prepass what <see cref="DrawDepth" /> left out because
    ///     <see cref="Render3DContext.OcclusionHistory" /> hid it, but <see cref="Render3DContext.OcclusionDepth" />
    ///     doesn't. View (binding 0) and Frame (binding 8) are bound.
    /// </summary>
    void DrawDepthLate(ICommandList commands, in Render3DContext context) { }

    /// <summary>Draws into shadow cascade <paramref name="cascade" />. View (binding 0) and Frame (binding 8) are bound.</summary>
    void DrawShadow(ICommandList commands, in Render3DContext context, int cascade) { }

    /// <summary>
    ///     Changes whenever <see cref="CollectLightShadowCasters" /> could give something else than before. Until then the
    ///     lights' shadow maps are kept.
    /// </summary>
    long LightShadowVersion => 0;

    /// <summary>
    ///     Adds what casts shadows in the shadow map of a point or spot light at <paramref name="light" />, with its radius
    ///     in W. Only called while <see cref="Render3DContext.LightShadowMaps" />, before <see cref="Prepare" />.
    /// </summary>
    void CollectLightShadowCasters(Vector4 light, LightShadowCasters casters) { }

    /// <summary>
    ///     Draws into the opaque forward pass (HDR color + velocity). View (binding 0), lighting and shadow map
    ///     (bindings 3..7), and Frame (binding 8) are bound.
    /// </summary>
    void DrawForward(ICommandList commands, in Render3DContext context) { }

    /// <summary>
    ///     Whether <see cref="DrawTransparent" /> reads <see cref="Render3DContext.SceneColor" /> this frame (single-sample opaque+sky HDR
    ///     snapshot). Runs before <see cref="Prepare" />.
    /// </summary>
    bool NeedsSceneColor(in Render3DContext context) => false;

    /// <summary>
    ///     Whether <see cref="DrawTransparent" /> reads <see cref="Render3DContext.SceneDepth" /> this frame (single-sample reversed-Z opaque
    ///     depth). Runs before <see cref="Prepare" />.
    /// </summary>
    bool NeedsSceneDepth(in Render3DContext context) => false;

    /// <summary>
    ///     Draws alpha-blended custom geometry into the sky/transparent pass (HDR color only, depth tested).
    ///     View (binding 0), lighting and shadow map (bindings 3..7), and transparent Frame (binding 8) are bound.
    /// </summary>
    void DrawTransparent(ICommandList commands, in Render3DContext context) { }

    /// <summary>Whether <see cref="DrawPostProcess" /> runs this frame (in linear HDR between MSAA resolve and exposure/bloom/tonemap).</summary>
    bool DrawsPostProcess => false;

    /// <summary>
    ///     Context-aware predicate for <see cref="DrawPostProcess" />, evaluated during render-graph setup before
    ///     <see cref="Prepare" /> so frame-0 effects (such as starting underwater) engage without a one-frame delay.
    /// </summary>
    bool ShouldDrawPostProcess(in Render3DContext context) => DrawsPostProcess;

    /// <summary>
    ///     Runs an optional linear-HDR post-process pass outside any render pass (may dispatch compute or open a render pass
    ///     into <paramref name="hdrOutput" />). <see cref="Render3DContext.SceneDepth" /> holds single-sample reversed-Z depth.
    /// </summary>
    void DrawPostProcess(ICommandList commands, in Render3DContext context, GPUTexture hdrInput, GPUTexture hdrOutput) { }

    /// <summary>Whether <see cref="DrawOverlay" /> has anything to draw this frame. Without it the overlay pass is skipped.</summary>
    bool DrawsOverlay => false;

    /// <summary>
    ///     Draws over the finished, tonemapped frame, such as editor gizmos and debug lines that bloom and exposure
    ///     mustn't touch. The target holds display colour and has no depth attachment;
    ///     <see cref="Render3DContext.SceneDepth" /> is the scene's depth. Nothing is bound.
    /// </summary>
    void DrawOverlay(ICommandList commands, in Render3DContext context) { }
}
