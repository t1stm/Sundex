using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Render3D.Animation;

/// <summary>Per-joint blend weights in <c>[0, 1]</c> for layered animation masking (e.g. upper-body aiming).</summary>
public sealed class BoneMask
{
    public float[] Weights { get; }

    public BoneMask(int jointCount, float defaultWeight = 0f)
    {
        Weights = new float[jointCount];
        if (defaultWeight != 0f) Array.Fill(Weights, Math.Clamp(defaultWeight, 0f, 1f));
    }

    /// <summary>Creates a mask enabling <paramref name="rootJoint" /> and every descendant in <paramref name="skeleton" />.</summary>
    public static BoneMask FromSubtree(CookedSkeleton skeleton, int rootJoint, float weight = 1f)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        var mask = new BoneMask(skeleton.JointCount);
        if ((uint)rootJoint >= (uint)skeleton.JointCount) return mask;

        var w = Math.Clamp(weight, 0f, 1f);
        var parents = skeleton.ParentIndices;
        for (var j = 0; j < skeleton.JointCount; j++)
        {
            var cur = j;
            while (cur >= 0)
            {
                if (cur == rootJoint)
                {
                    mask.Weights[j] = w;
                    break;
                }
                cur = parents[cur];
            }
        }
        return mask;
    }
}

/// <summary>Zero-allocation TRS pose blending helpers (full blend and masked overlay blend).</summary>
public static class AnimationBlender
{
    public static void Blend(SkeletonPose a, SkeletonPose b, float weight, SkeletonPose output)
    {
        var w = Math.Clamp(weight, 0f, 1f);
        if (w <= 0f) { output.CopyFrom(a); return; }
        if (w >= 1f) { output.CopyFrom(b); return; }

        var count = output.JointCount;
        for (var j = 0; j < count; j++)
        {
            output.Translations[j] = Vector3.Lerp(a.Translations[j], b.Translations[j], w);
            output.Rotations[j] = ClipSampler.SlerpShortest(a.Rotations[j], b.Rotations[j], w);
            output.Scales[j] = Vector3.Lerp(a.Scales[j], b.Scales[j], w);
        }
    }

    public static void BlendMasked(SkeletonPose basePose, SkeletonPose layerPose, BoneMask mask, float layerWeight, SkeletonPose output)
    {
        var globalW = Math.Clamp(layerWeight, 0f, 1f);
        if (globalW <= 0f) { output.CopyFrom(basePose); return; }

        var count = output.JointCount;
        var maskWeights = mask.Weights;
        for (var j = 0; j < count; j++)
        {
            var w = j < maskWeights.Length ? Math.Clamp(maskWeights[j] * globalW, 0f, 1f) : 0f;
            if (w <= 0f)
            {
                output.Translations[j] = basePose.Translations[j];
                output.Rotations[j] = basePose.Rotations[j];
                output.Scales[j] = basePose.Scales[j];
            }
            else if (w >= 1f)
            {
                output.Translations[j] = layerPose.Translations[j];
                output.Rotations[j] = layerPose.Rotations[j];
                output.Scales[j] = layerPose.Scales[j];
            }
            else
            {
                output.Translations[j] = Vector3.Lerp(basePose.Translations[j], layerPose.Translations[j], w);
                output.Rotations[j] = ClipSampler.SlerpShortest(basePose.Rotations[j], layerPose.Rotations[j], w);
                output.Scales[j] = Vector3.Lerp(basePose.Scales[j], layerPose.Scales[j], w);
            }
        }
    }
}

/// <summary>1D locomotion blend space (e.g. Idle -> Walk -> Run driven by scalar speed) with phase synchronization.</summary>
public sealed class BlendSpace1D
{
    private readonly (float Parameter, ClipSampler Sampler)[] _entries;
    private readonly SkeletonPose _scratchA;
    private readonly SkeletonPose _scratchB;
    private float _normalizedPhase;

    public float Parameter { get; set; }

    public BlendSpace1D(CookedSkeleton skeleton, ReadOnlySpan<(float Parameter, CookedAnimationClip Clip)> clips)
    {
        if (clips.IsEmpty) throw new ArgumentException("BlendSpace1D requires at least one clip.", nameof(clips));
        var list = new (float Parameter, ClipSampler Sampler)[clips.Length];
        for (var i = 0; i < clips.Length; i++)
            list[i] = (clips[i].Parameter, new ClipSampler(clips[i].Clip, loop: true));
        Array.Sort(list, static (x, y) => x.Parameter.CompareTo(y.Parameter));
        _entries = list;
        _scratchA = new SkeletonPose(skeleton);
        _scratchB = new SkeletonPose(skeleton);
    }

