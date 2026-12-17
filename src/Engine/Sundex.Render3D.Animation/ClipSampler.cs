using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Render3D.Animation;

/// <summary>A named event placed at a normalized clip time in <c>[0, 1]</c> (e.g. <c>"footstep_left"</c>).</summary>
public readonly record struct AnimationEvent(float NormalizedTime, string Name);

/// <summary>
///     Evaluates a <see cref="CookedAnimationClip" /> into a <see cref="SkeletonPose" /> using cached binary-search
///     keyframe lookup, Step / Linear / CubicSpline interpolation, looping/clamping, and normalized event dispatch.
/// </summary>
public sealed class ClipSampler
{
    private readonly int[] _cursors;

    public CookedAnimationClip Clip { get; }
    public bool Loop { get; set; } = true;
    public float Speed { get; set; } = 1f;
    public float TimeSeconds { get; set; }
    public List<AnimationEvent> Events { get; } = [];

    public float NormalizedTime => Clip.DurationSeconds > 1e-6f
        ? Math.Clamp(TimeSeconds / Clip.DurationSeconds, 0f, 1f)
        : 0f;

    public ClipSampler(CookedAnimationClip clip, bool loop = true)
    {
        ArgumentNullException.ThrowIfNull(clip);
        Clip = clip;
        Loop = loop;
        _cursors = new int[clip.Channels.Length];
    }

    public void Reset(float timeSeconds = 0f)
    {
        TimeSeconds = timeSeconds;
        Array.Clear(_cursors);
    }

    /// <summary>True if the most recent <see cref="AdvanceAndSample" /> call wrapped across the loop boundary.</summary>
    public bool LastStepWrapped { get; private set; }

    /// <summary>Advances playback by <paramref name="deltaSeconds" />, fires crossed events, and samples into <paramref name="pose" />.</summary>
    public bool AdvanceAndSample(float deltaSeconds, SkeletonPose pose, Action<AnimationEvent>? onEvent = null)
    {
        var duration = Clip.DurationSeconds;
        var prevNorm = NormalizedTime;
        var dt = deltaSeconds * Speed;

        if (duration <= 1e-6f)
        {
            TimeSeconds = 0f;
            LastStepWrapped = false;
            SampleAt(0f, pose);
            return false;
        }

        var rawNext = TimeSeconds + dt;
        var wrapped = false;
        if (Loop)
        {
            if (rawNext >= duration || rawNext < 0f)
            {
                wrapped = true;
                rawNext %= duration;
                if (rawNext < 0f) rawNext += duration;
            }
        }
        else
        {
            rawNext = Math.Clamp(rawNext, 0f, duration);
        }

        TimeSeconds = rawNext;
        LastStepWrapped = wrapped;
        var currNorm = Math.Clamp(rawNext / duration, 0f, 1f);

        if (onEvent is not null && Events.Count > 0 && MathF.Abs(dt) > 0f)
            FireCrossedEvents(prevNorm, currNorm, dt > 0f, wrapped, onEvent);

        SampleAt(TimeSeconds, pose);
        return wrapped;
    }

    /// <summary>Samples the clip at <paramref name="timeSeconds" /> without mutating <see cref="TimeSeconds" />.</summary>
    public void SampleAt(float timeSeconds, SkeletonPose pose, bool resetToBindFirst = true)
    {
        if (resetToBindFirst) pose.ResetToBindPose();

        var duration = Clip.DurationSeconds;
        var t = duration > 1e-6f
            ? (Loop ? ModPositive(timeSeconds, duration) : Math.Clamp(timeSeconds, 0f, duration))
            : 0f;

        var channels = Clip.Channels;
        var jointCount = pose.JointCount;

        for (var c = 0; c < channels.Length; c++)
        {
            var ch = channels[c];
            if ((uint)ch.JointIndex >= (uint)jointCount) continue;
            var times = ch.Times;
            if (times.Length == 0) continue;

            var keyIndex = FindKeyframeIndex(times, t, ref _cursors[c]);
            var values = ch.Values;

            switch (ch.Target)
            {
                case CookedAnimationTarget.Translation:
                    pose.Translations[ch.JointIndex] = SampleVec3(ch.Interpolation, times, values, keyIndex, t);
                    break;
                case CookedAnimationTarget.Scale:
                    pose.Scales[ch.JointIndex] = SampleVec3(ch.Interpolation, times, values, keyIndex, t);
                    break;
                case CookedAnimationTarget.Rotation:
                    pose.Rotations[ch.JointIndex] = SampleQuat(ch.Interpolation, times, values, keyIndex, t);
                    break;
            }
        }
    }

    private void FireCrossedEvents(float prevNorm, float currNorm, bool forward, bool wrapped, Action<AnimationEvent> onEvent)
    {
        for (var i = 0; i < Events.Count; i++)
        {
            var ev = Events[i];
            var et = ev.NormalizedTime;
            bool crossed;
            if (forward)
                crossed = wrapped ? (et > prevNorm || et <= currNorm) : (et > prevNorm && et <= currNorm);
            else
                crossed = wrapped ? (et < prevNorm || et >= currNorm) : (et < prevNorm && et >= currNorm);

            if (crossed) onEvent(ev);
        }
    }

