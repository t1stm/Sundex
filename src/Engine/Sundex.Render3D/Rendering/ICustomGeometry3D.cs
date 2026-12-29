using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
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

    /// <summary>True when the current frame is shaded from the visibility buffer (<see cref="ReferenceRenderer3D.VisBufferActive" />).</summary>
    public bool VisBuffer { get; init; }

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

/// <summary>What a pixel of the visibility buffer shows that compute shades. Matches vis_work.slang, and has to be below 8.</summary>
public enum VisKind
{
    GltfOpaque = 1,
    GltfAlphaMask = 2,

    /// <summary>The trunks and branches of the landscape's near trees.</summary>
    TreeStem = 3,

    /// <summary>The landscape's terrain.</summary>
    Terrain = 5,

    /// <summary>The landscape's grass blades.</summary>
    Grass = 6
}

/// <summary>
///     The visibility buffer and what comes out of it, for <see cref="ICustomGeometry3D.EmitVisNormals" /> and
///     <see cref="ICustomGeometry3D.ShadeVisBuffer" />. Multisampled, each has two dispatches: of the pixels that show one
///     surface, and of the surfaces of the edge pixels.
/// </summary>
public readonly struct VisBufferContext
{
    /// <summary>The visibility buffer (vis_common.slang), with <see cref="Render3DContext.Samples" />.</summary>
    public required GPUTexture Ids { get; init; }

    /// <summary>The VisDispatch of each kind (vis_work.slang).</summary>
    public required GpuBuffer Dispatches { get; init; }

    /// <summary>The packed pixels to shade.</summary>
    public required GpuBuffer Worklist { get; init; }

    /// <summary>The surfaces of edge pixels to shade, two words each: the packed pixel, then the surface's place in the edge pool with bit 31 set if it covers most of the pixel. Null without multisampling.</summary>
    public GpuBuffer? EdgeWorklist { get; init; }

    /// <summary>The motion, <see cref="TextureFormat.Rg16Float" />. Of an edge pixel, that of the surface that covers most.</summary>
    public required GPUTexture Velocity { get; init; }

    /// <summary>The normal and roughness of the surface that covers most of each pixel, for <see cref="ICustomGeometry3D.EmitVisNormals" />.</summary>
    public GPUTexture? NormalRoughness { get; init; }

    /// <summary>The reversed-Z depth of the same surface, for the same hook. Null without multisampling.</summary>
    public GPUTexture? DominantDepth { get; init; }

    /// <summary>The shaded color of each pixel that isn't an edge, for <see cref="ICustomGeometry3D.ShadeVisBuffer" />.</summary>
    public GPUTexture? Color { get; init; }

    /// <summary>The shaded colors of the edge pixels' surfaces, as three half floats each, for the same hook. Null without multisampling.</summary>
    public GpuBuffer? EdgePool { get; init; }

    /// <summary>True when <see cref="ICustomGeometry3D.EmitVisNormals" /> already wrote <see cref="NormalRoughness" /> and <see cref="Velocity" /> for this frame.</summary>
    public bool ReusePrepassNR { get; init; }

    /// <summary>Runs the pipeline that is set over the pixels of a kind, 64 per group, or over its edge pixels' surfaces.</summary>
    public void Dispatch(ICommandList commands, VisKind kind, bool edges) =>
        commands.DispatchIndirect(Dispatches, (int)kind * Marshal.SizeOf<VisArchetypeDispatch>() + (edges ? 3 * sizeof(uint) : 0));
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

    /// <summary>
    ///     Whether <see cref="DrawVisFallbackDepth" /> takes the place of <see cref="DrawDepth" /> in
    ///     <see cref="OpaquePipelineMode.VisibilityBuffer" /> frames with <see cref="Render3DContext.WritesNormalRoughness" />.
    /// </summary>
    bool HasVisFallbackDepth => false;

    /// <summary>
    ///     Draws depth, and VisForwardPixel (vis_forward.slang) into the <see cref="TextureFormat.Rg32Uint" /> visibility buffer.
    ///     <see cref="DrawForward" /> then still shades it. View (binding 0) and Frame (binding 8) are bound.
    /// </summary>
    void DrawVisFallbackDepth(ICommandList commands, in Render3DContext context) { }

    /// <summary>
    ///     Whether the visibility buffer holds this geometry's triangles. While <see cref="ReferenceRenderer3D.VisBufferActive" />,
    ///     <see cref="DrawVisBuffer" />, <see cref="EmitVisNormals" /> and <see cref="ShadeVisBuffer" /> then take the place of
    ///     <see cref="DrawDepth" /> and <see cref="DrawForward" />. Without it, the forward pass draws over the shaded frame.
    ///     It may hold only a part of it, whose rest <see cref="DrawRestDepth" /> and <see cref="DrawRestForward" /> draw.
    /// </summary>
    bool SupportsVisBuffer => false;

    /// <summary>
    ///     Whether the visibility buffer holds this geometry at <paramref name="samples" /> samples per pixel. Geometry whose
    ///     thin silhouettes would inflate multisampled edge worklists can use compute shading at 1x and fall back at 4x.
    /// </summary>
    bool SupportsVisBufferFor(int samples) => SupportsVisBuffer;

    /// <summary>
    ///     Draws depth, and into the <see cref="TextureFormat.Rg32Uint" /> visibility buffer the triangle that each sample shows,
    ///     with a <see cref="VisKind" /> in the upper 4 bits. View (binding 0) and Frame (binding 8) are bound. With
    ///     <see cref="CustomOcclusion.TwoPhase" />, it runs in the late depth prepass and <see cref="DrawDepth" /> in the early one.
    /// </summary>
    void DrawVisBuffer(ICommandList commands, in Render3DContext context) { }

    /// <summary>
    ///     Draws what <see cref="DrawVisBuffer" /> leaves out, as <see cref="DrawDepth" /> would. With <see cref="CustomOcclusion.TwoPhase" />
    ///     it doesn't run, as <see cref="DrawDepth" /> does.
    /// </summary>
    void DrawRestDepth(ICommandList commands, in Render3DContext context) { }

    /// <summary>The same for <see cref="DrawForward" />.</summary>
    void DrawRestForward(ICommandList commands, in Render3DContext context) { }

    /// <summary>
    ///     Writes the normal, roughness, motion and, multisampled, depth of the surface that covers most of a pixel, where that is this
    ///     geometry's. Runs outside any render pass and only with <see cref="Render3DContext.WritesNormalRoughness" />. It may be on a
    ///     compute queue, so it can only dispatch. Frame (binding 8) is bound.
    /// </summary>
    void EmitVisNormals(ICommandList commands, in Render3DContext context, in VisBufferContext pixels) { }

    /// <summary>
    ///     Shades this geometry's pixels as <see cref="DrawForward" /> would, and writes their motion. Runs outside any render
    ///     pass. Lighting and shadow map (bindings 3..7), and Frame (binding 8) are bound; the camera's view isn't, as it's only there in render passes.
    /// </summary>
    void ShadeVisBuffer(ICommandList commands, in Render3DContext context, in VisBufferContext pixels) { }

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
