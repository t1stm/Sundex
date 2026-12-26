using OpenTK.Mathematics;

namespace Sundex.Render3D;

/// <summary>
///     Picks the few lights whose ray-traced shadows get soft edges: the ones that light what is around the camera most. An
///     edge doesn't change its width at once, so a light that loses its place turns sharp first, and the next one starts sharp.
/// </summary>
internal sealed class SoftShadowLights
{
    public const int Count = 4;
    private const float LampSize = 0.05f; // radius of what shines, in meters
    private const float HeldSize = 0.02f; // the same for a flashlight in the camera's hand
    private const float FadeSeconds = 0.3f;
    private const float TakeOver = 1.5f; // how much stronger a light must be to take another one's place
    private const float FarthestStep = 4f; // meters that a light moves in a frame at most (keeps held flashlight during fast flight)
    private const float SamePlace = 0.05f;

    private struct Slot
    {
        public int Light;
        public Vector3 Position;
        public float Amount;
    }

    private readonly Slot[] _slots = new Slot[Count];

    public SoftShadowLights() => Clear();

    /// <summary>The lights' places in the table, or -1.</summary>
    public Vector4i Lights { get; private set; }

    /// <summary>How large they are for their shadows.</summary>
    public Vector4 Radii { get; private set; }

    public void Clear()
    {
        _slots.AsSpan().Fill(new Slot { Light = -1 });
        Lights = new Vector4i(-1);
        Radii = Vector4.Zero;
    }

    /// <param name="softness">1 for lamps as large as real ones.</param>
    public void Update(ReadOnlySpan<Vector4> bounds, ReadOnlySpan<LightShade> shades, Vector3 camera, float softness, float dt)
    {
        var step = dt / FadeSeconds;
        var weakest = 0;
        var least = float.MaxValue;
        for (var s = 0; s < Count; s++)
        {
            ref var slot = ref _slots[s];
            var light = Find(bounds, slot);
            // Taken already, if two of them came together.
            for (var other = 0; other < s; other++)
                if (_slots[other].Light == light) light = -1;
            slot = light < 0
                ? new Slot { Light = -1 }
                : slot with { Light = light, Position = bounds[light].Xyz };
            var strength = light < 0 ? 0f : Strength(bounds[light], shades[light], camera);
            if (strength >= least) continue;
            least = strength;
            weakest = s;
        }

        var best = -1;
        var most = 0f;
        for (var i = 0; i < bounds.Length; i++)
        {
            var strength = Strength(bounds[i], shades[i], camera);
            if (strength <= most || Holds(i)) continue;
            most = strength;
            best = i;
        }

        var fading = best >= 0 && most > least * TakeOver ? weakest : -1;
        for (var s = 0; s < Count; s++)
        {
            ref var slot = ref _slots[s];
            slot.Amount = Math.Clamp(slot.Amount + (s == fading ? -step : step), 0f, 1f);
            if (slot.Light < 0) slot.Amount = 0f;
            if (s == fading && slot.Amount <= 0f) slot = new Slot { Light = best, Position = bounds[best].Xyz };
        }

        Lights = new Vector4i(_slots[0].Light, _slots[1].Light, _slots[2].Light, _slots[3].Light);
        Radii = new Vector4(Radius(0), Radius(1), Radius(2), Radius(3));

        float Radius(int s)
        {
            var slot = _slots[s];
            var held = 1f - Math.Clamp((slot.Position - camera).Length - 0.5f, 0f, 1f);
            return slot.Light < 0 ? 0f : slot.Amount * softness * float.Lerp(LampSize, HeldSize, held);
        }
    }

    private bool Holds(int light)
    {
        foreach (var slot in _slots)
            if (slot.Light == light) return true;
        return false;
    }

    // Lists of lights are made anew each frame. Most keep their order; if not, the light is the one at the same place.
    private static int Find(ReadOnlySpan<Vector4> bounds, in Slot slot)
    {
        if (slot.Light < 0) return -1;
        if (slot.Light < bounds.Length && (bounds[slot.Light].Xyz - slot.Position).Length < SamePlace) return slot.Light;
        for (var i = 0; i < bounds.Length; i++)
            if ((bounds[i].Xyz - slot.Position).Length < SamePlace) return i;
        return slot.Light < bounds.Length && (bounds[slot.Light].Xyz - slot.Position).Length < FarthestStep ? slot.Light : -1;
    }

    private static float Strength(Vector4 bounds, in LightShade shade, Vector3 camera)
    {
        var distance = MathF.Max((bounds.Xyz - camera).Length, 2f);
        return Vector3.Dot(shade.ColorIntensity.Xyz, new Vector3(0.2126f, 0.7152f, 0.0722f)) * shade.ColorIntensity.W / (distance * distance);
    }
}