    private static int FindKeyframeIndex(float[] times, float t, ref int cursor)
    {
        var last = times.Length - 1;
        if (last <= 0 || t <= times[0])
        {
            cursor = 0;
            return 0;
        }
        if (t >= times[last])
        {
            cursor = last - 1;
            return last;
        }

        // Fast path: check cached cursor and its immediate successor first (O(1) during sequential playback).
        if ((uint)cursor < (uint)last && t >= times[cursor] && t < times[cursor + 1])
            return cursor;
        if ((uint)(cursor + 1) < (uint)last && t >= times[cursor + 1] && t < times[cursor + 2])
        {
            cursor++;
            return cursor;
        }

        // Binary search fallback on seeks or loop wraps.
        int lo = 0, hi = last;
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) >> 1;
            if (times[mid] <= t) lo = mid;
            else hi = mid;
        }
        cursor = lo;
        return lo;
    }

    private static Vector3 SampleVec3(CookedAnimationInterpolation interp, float[] times, float[] values, int k0, float t)
    {
        var last = times.Length - 1;
        if (interp == CookedAnimationInterpolation.CubicSpline)
        {
            if (k0 >= last || times.Length == 1)
                return ReadVec3(values, Math.Min(k0, last) * 9 + 3);
            var dt = times[k0 + 1] - times[k0];
            if (dt <= 1e-7f) return ReadVec3(values, k0 * 9 + 3);
            var s = Math.Clamp((t - times[k0]) / dt, 0f, 1f);
            var p0 = ReadVec3(values, k0 * 9 + 3);
            var m0 = ReadVec3(values, k0 * 9 + 6) * dt;
            var p1 = ReadVec3(values, (k0 + 1) * 9 + 3);
            var m1 = ReadVec3(values, (k0 + 1) * 9 + 0) * dt;
            return HermiteVec3(p0, m0, p1, m1, s);
        }

        if (k0 >= last || interp == CookedAnimationInterpolation.Step || times.Length == 1)
            return ReadVec3(values, Math.Min(k0, last) * 3);

        var span = times[k0 + 1] - times[k0];
        var alpha = span > 1e-7f ? Math.Clamp((t - times[k0]) / span, 0f, 1f) : 0f;
        return Vector3.Lerp(ReadVec3(values, k0 * 3), ReadVec3(values, (k0 + 1) * 3), alpha);
    }

    private static Quaternion SampleQuat(CookedAnimationInterpolation interp, float[] times, float[] values, int k0, float t)
    {
        var last = times.Length - 1;
        if (interp == CookedAnimationInterpolation.CubicSpline)
        {
            if (k0 >= last || times.Length == 1)
                return NormalizeSafe(ReadQuat(values, Math.Min(k0, last) * 12 + 4));
            var dt = times[k0 + 1] - times[k0];
            if (dt <= 1e-7f) return NormalizeSafe(ReadQuat(values, k0 * 12 + 4));
            var s = Math.Clamp((t - times[k0]) / dt, 0f, 1f);
            var p0 = ReadVec4(values, k0 * 12 + 4);
            var m0 = ReadVec4(values, k0 * 12 + 8) * dt;
            var p1 = ReadVec4(values, (k0 + 1) * 12 + 4);
            var m1 = ReadVec4(values, (k0 + 1) * 12 + 0) * dt;
            var r = HermiteVec4(p0, m0, p1, m1, s);
            return NormalizeSafe(new Quaternion(r.X, r.Y, r.Z, r.W));
        }

        if (k0 >= last || interp == CookedAnimationInterpolation.Step || times.Length == 1)
            return NormalizeSafe(ReadQuat(values, Math.Min(k0, last) * 4));

        var span = times[k0 + 1] - times[k0];
        var alpha = span > 1e-7f ? Math.Clamp((t - times[k0]) / span, 0f, 1f) : 0f;
        var q0 = NormalizeSafe(ReadQuat(values, k0 * 4));
        var q1 = NormalizeSafe(ReadQuat(values, (k0 + 1) * 4));
        return SlerpShortest(q0, q1, alpha);
    }

    internal static Quaternion SlerpShortest(Quaternion a, Quaternion b, float t)
    {
        if (a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W < 0f)
            b = new Quaternion(-b.X, -b.Y, -b.Z, -b.W);
        return NormalizeSafe(Quaternion.Slerp(a, b, t));
    }

    private static Vector3 HermiteVec3(Vector3 p0, Vector3 m0, Vector3 p1, Vector3 m1, float s)
    {
        var s2 = s * s;
        var s3 = s2 * s;
        return (2f * s3 - 3f * s2 + 1f) * p0
             + (s3 - 2f * s2 + s) * m0
             + (-2f * s3 + 3f * s2) * p1
             + (s3 - s2) * m1;
    }

    private static Vector4 HermiteVec4(Vector4 p0, Vector4 m0, Vector4 p1, Vector4 m1, float s)
    {
        var s2 = s * s;
        var s3 = s2 * s;
        return (2f * s3 - 3f * s2 + 1f) * p0
             + (s3 - 2f * s2 + s) * m0
             + (-2f * s3 + 3f * s2) * p1
             + (s3 - s2) * m1;
    }

    private static Vector3 ReadVec3(float[] v, int o) =>
        o + 2 < v.Length ? new Vector3(v[o], v[o + 1], v[o + 2]) : Vector3.Zero;

    private static Vector4 ReadVec4(float[] v, int o) =>
        o + 3 < v.Length ? new Vector4(v[o], v[o + 1], v[o + 2], v[o + 3]) : new Vector4(0, 0, 0, 1);

    private static Quaternion ReadQuat(float[] v, int o) =>
        o + 3 < v.Length ? new Quaternion(v[o], v[o + 1], v[o + 2], v[o + 3]) : Quaternion.Identity;

    private static Quaternion NormalizeSafe(Quaternion q) =>
        q.LengthSquared > 1e-12f ? Quaternion.Normalize(q) : Quaternion.Identity;

    private static float ModPositive(float value, float period)
    {
        var m = value % period;
        return m < 0f ? m + period : m;
    }
}
