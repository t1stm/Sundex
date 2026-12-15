using Sundex.Engine.Renderer.Assets;

namespace Sundex.Render3D.Animation;

/// <summary>One named state in an <see cref="AnimationStateMachine" />, backed by a clip, 1D blend space, or 2D blend space.</summary>
public sealed class AnimationState
{
    public string Name { get; }
    public ClipSampler? Clip { get; }
    public BlendSpace1D? Blend1D { get; }
    public BlendSpace2D? Blend2D { get; }

    public AnimationState(string name, ClipSampler clip) { Name = name; Clip = clip; }
    public AnimationState(string name, BlendSpace1D blend1D) { Name = name; Blend1D = blend1D; }
    public AnimationState(string name, BlendSpace2D blend2D) { Name = name; Blend2D = blend2D; }

    internal bool Update(float dt, SkeletonPose pose, Action<AnimationEvent>? onEvent)
    {
        if (Clip is not null) return Clip.AdvanceAndSample(dt, pose, onEvent);
        if (Blend1D is not null) { Blend1D.Update(dt, pose, onEvent); return false; }
        if (Blend2D is not null) { Blend2D.Update(dt, pose); return false; }
        return false;
    }

    internal void Reset() => Clip?.Reset();
}

/// <summary>
///     Zero-allocation skeletal animation state machine supporting smooth cross-fade transitions,
///     1D/2D blend spaces, layered bone-masked overlay animations, animation events, and optional root motion.
/// </summary>
public sealed class AnimationStateMachine
{
    private readonly Dictionary<string, AnimationState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly SkeletonPose _fromPose;
    private readonly SkeletonPose _toPose;
    private readonly SkeletonPose _overlayPose;

    private AnimationState? _current;
    private AnimationState? _previous;
    private float _fadeElapsed;
    private float _fadeDuration;

    private ClipSampler? _overlaySampler;
    private BoneMask? _overlayMask;
    private float _overlayWeight;

    public CookedSkeleton Skeleton { get; }
    public AnimationState? CurrentState => _current;
    public bool IsTransitioning => _previous is not null && _fadeDuration > 0f;
    public RootMotionExtractor? RootMotion { get; set; }
    public RootMotionDelta LastRootMotion { get; private set; }
    public event Action<AnimationEvent>? OnEvent;

    public AnimationStateMachine(CookedSkeleton skeleton)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        Skeleton = skeleton;
        _fromPose = new SkeletonPose(skeleton);
        _toPose = new SkeletonPose(skeleton);
        _overlayPose = new SkeletonPose(skeleton);
    }

    public AnimationState AddClipState(string name, CookedAnimationClip clip, bool loop = true, ReadOnlySpan<AnimationEvent> events = default)
    {
        var sampler = new ClipSampler(clip, loop);
        foreach (var e in events) sampler.Events.Add(e);
        var state = new AnimationState(name, sampler);
        _states[name] = state;
        _current ??= state;
        return state;
    }

    public AnimationState AddBlendSpace1D(string name, BlendSpace1D blendSpace)
    {
        var state = new AnimationState(name, blendSpace);
        _states[name] = state;
        _current ??= state;
        return state;
    }

    public AnimationState AddBlendSpace2D(string name, BlendSpace2D blendSpace)
    {
        var state = new AnimationState(name, blendSpace);
        _states[name] = state;
        _current ??= state;
        return state;
    }

    /// <summary>Starts a smooth cross-fade transition to <paramref name="stateName" /> over <paramref name="durationSeconds" />.</summary>
    public void CrossFade(string stateName, float durationSeconds = 0.2f, bool restartTarget = true)
    {
        if (!_states.TryGetValue(stateName, out var target))
            throw new KeyNotFoundException($"Animation state '{stateName}' is not registered.");
        if (ReferenceEquals(target, _current) && !IsTransitioning) return;

        if (durationSeconds <= 1e-4f || _current is null)
        {
            _previous = null;
            _current = target;
            if (restartTarget) _current.Reset();
            _fadeDuration = 0f;
            _fadeElapsed = 0f;
            RootMotion?.Reset();
            return;
        }

        _previous = _current;
        _current = target;
        if (restartTarget) _current.Reset();
        _fadeElapsed = 0f;
        _fadeDuration = durationSeconds;
    }

    /// <summary>Configures a masked overlay animation layer (e.g., upper-body aiming/swinging onto locomotion).</summary>
    public void SetOverlayLayer(CookedAnimationClip? clip, BoneMask? mask, float weight, bool loop = true)
    {
        if (clip is null || mask is null || weight <= 0f)
        {
            _overlaySampler = null;
            _overlayMask = null;
            _overlayWeight = 0f;
            return;
        }
        _overlaySampler = new ClipSampler(clip, loop);
        _overlayMask = mask;
        _overlayWeight = Math.Clamp(weight, 0f, 1f);
    }

    public void SetOverlayWeight(float weight) => _overlayWeight = Math.Clamp(weight, 0f, 1f);

    public void Update(float deltaSeconds, SkeletonPose output)
    {
        if (_current is null)
        {
            output.ResetToBindPose();
            LastRootMotion = default;
            return;
        }

        var eventHandler = OnEvent;
        var wrapped = false;
        if (_previous is not null && _fadeDuration > 0f)
        {
            _fadeElapsed += deltaSeconds;
            var alpha = Math.Clamp(_fadeElapsed / _fadeDuration, 0f, 1f);
            _previous.Update(deltaSeconds, _fromPose, null);
            wrapped = _current.Update(deltaSeconds, _toPose, eventHandler);
            AnimationBlender.Blend(_fromPose, _toPose, alpha, output);

            if (_fadeElapsed >= _fadeDuration)
            {
                _previous = null;
                _fadeDuration = 0f;
            }
        }
        else
        {
            wrapped = _current.Update(deltaSeconds, output, eventHandler);
        }

        if (_overlaySampler is not null && _overlayMask is not null && _overlayWeight > 0f)
        {
            _overlaySampler.AdvanceAndSample(deltaSeconds, _overlayPose, eventHandler);
            AnimationBlender.BlendMasked(output, _overlayPose, _overlayMask, _overlayWeight, output);
        }

        LastRootMotion = RootMotion is not null ? RootMotion.Extract(output, clipLooped: wrapped) : default;
    }
}
