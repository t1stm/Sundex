using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D;

/// <summary>
///     Finds the lamps that moved, switched or changed colour, and keeps where their light was and is for a moment, for
///     the radiance cache and the denoiser to forget old light there. Lists of lights have no identities, so lights are
///     matched by their order.
/// </summary>
internal sealed class LightChanges
{
    /// <summary>Must match RT_MAX_LIGHT_CHANGES in r3d_rt_light_changes.</summary>
    private const int MaxChanges = 16;
    private const int MaxChangedLights = 8;
    private const float TrustRate = 0.85f; // accumulates quickly once the toggle frame flushes multi-bounce cache light
    private const float UntrustedFrames = 1.15f; // wipes stale history once on the toggle frame instead of 4 frames in a row
    private const float TrustedSeconds = 0.5f; // from which on a change no longer matters
    private const float Reach = 64f; // meters from the camera that light has to come within
    private const float JumpMeters = 1f; // a light that moves this far, or turns this far, in one frame lights somewhere else
    private const float JumpDegrees = 15f;
    private const float JumpColor = 0.5f; // relative
    private const float MergeMeters = 0.3f;
    private const float MergeDegrees = 8f;

    private readonly List<Vector4> _bounds = [];
    private readonly List<LightShade> _shades = [];
    private readonly List<Volume> _changes = [];
    private readonly List<(Vector4 Bounds, float Amount)> _noted = [];
    private bool _seeded;

    /// <summary>What the shaders read.</summary>
    public Uniforms Current { get; private set; }

    /// <summary>True on the frame a light jumped, toggled on/off, or was newly noted (Trusted.X &lt;= 0).</summary>
    public bool HasFreshJump { get; private set; }

    /// <summary>
    ///     True only on the single frame a light was added/removed, sharply changed color/intensity, or was explicitly
    ///     noted via <see cref="Note" /> — never during continuous camera/flashlight movement or rotation.
    /// </summary>
    public bool HasDiscreteToggle { get; private set; }

    /// <summary>
    ///     Compares the lights with the last call's. Returns whether so many changed that the whole cache should refresh
    ///     instead.
    /// </summary>
    public bool Update(ReadOnlySpan<Vector4> bounds, ReadOnlySpan<LightShade> shades, Vector3 camera, float dt)
    {
        for (var i = _changes.Count - 1; i >= 0; i--)
        {
            var volume = _changes[i];
            volume.Trusted.X += dt * TrustRate;
            if (volume.Trusted.X >= TrustedSeconds) _changes.RemoveAt(i);
            else _changes[i] = volume;
        }

        var many = false;
        var discreteToggle = false;
        if (_seeded)
        {
            var oldBounds = CollectionsMarshal.AsSpan(_bounds);
            var oldShades = CollectionsMarshal.AsSpan(_shades);
            if (oldBounds.Length == bounds.Length)
            {
                var changed = 0;
                for (var i = 0; i < bounds.Length; i++)
                {
                    if (Same(oldBounds[i], oldShades[i], bounds[i], shades[i])) continue;
                    // As many frames of light still hold as the light would take to be somewhere else entirely.
                    var trusted = dt * (1f / Jump(oldBounds[i], oldShades[i], bounds[i], shades[i]) - UntrustedFrames);
                    if (Add(oldBounds[i], oldShades[i], trusted, camera) | Add(bounds[i], shades[i], trusted, camera))
                    {
                        changed++;
                        if (ColorJump(oldShades[i], shades[i]) >= 1f) discreteToggle = true;
                    }
                    // Only now, so that slow changes add up until they count.
                    oldBounds[i] = bounds[i];
                    oldShades[i] = shades[i];
                }
                many = changed > MaxChangedLights;
            }
            else
            {
                // Lights were added or removed somewhere: what differs between the matching start and end of both lists.
                var shorter = Math.Min(oldBounds.Length, bounds.Length);
                var start = 0;
                while (start < shorter && Same(oldBounds[start], oldShades[start], bounds[start], shades[start])) start++;
                var end = 0;
                while (end < shorter - start && Same(oldBounds[^(end + 1)], oldShades[^(end + 1)], bounds[^(end + 1)], shades[^(end + 1)])) end++;
                var changed = 0;
                var untrusted = dt * (1f - UntrustedFrames);
                for (var i = start; i < oldBounds.Length - end; i++)
                    if (Add(oldBounds[i], oldShades[i], untrusted, camera)) changed++;
                for (var i = start; i < bounds.Length - end; i++)
                    if (Add(bounds[i], shades[i], untrusted, camera)) changed++;
                if (changed > 0) discreteToggle = true;
                many = changed > MaxChangedLights;
                Copy(bounds, shades);
            }
        }
        else Copy(bounds, shades);

        foreach (var (at, amount) in _noted)
            if (Add(at, default, dt * (1f / amount - UntrustedFrames), camera) && amount >= 0.5f)
                discreteToggle = true;
        _noted.Clear();

        _seeded = true;
        var current = new Uniforms { Count = (uint)_changes.Count };
        var freshJump = false;
        for (var i = 0; i < _changes.Count; i++)
        {
            current.Items[i] = _changes[i];
            if (_changes[i].Trusted.X <= 0f) freshJump = true;
        }
        Current = current;
        HasFreshJump = freshJump;
        HasDiscreteToggle = discreteToggle;
        return many;
    }