    public void Update(float deltaSeconds, SkeletonPose output, Action<AnimationEvent>? onEvent = null)
    {
        if (_entries.Length == 1)
        {
            _entries[0].Sampler.AdvanceAndSample(deltaSeconds, output, onEvent);
            return;
        }

        // Find bracketing entries.
        var idxA = 0;
        var idxB = 0;
        var alpha = 0f;
        if (Parameter <= _entries[0].Parameter)
        {
            idxA = idxB = 0;
        }
        else if (Parameter >= _entries[^1].Parameter)
        {
            idxA = idxB = _entries.Length - 1;
        }
        else
        {
            for (var i = 0; i < _entries.Length - 1; i++)
            {
                if (Parameter >= _entries[i].Parameter && Parameter <= _entries[i + 1].Parameter)
                {
                    idxA = i;
                    idxB = i + 1;
                    var span = _entries[idxB].Parameter - _entries[idxA].Parameter;
                    alpha = span > 1e-6f ? (Parameter - _entries[idxA].Parameter) / span : 0f;
                    break;
                }
            }
        }

        var samplerA = _entries[idxA].Sampler;
        var samplerB = _entries[idxB].Sampler;

        // Phase-sync both clips so footsteps stay aligned across Walk <-> Run transitions.
        var durA = MathF.Max(samplerA.Clip.DurationSeconds, 1e-4f);
        var durB = MathF.Max(samplerB.Clip.DurationSeconds, 1e-4f);
        var blendedDuration = durA + (durB - durA) * alpha;
        _normalizedPhase = (_normalizedPhase + deltaSeconds / blendedDuration) % 1f;
        if (_normalizedPhase < 0f) _normalizedPhase += 1f;

        if (idxA == idxB || alpha <= 1e-4f)
        {
            samplerA.SampleAt(_normalizedPhase * durA, output);
            return;
        }
        if (alpha >= 1f - 1e-4f)
        {
            samplerB.SampleAt(_normalizedPhase * durB, output);
            return;
        }

        samplerA.SampleAt(_normalizedPhase * durA, _scratchA);
        samplerB.SampleAt(_normalizedPhase * durB, _scratchB);
        AnimationBlender.Blend(_scratchA, _scratchB, alpha, output);
    }
}

/// <summary>2D directional blend space (e.g. strafe X / forward Y locomotion) using smooth inverse-distance weights.</summary>
public sealed class BlendSpace2D
{
    private readonly (Vector2 Point, ClipSampler Sampler)[] _entries;
    private readonly float[] _weights;
    private readonly SkeletonPose _scratch;
    private float _normalizedPhase;

    public Vector2 Parameter { get; set; }

    public BlendSpace2D(CookedSkeleton skeleton, ReadOnlySpan<(Vector2 Point, CookedAnimationClip Clip)> clips)
    {
        if (clips.IsEmpty) throw new ArgumentException("BlendSpace2D requires at least one clip.", nameof(clips));
        _entries = new (Vector2, ClipSampler)[clips.Length];
        for (var i = 0; i < clips.Length; i++)
            _entries[i] = (clips[i].Point, new ClipSampler(clips[i].Clip, loop: true));
        _weights = new float[clips.Length];
        _scratch = new SkeletonPose(skeleton);
    }

    public void Update(float deltaSeconds, SkeletonPose output)
    {
        if (_entries.Length == 1)
        {
            _entries[0].Sampler.AdvanceAndSample(deltaSeconds, output);
            return;
        }

        var sumW = 0f;
        var exactIdx = -1;
        for (var i = 0; i < _entries.Length; i++)
        {
            var d2 = (Parameter - _entries[i].Point).LengthSquared;
            if (d2 < 1e-6f)
            {
                exactIdx = i;
                break;
            }
            var w = 1f / d2;
            _weights[i] = w;
            sumW += w;
        }

        if (exactIdx >= 0)
        {
            Array.Clear(_weights);
            _weights[exactIdx] = 1f;
        }
        else if (sumW > 0f)
        {
            var inv = 1f / sumW;
            for (var i = 0; i < _weights.Length; i++) _weights[i] *= inv;
        }

        var blendedDur = 0f;
        for (var i = 0; i < _entries.Length; i++)
            blendedDur += MathF.Max(_entries[i].Sampler.Clip.DurationSeconds, 1e-4f) * _weights[i];
        blendedDur = MathF.Max(blendedDur, 1e-4f);

        _normalizedPhase = (_normalizedPhase + deltaSeconds / blendedDur) % 1f;
        if (_normalizedPhase < 0f) _normalizedPhase += 1f;

        // Progressive normalized blend across all active entries without extra allocations.
        var accumW = 0f;
        for (var i = 0; i < _entries.Length; i++)
        {
            var w = _weights[i];
            if (w <= 1e-4f) continue;
            var dur = MathF.Max(_entries[i].Sampler.Clip.DurationSeconds, 1e-4f);
            if (accumW <= 0f)
            {
                _entries[i].Sampler.SampleAt(_normalizedPhase * dur, output);
                accumW = w;
            }
            else
            {
                _entries[i].Sampler.SampleAt(_normalizedPhase * dur, _scratch);
                accumW += w;
                AnimationBlender.Blend(output, _scratch, w / accumW, output);
            }
        }
    }
}
