using OpenTK.Mathematics;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;

namespace Sundex.Components.Abstractions;

/// <summary>
///     Shared-element View Transitions for <see cref="UIContext" />. Before a state update, captures every
///     visible element with a <see cref="UIElement.ViewTransitionName" /> into an offscreen texture; runs the
///     update, flushes reactive effects and layout, then animates each named group's box from old to new while
///     crossfading or sliding the static old snapshot and the live new element representation.
/// </summary>
internal sealed class ViewTransitionManager(UIContext context)
{
    private static readonly RenderTargetPool Targets = new(24);

    private readonly List<Group> _groups = [];
    private readonly HashSet<IRenderable> _hidden = [];
    private readonly TexturedPlane _plane = new() { Premultiplied = true };
    private Pending? _pending;
    private Action? _onComplete;

    public bool IsBusy => _pending is not null || _groups.Count > 0;
    public bool IsActive => _groups.Count > 0;

    /// <summary>Clears the shared snapshot target pool (for a new graphics context).</summary>
    public static void ClearPool() => Targets.Clear();

    /// <summary>
    ///     Schedules a View Transition over <paramref name="root" />. Under <see cref="UIContext.ReducedMotion" />,
    ///     runs <paramref name="update" /> immediately with no snapshot or animation.
    /// </summary>
    public void Start(UIElement root, Action update, ViewTransitionOptions? options = null)
    {
        options ??= ViewTransitionOptions.Default;

        // Finish any active or pending transition before starting a new one so the tree is live and consistent.
        if (_pending is { } previousPending)
        {
            _pending = null;
            previousPending.Update();
            Frame.Pump();
            previousPending.Root.Layout();
            previousPending.Options.OnComplete?.Invoke();
        }

        if (_groups.Count > 0) Finish();

        if (context.ReducedMotion || (options.Milliseconds <= 0 && (options.Groups is null || options.Groups.Count == 0)))
        {
            update();
            Frame.Pump();
            root.Layout();
            options.OnComplete?.Invoke();
            return;
        }

        _pending = new Pending(root, update, options);
        Frame.Wake?.Invoke();
    }

    /// <summary>Cancels any pending or active transition immediately and restores live rendering.</summary>
    public void Cancel()
    {
        if (_pending is { } pending)
        {
            _pending = null;
            pending.Update();
            Frame.Pump();
            pending.Root.Layout();
            pending.Options.OnComplete?.Invoke();
        }

        if (_groups.Count > 0) Finish();
    }

    /// <summary>
    ///     Runs pending capture (capturing old snapshots, invoking the state update, laying out, and matching
    ///     new elements) and updates active group progress. Passing null <paramref name="commands" /> runs the
    ///     full lifecycle without GPU snapshot textures, for headless tests.
    /// </summary>
    public void PrepareFrame(ICommandList? commands)
    {
        if (_pending is { } pending)
        {
            _pending = null;
            CaptureAndStart(pending, commands);
        }

        if (_groups.Count == 0) return;

        var now = Frame.AnimationNow;
        var allDone = true;
        _hidden.Clear();

        foreach (var group in _groups)
        {
            group.Progress = group.Duration <= 0
                ? 1.0
                : Math.Clamp((now - group.StartTime) / group.Duration, 0.0, 1.0);
            if (group.Progress < 1.0) allDone = false;

            if (group.NewElement is { IsDisposed: false, Visible: true } newEl)
            {
                group.NewRenderables.Clear();
                newEl.CollectRenderables(group.NewRenderables, stopAtNamed: true);
                foreach (var r in group.NewRenderables) _hidden.Add(r);
            }
        }

        if (allDone) Finish();
    }

    public bool ShouldSkipInMainPass(IRenderable renderable) =>
        _hidden.Count > 0 && _hidden.Contains(renderable);

