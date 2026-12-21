using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Components.Panels;
using Sundex.Core;
using Sundex.Core.Renderer.Planes;
using Sundex.Core.Renderer.Planes.Blur;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Components.Abstractions;

/// <summary>
///     Executes per-panel offscreen effects — S11 element <see cref="Panel.Blur" /> and S10 container
///     <see cref="Panel.Mask" /> — bottom-up so nested effects (such as blurred lyric lines inside a
///     masked scroll pane) compose cleanly in exact sibling z-order.
/// </summary>
internal sealed class OffscreenEffectManager(UIContext context)
{
    private const int MaxTargetDimension = 4096;
    private static readonly RenderTargetPool Targets = new(32);

    private readonly HashSet<Panel> _panels = [];
    private readonly List<Panel> _sorted = [];
    private readonly HashSet<IRenderable> _redirected = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IRenderable, IRenderable> _replacements = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IRenderable> _scratch = new(ReferenceEqualityComparer.Instance);
    private readonly List<GPUTexture> _rented = [];

    public bool HasPanels => _panels.Count > 0;
    public bool HasActiveReplacements => _replacements.Count > 0;

    public static void ClearPool() => Targets.Clear();

    public void Register(Panel panel) => _panels.Add(panel);
    public void Unregister(Panel panel) => _panels.Remove(panel);

    public bool TryResolve(IRenderable renderable, out IRenderable? replacement)
    {
        if (_replacements.TryGetValue(renderable, out replacement)) return true;
        if (_redirected.Contains(renderable))
        {
            replacement = null;
            return true;
        }

        replacement = renderable;
        return false;
    }

    public void Prepare(ICommandList commands, List<List<IRenderable>> layeredQueue)
    {
        _redirected.Clear();
        _replacements.Clear();
        if (_panels.Count == 0) return;

        _sorted.Clear();
        foreach (var panel in _panels)
        {
            if (panel is { IsDisposed: false, Visible: true, Drawn: true, HasOffscreenEffect: true } &&
                panel.Computed is { Width: > 0.5f, Height: > 0.5f })
                _sorted.Add(panel);
        }

        if (_sorted.Count == 0) return;

        // Deepest panels first so inner blurred elements bake into outer masked containers.
        _sorted.Sort(static (a, b) => b.Index.CompareTo(a.Index));

        var scale = context.PixelScale;
        var maxScale = MathF.Max(scale.X, scale.Y);

        foreach (var panel in _sorted)
        {
            var blur = panel is Image ? 0f : panel.ShownBlur;
            var sigmaPx = blur * maxScale;
            var padPx = blur > 1e-3f ? GaussianBlur.Margin(sigmaPx) : 0;

            // Snap capture origin and extent to exact physical pixels so texels map 1:1 with the
            // destination pass (avoiding fractional-pixel bilinear softening across nested passes).
            var physLeft = (int)MathF.Floor(panel.Computed.AbsoluteX * scale.X) - padPx;
            var physTop = (int)MathF.Floor(panel.Computed.AbsoluteY * scale.Y) - padPx;
            var physRight = (int)MathF.Ceiling((panel.Computed.AbsoluteX + panel.Computed.Width) * scale.X) + padPx;
            var physBottom = (int)MathF.Ceiling((panel.Computed.AbsoluteY + panel.Computed.Height) * scale.Y) + padPx;

            var texW = Math.Clamp(physRight - physLeft, 1, MaxTargetDimension);
            var texH = Math.Clamp(physBottom - physTop, 1, MaxTargetDimension);
            var capX = physLeft / MathF.Max(scale.X, 1e-4f);
            var capY = physTop / MathF.Max(scale.Y, 1e-4f);
            var capW = texW / MathF.Max(scale.X, 1e-4f);
            var capH = texH / MathF.Max(scale.Y, 1e-4f);

            // Clip culling: skip capture & blur entirely when scrolled outside parent clip rect.
            if (panel.PanelClipRect is { } clip &&
                (capX + capW <= clip.X || capX >= clip.Z || capY + capH <= clip.Y || capY >= clip.W))
                continue;

            _scratch.Clear();
            panel.CollectRenderables(_scratch, stopAtNamed: false);
            if (_scratch.Count == 0) continue;

            var first = FindFirstQueued(layeredQueue, _scratch);
            if (first is null) continue;

            var src = Targets.Acquire(new Vector2i(texW, texH));
            context.RenderSubtreeToTarget(commands, _scratch, src, capX, capY, capW, capH,
                _redirected, _replacements, panel.EffectiveTransform);

            GPUTexture finalTexture;
            if (blur > 1e-3f)
            {
                var blurred = Targets.Acquire(new Vector2i(texW, texH));
                GaussianBlur.Blur(commands, src, blurred, sigmaPx);
                Targets.Release(src);
                finalTexture = blurred;
            }
            else
            {
                finalTexture = src;
            }

            _rented.Add(finalTexture);

            var uvRect = new Vector4(0, 0, 1, 1);

            IRenderable composite;
            if (panel.Mask is { } mask)
            {
                var masked = panel.GetOffscreenMaskPlane();
                masked.Texture = finalTexture;
                masked.UvRect = uvRect;
                masked.BorderRadius = panel.BorderRadius.Resolve(panel.Computed.Height);
                masked.Position = new Vector3(capX, capY, 0);
                masked.Scale = new Vector3(capW, capH, 1);
                masked.ClipRect = panel.PanelClipRect;
                masked.RenderTransform = panel.EffectiveTransform;
                mask.Gradient.ApplyMaskTo(masked, capW, capH, 1f);
                composite = masked;
            }
            else
            {
                var plane = panel.GetOffscreenBlurPlane();
                plane.Texture = finalTexture;
                plane.UvRect = uvRect;
                plane.BorderRadius = 0f;
                plane.Color = Vector4.One;
                plane.Position = new Vector3(capX, capY, 0);
                plane.Scale = new Vector3(capW, capH, 1);
                plane.ClipRect = panel.PanelClipRect;
                plane.RenderTransform = panel.EffectiveTransform;
                composite = plane;
            }

            foreach (var r in _scratch)
            {
                _redirected.Add(r);
                _replacements.Remove(r);
            }

            _replacements[first] = composite;
        }
    }

    public void ReleaseFrame()
    {
        foreach (var texture in _rented) Targets.Release(texture);
        _rented.Clear();
        _redirected.Clear();
        _replacements.Clear();
    }

    private static IRenderable? FindFirstQueued(List<List<IRenderable>> layeredQueue, HashSet<IRenderable> set)
    {
        foreach (var queue in CollectionsMarshal.AsSpan(layeredQueue))
        {
            foreach (var renderable in queue)
                if (set.Contains(renderable))
                    return renderable;
        }

        return null;
    }
}
