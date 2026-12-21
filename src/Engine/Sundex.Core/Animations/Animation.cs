using OpenTK.Mathematics;

namespace Sundex.Core.Animations;

public abstract class Animation(TimeSpan timespan)
{
    protected bool IsReset;

    protected Animation(int animationLengthMs) : this(TimeSpan.FromMilliseconds(animationLengthMs))
    {
    }

    public AnimationFeature Features { get; set; } = AnimationFeature.None;
    public bool AffectsChildren { get; set; } = true;
    public AnimationLoopingMode LoopingMode { get; set; } = AnimationLoopingMode.None;

    /// <summary>Start delay in milliseconds before the animation begins advancing.</summary>
    public float DelayMs { get; set; }

    /// <summary>Normalized (0–1) pivot on the renderable's box for animated scale and rotation; null for top-left.</summary>
    public Vector2? ScaleOrigin { get; set; }

    protected internal ISeekableStopwatch TimingStopwatch { get; } = new SeekableStopwatch();
    protected TimeSpan AnimationLength { get; set; } = timespan;
    protected Action? CallbackOnFinish { get; set; }

    public bool IsRunning => TimingStopwatch.IsRunning || (IsReset && !(IsReset = false));

    /// <summary>Side-effect-free check for whether this animation still needs frames to draw.</summary>
    public bool IsActive => TimingStopwatch.IsRunning || IsReset;

    /// <summary>
    ///     Gets the current position multiplication transform of this animation.
    /// </summary>
    /// <param name="renderable">The renderable the animation is used on.</param>
    /// <returns>A vector containing the transformations.</returns>
    public virtual Vector3 GetTransform_Multiply(Renderable renderable)
    {
        return Vector3.One;
    }

    /// <summary>
    ///     Gets the current position add transform of this animation.
    /// </summary>
    /// <param name="renderable">The renderable the animation is used on.</param>
    /// <returns>A vector containing the transformations.</returns>
    public virtual Vector3 GetTransform_Add(Renderable renderable)
    {
        return Vector3.Zero;
    }

    /// <summary>
    ///     Gets the current scale multiplication transform of this animation.
    /// </summary>
    /// <param name="renderable">The renderable the animation is used on.</param>
    /// <returns>A vector containing the scale.</returns>
    public virtual Vector3 GetScale_Multiply(Renderable renderable)
    {
        return Vector3.One;
    }

    /// <summary>
    ///     Gets the current scale add transform of this animation.
    /// </summary>
    /// <param name="renderable">The renderable the animation is used on.</param>
    /// <returns>A vector containing the scale.</returns>
    public virtual Vector3 GetScale_Add(Renderable renderable)
    {
        return Vector3.Zero;
    }

    /// <summary>
    ///     Gets the current rotation add transform on all axises.
    /// </summary>
    /// <param name="renderable">The renderable the animation is used on.</param>
    /// <returns>A vector containing the rotation.</returns>
    public virtual Vector3 GetRotation_XYZ(Renderable renderable)
    {
        return Vector3.Zero;
    }

    /// <summary>
    ///     Gets the current color add transform.
    /// </summary>
    /// <param name="renderable">The renderable the animation is used on.</param>
    /// <returns>A vector containing the color difference.</returns>
    public virtual Vector4 GetColor_Value(Renderable renderable)
    {
        return Vector4.Zero;
    }

    /// <summary>
    ///     Gets the current alpha subtract transform.
    /// </summary>
    /// <param name="renderable">The renderable the animation is used on.</param>
    /// <returns>A float representing the transparency to add.</returns>
    public virtual float GetAlphaDelta_Value(Renderable renderable)
    {
        return 0;
    }

    /// <summary>Animated border radius in pixels for <see cref="Renderer.Planes.IBorderRadius" /> renderables, or null to keep the element's own.</summary>
    public virtual float? GetBorderRadius(Renderable renderable) => null;

    /// <summary>Animated backdrop blur strength, or null to keep the element's own.</summary>
    public virtual float? GetBlur(Renderable renderable) => null;

    /// <summary>
    ///     Executes a given animation.
    /// </summary>
    public virtual void Start()
    {
        TimingStopwatch.Restart();
    }

    public virtual void Reset()
    {
        TimingStopwatch.Reset();
        IsReset = true;
    }

    /// <summary>Jumps to the end of the animation and stops its clock (used under reduced motion).</summary>
    public virtual void Finish()
    {
        TimingStopwatch.Stop();
        TimingStopwatch.Seek((long)Math.Ceiling(DelayMs + AnimationLength.TotalMilliseconds));
    }
}