    /// <summary>
    ///     Captures fresh live textures for new elements and composites every active transition group onto
    ///     the current pass target in z-order.
    /// </summary>
    public void RenderOverlay(ICommandList commands, in Matrix4 baseViewProjection)
    {
        if (_groups.Count == 0) return;

        var scale = context.PixelScale;

        // 1. Refresh live new-element snapshots before drawing any overlay quads.
        foreach (var group in _groups)
        {
            if (group.NewElement is not { IsDisposed: false, Visible: true } newEl) continue;
            if (group.NewRenderables.Count == 0) continue;

            var rect = BoundsOf(newEl);
            if (rect.Z <= 0 || rect.W <= 0) continue;
            group.NewRect = rect;

            var texSize = TextureSizeFor(rect.Z, rect.W, scale);
            if (group.NewTexture is null || group.NewTexture.Width != texSize.X || group.NewTexture.Height != texSize.Y)
            {
                if (group.NewTexture is not null) Targets.Release(group.NewTexture);
                group.NewTexture = Targets.Acquire(texSize);
            }

            group.NewUvRect = UvRectFor(rect.Z, rect.W, texSize, scale);
            var logicalW = texSize.X / scale.X;
            var logicalH = texSize.Y / scale.Y;
            context.RenderSubtreeToTarget(commands, group.NewRenderables, group.NewTexture,
                rect.X, rect.Y, logicalW, logicalH);
        }

        // 2. Restore outer view projection and composite every group in z-order.
        commands.SetView(baseViewProjection);
        var renderContext = new RenderContext(commands, context.Camera);
        var scissorOn = false;
        var targetSize = commands.TargetSize;

        foreach (var group in _groups)
        {
            var state = Evaluate(group);
            var rect = state.CurrentRect;
            if (rect.Z <= 0.5f || rect.W <= 0.5f) continue;

            var needsClip = group.Options.Clip || group.Options.Fit is ViewTransitionFit.None or ViewTransitionFit.MatchWidth;
            if (needsClip)
            {
                var left = Math.Clamp((int)MathF.Floor(rect.X * scale.X), 0, targetSize.X);
                var top = Math.Clamp((int)MathF.Floor(rect.Y * scale.Y), 0, targetSize.Y);
                var right = Math.Clamp((int)MathF.Ceiling((rect.X + rect.Z) * scale.X), left, targetSize.X);
                var bottom = Math.Clamp((int)MathF.Ceiling((rect.Y + rect.W) * scale.Y), top, targetSize.Y);
                if (right <= left || bottom <= top) continue;

                commands.SetScissor(new Box2i(left, top, right, bottom));
                scissorOn = true;
            }
            else if (scissorOn)
            {
                commands.SetScissor(null);
                scissorOn = false;
            }

            if (group.OldTexture is not null && state.OldOpacity > 1e-3f)
            {
                var (w, h) = SnapshotDrawSize(group.Options.Fit, rect, group.OldRect);
                DrawSnapshot(renderContext, group.OldTexture, group.OldUvRect,
                    rect.X + state.OldOffset.X, rect.Y + state.OldOffset.Y, w, h,
                    state.OldOpacity, group.Options.BorderRadius);
            }

            if (group.NewTexture is not null && state.NewOpacity > 1e-3f)
            {
                var (w, h) = SnapshotDrawSize(group.Options.Fit, rect, group.NewRect);
                DrawSnapshot(renderContext, group.NewTexture, group.NewUvRect,
                    rect.X + state.NewOffset.X, rect.Y + state.NewOffset.Y, w, h,
                    state.NewOpacity, group.Options.BorderRadius);
            }
        }

        if (scissorOn) commands.SetScissor(null);
    }

    /// <summary>Snapshot of every active group's interpolated state, in draw order.</summary>
    public IReadOnlyList<ViewTransitionGroupState> GetActiveStates()
    {
        if (_groups.Count == 0) return [];
        var result = new ViewTransitionGroupState[_groups.Count];
        for (var i = 0; i < _groups.Count; i++) result[i] = Evaluate(_groups[i]);
        return result;
    }

    private void DrawSnapshot(
        in RenderContext renderContext,
        GPUTexture texture,
        Vector4 uvRect,
        float x,
        float y,
        float width,
        float height,
        float opacity,
        float borderRadius)
    {
        _plane.Texture = texture;
        _plane.UvRect = uvRect;
        _plane.BorderRadius = borderRadius;
        // Premultiplied texture: scale all 4 channels by composite opacity.
        _plane.Color = new Vector4(opacity, opacity, opacity, opacity);
        _plane.Position = new Vector3(x, y, 0);
        _plane.Scale = new Vector3(width, height, 1);
        _plane.Render(renderContext);
    }