    /// <summary>
    ///     Counts a change of light that no lamp shows, such as an object that starts to glow, with the next
    ///     <see cref="Update" />.
    /// </summary>
    /// <param name="amount">How much of the light there changed, from 0 to 1.</param>
    public void Note(Vector3 center, float radius, float amount)
    {
        // Without ray tracing nothing takes them.
        if (_noted.Count < MaxChanges) _noted.Add((new Vector4(center, radius), Math.Clamp(amount, 0.01f, 1f)));
    }

    private void Copy(ReadOnlySpan<Vector4> bounds, ReadOnlySpan<LightShade> shades)
    {
        _bounds.Clear();
        _shades.Clear();
        _bounds.AddRange(bounds);
        _shades.AddRange(shades);
    }

    private static bool Same(Vector4 a, in LightShade sa, Vector4 b, in LightShade sb)
    {
        if ((a.Xyz - b.Xyz).LengthSquared > 0.05f * 0.05f || MathF.Abs(a.W - b.W) > 0.1f * MathF.Max(a.W, b.W)) return false;
        var ca = sa.ColorIntensity.Xyz * sa.ColorIntensity.W;
        var cb = sb.ColorIntensity.Xyz * sb.ColorIntensity.W;
        if ((ca - cb).LengthSquared > 0.1f * 0.1f * MathF.Max(ca.LengthSquared, cb.LengthSquared)) return false;
        var (da, cosA) = Cone(sa);
        var (db, cosB) = Cone(sb);
        return (da - db).LengthSquared < 0.01f * 0.01f && MathF.Abs(cosA - cosB) < 0.01f;
    }

    private static float ColorJump(in LightShade sa, in LightShade sb)
    {
        var ca = sa.ColorIntensity.Xyz * sa.ColorIntensity.W;
        var cb = sb.ColorIntensity.Xyz * sb.ColorIntensity.W;
        return (ca - cb).Length / MathF.Max(MathF.Max(ca.Length, cb.Length), 1e-6f) / JumpColor;
    }

    // How much of a light's reach changed, from 0 to 1.
    private static float Jump(Vector4 a, in LightShade sa, Vector4 b, in LightShade sb)
    {
        var color = ColorJump(in sa, in sb);
        var angle = MathHelper.RadiansToDegrees((Cone(sa).Direction - Cone(sb).Direction).Length);
        return Math.Clamp(MathF.Max(MathF.Max((a.Xyz - b.Xyz).Length / JumpMeters, angle / JumpDegrees), color), 0.01f, 1f);
    }

    // The direction, and the cosine of the outer half angle, or a zero direction and -2 for point lights.
    private static (Vector3 Direction, float CosOuter) Cone(in LightShade shade)
    {
        var scale = shade.SpotDirScale.Xyz.Length;
        return scale > 1e-6f ? (shade.SpotDirScale.Xyz / scale, -shade.SpotDirScale.W / scale) : (Vector3.Zero, -2f);
    }

    // Whether the light reaches near the camera.
    private bool Add(Vector4 bounds, in LightShade shade, float trusted, Vector3 camera)
    {
        if ((bounds.Xyz - camera).Length - bounds.W > Reach) return false;
        var (direction, cosOuter) = Cone(shade);
        for (var i = 0; i < _changes.Count; i++)
        {
            var known = _changes[i];
            if (MathF.Abs(known.PosRadius.W - bounds.W) > 0.01f || (known.PosRadius.Xyz - bounds.Xyz).Length > MergeMeters) continue;
            if ((cosOuter < -1f) != (known.DirCosOuter.W < -1f)) continue;
            if (cosOuter >= -1f && Vector3.Dot(known.DirCosOuter.Xyz, direction) < MathF.Cos(MathHelper.DegreesToRadians(MergeDegrees))) continue;
            known.Trusted.X = MathF.Min(known.Trusted.X, trusted);
            _changes[i] = known;
            return true;
        }

        if (_changes.Count == MaxChanges)
        {
            var oldest = 0;
            for (var i = 1; i < _changes.Count; i++)
                if (_changes[i].Trusted.X > _changes[oldest].Trusted.X) oldest = i;
            _changes.RemoveAt(oldest);
        }
        // Wider by what merging lets a later one stick out.
        if (cosOuter >= -1f)
            cosOuter = MathF.Cos(MathF.Min(MathF.Acos(Math.Clamp(cosOuter, -1f, 1f)) + MathHelper.DegreesToRadians(MergeDegrees), MathHelper.DegreesToRadians(89f)));
        _changes.Add(new Volume { PosRadius = bounds, DirCosOuter = new Vector4(direction, cosOuter), Trusted = new Vector4(trusted, 0f, 0f, 0f) });
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Volume
    {
        public Vector4 PosRadius;
        public Vector4 DirCosOuter;
        public Vector4 Trusted; // X is how many seconds of light from since the change there is, less than 0 just after a jump
    }

    [InlineArray(MaxChanges)]
    public struct Volumes
    {
        private Volume _first;
    }

    /// <summary>Matches RtLightChanges in r3d_rt_light_changes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Uniforms
    {
        public uint Count, Pad0, Pad1, Pad2;
        public Volumes Items;
    }
}