    private void CaptureAndStart(Pending pending, ICommandList? commands)
    {
        var root = pending.Root;
        var options = pending.Options;
        var scale = context.PixelScale;

        root.Layout();

        // 1. Collect old named elements and snapshot each one into an offscreen texture.
        var oldElements = new List<(string Name, UIElement Element)>();
        CollectNamed(root, oldElements);

        var oldCaptures = new Dictionary<string, OldCapture>(StringComparer.Ordinal);
        var order = 0;
        var scratchRenderables = new HashSet<IRenderable>(ReferenceEqualityComparer.Instance);

        foreach (var (name, element) in oldElements)
        {
            if (oldCaptures.ContainsKey(name)) continue;
            var rect = BoundsOf(element);
            if (rect.Z <= 0 || rect.W <= 0) continue;

            GPUTexture? texture = null;
            var uvRect = new Vector4(0, 0, 1, 1);

            if (commands is not null)
            {
                scratchRenderables.Clear();
                element.CollectRenderables(scratchRenderables, stopAtNamed: true);
                if (scratchRenderables.Count > 0)
                {
                    var texSize = TextureSizeFor(rect.Z, rect.W, scale);
                    texture = Targets.Acquire(texSize);
                    uvRect = UvRectFor(rect.Z, rect.W, texSize, scale);
                    var logicalW = texSize.X / scale.X;
                    var logicalH = texSize.Y / scale.Y;
                    context.RenderSubtreeToTarget(commands, scratchRenderables, texture,
                        rect.X, rect.Y, logicalW, logicalH);
                }
            }

            oldCaptures[name] = new OldCapture(order++, rect, texture, uvRect);
        }

        // 2. Apply state mutation, flush reactive bindings, and lay out the new tree.
        pending.Update();
        Frame.Pump();
        root.Layout();

        // 3. Collect new named elements.
        var newElements = new List<(string Name, UIElement Element)>();
        CollectNamed(root, newElements);
        var newMap = new Dictionary<string, (int Order, UIElement Element, Vector4 Rect)>(StringComparer.Ordinal);
        foreach (var (name, element) in newElements)
        {
            if (newMap.ContainsKey(name)) continue;
            var rect = BoundsOf(element);
            if (rect.Z <= 0 || rect.W <= 0) continue;
            newMap[name] = (order++, element, rect);
        }

        // 4. Pair old and new by name into animated groups.
        var now = Frame.AnimationNow;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (name, oldCap) in oldCaptures)
        {
            seen.Add(name);
            var groupOpt = options.For(name);
            var hasNew = newMap.TryGetValue(name, out var newEntry);

            // If old isn't shown and new exists, we don't need to keep the old texture alive.
            var oldTexture = oldCap.Texture;
            if (hasNew && !groupOpt.ShowOld && oldTexture is not null)
            {
                Targets.Release(oldTexture);
                oldTexture = null;
            }

            var duration = groupOpt.Milliseconds ?? options.Milliseconds;
            var curve = groupOpt.Curve ?? options.Curve;

            _groups.Add(new Group
            {
                Name = name,
                Order = oldCap.Order,
                Options = groupOpt,
                StartTime = now,
                Duration = duration,
                Curve = curve,
                HasOld = true,
                OldRect = oldCap.Rect,
                OldTexture = oldTexture,
                OldUvRect = oldCap.UvRect,
                HasNew = hasNew,
                NewElement = hasNew ? newEntry.Element : null,
                NewRect = hasNew ? newEntry.Rect : oldCap.Rect
            });
        }

        foreach (var (name, newEntry) in newMap)
        {
            if (!seen.Add(name)) continue;
            var groupOpt = options.For(name);
            var duration = groupOpt.Milliseconds ?? options.Milliseconds;
            var curve = groupOpt.Curve ?? options.Curve;

            _groups.Add(new Group
            {
                Name = name,
                Order = newEntry.Order,
                Options = groupOpt,
                StartTime = now,
                Duration = duration,
                Curve = curve,
                HasOld = false,
                OldRect = newEntry.Rect,
                HasNew = true,
                NewElement = newEntry.Element,
                NewRect = newEntry.Rect
            });
        }

        if (_groups.Count == 0)
        {
            options.OnComplete?.Invoke();
            return;
        }

        _groups.Sort(static (a, b) =>
        {
            var z = a.Options.ZIndex.CompareTo(b.Options.ZIndex);
            return z != 0 ? z : a.Order.CompareTo(b.Order);
        });
        _onComplete = options.OnComplete;
    }

    private void Finish()
    {
        foreach (var group in _groups)
        {
            if (group.OldTexture is not null) Targets.Release(group.OldTexture);
            if (group.NewTexture is not null) Targets.Release(group.NewTexture);
        }

        _groups.Clear();
        _hidden.Clear();
        var callback = _onComplete;
        _onComplete = null;
        callback?.Invoke();
    }

    private static ViewTransitionGroupState Evaluate(Group group)
    {
        var eased = (float)group.Curve(group.Progress);
        var opt = group.Options;

        Vector4 currentRect;
        float oldOpacity;
        float newOpacity;
        var oldOffset = Vector2.Zero;
        var newOffset = Vector2.Zero;

        if (group.HasOld && group.HasNew)
        {
            currentRect = Vector4.Lerp(group.OldRect, group.NewRect, eased);
            oldOpacity = !opt.ShowOld ? 0f : (opt.Crossfade ? 1f - eased : 1f);
            newOpacity = opt.Crossfade ? eased : 1f;
            if (opt.OldExitSlide != Vector2.Zero)
                oldOffset = new Vector2(currentRect.Z * opt.OldExitSlide.X * eased,
                    currentRect.W * opt.OldExitSlide.Y * eased);
            if (opt.NewEnterSlide != Vector2.Zero)
                newOffset = new Vector2(currentRect.Z * opt.NewEnterSlide.X * (1f - eased),
                    currentRect.W * opt.NewEnterSlide.Y * (1f - eased));
        }
        else if (group.HasOld)
        {
            currentRect = group.OldRect;
            if (opt.OnlyOldExitSlide != Vector2.Zero)
            {
                oldOffset = new Vector2(currentRect.Z * opt.OnlyOldExitSlide.X * eased,
                    currentRect.W * opt.OnlyOldExitSlide.Y * eased);
                oldOpacity = opt.Crossfade ? 1f - eased : 1f;
            }
            else
            {
                oldOpacity = 1f - eased;
            }

            newOpacity = 0f;
        }
        else
        {
            currentRect = group.NewRect;
            oldOpacity = 0f;
            if (opt.OnlyNewEnterSlide != Vector2.Zero)
            {
                newOffset = new Vector2(currentRect.Z * opt.OnlyNewEnterSlide.X * (1f - eased),
                    currentRect.W * opt.OnlyNewEnterSlide.Y * (1f - eased));
                newOpacity = opt.Crossfade ? eased : 1f;
            }
            else
            {
                newOpacity = eased;
            }
        }

        return new ViewTransitionGroupState(
            group.Name,
            currentRect,
            group.OldRect,
            group.NewRect,
            group.HasOld,
            group.HasNew,
            oldOpacity,
            newOpacity,
            oldOffset,
            newOffset,
            opt.ZIndex,
            opt.Clip,
            opt.Fit,
            group.Progress);
    }

    private static void CollectNamed(UIElement element, List<(string Name, UIElement Element)> result)
    {
        if (!element.Visible || element.IsExiting) return;
        if (NormalizeName(element.ViewTransitionName) is { } name) result.Add((name, element));
        if (element is not Panel panel || element.IsSkipped) return;
        foreach (var child in panel.Children) CollectNamed(child, result);
    }

    internal static string? NormalizeName(string? name) =>
        string.IsNullOrWhiteSpace(name) || string.Equals(name, "none", StringComparison.OrdinalIgnoreCase)
            ? null
            : name;

    private static (float Width, float Height) SnapshotDrawSize(ViewTransitionFit fit, Vector4 groupRect, Vector4 capturedRect) =>
        fit switch
        {
            ViewTransitionFit.None => (capturedRect.Z, capturedRect.W),
            ViewTransitionFit.MatchWidth when capturedRect.Z > 1e-3f =>
                (groupRect.Z, capturedRect.W * (groupRect.Z / capturedRect.Z)),
            _ => (groupRect.Z, groupRect.W)
        };

    private static Vector4 BoundsOf(UIElement element) =>
        new(element.Computed.AbsoluteX, element.Computed.AbsoluteY, element.Computed.Width, element.Computed.Height);

    private static Vector2i TextureSizeFor(float width, float height, Vector2 scale) =>
        new(Math.Max(1, (int)MathF.Ceiling(width * scale.X)),
            Math.Max(1, (int)MathF.Ceiling(height * scale.Y)));

    private static Vector4 UvRectFor(float width, float height, Vector2i textureSize, Vector2 scale) =>
        new(0, 0,
            Math.Clamp(width * scale.X / textureSize.X, 0f, 1f),
            Math.Clamp(height * scale.Y / textureSize.Y, 0f, 1f));

    private sealed record Pending(UIElement Root, Action Update, ViewTransitionOptions Options);

    private readonly record struct OldCapture(int Order, Vector4 Rect, GPUTexture? Texture, Vector4 UvRect);

    private sealed class Group
    {
        public required string Name;
        public required int Order;
        public required ViewTransitionGroupOptions Options;
        public required double StartTime;
        public required double Duration;
        public required Func<double, double> Curve;
        public bool HasOld;
        public Vector4 OldRect;
        public GPUTexture? OldTexture;
        public Vector4 OldUvRect;
        public bool HasNew;
        public UIElement? NewElement;
        public Vector4 NewRect;
        public GPUTexture? NewTexture;
        public Vector4 NewUvRect;
        public double Progress;
        public readonly HashSet<IRenderable> NewRenderables = new(ReferenceEqualityComparer.Instance);
    }
}
