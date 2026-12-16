using OpenTK.Mathematics;
using Sundex.Audio;
using NVector3 = System.Numerics.Vector3;

namespace Sundex.Render3D.Landscape.Audio;

/// <summary>
///     Surface-aware footstep controller consuming <see cref="World.QuerySurface" /> (<c>FootstepTag</c> +
///     <c>SnowWeight</c>), stride distance accumulation, sprint cadence, landing impacts, and non-repeating
///     per-surface clip banks with automatic procedural fallbacks.
/// </summary>
public sealed class FootstepController : IDisposable
{
    public const float WalkStrideMeters = 2.2f;
    public const float SprintStrideMeters = 2.8f;
    public const float SnowWeightThreshold = 0.35f;

    private readonly World _world;
    private readonly AudioDevice _device;
    private readonly AudioBus? _bus;
    private readonly Dictionary<string, AudioBuffer[]> _customBanks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AudioBuffer[]> _proceduralBanks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _lastClipIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Random _rng;

    private float _strideAccum;
    private bool _wasGrounded = true;
    private bool _disposed;

    public FootstepController(World world, AudioDevice device, AudioBus? bus = null, int seed = 7331)
    {
        _world = world;
        _device = device;
        _bus = bus;
        _rng = new Random(seed);
    }

    /// <summary>Base volume multiplier for footsteps.</summary>
    public float Volume { get; set; } = 0.75f;

    /// <summary>Most recent surface tag played (e.g. "grass", "dirt", "stone", "snow", "wood", "leaves").</summary>
    public string LastPlayedTag { get; private set; } = "";

    /// <summary>Total number of footstep/landing sounds triggered since creation.</summary>
    public int StepCount { get; private set; }

    /// <summary>Registers custom clip buffers for a surface tag (e.g. "grass", "snow", "stone"). Caller retains ownership unless <paramref name="takeOwnership" /> is true.</summary>
    public void RegisterBank(string surfaceTag, AudioBuffer[] clips, bool takeOwnership = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(surfaceTag);
        ArgumentNullException.ThrowIfNull(clips);
        if (clips.Length == 0) return;

        var key = NormalizeTag(surfaceTag);
        if (takeOwnership)
        {
            if (_proceduralBanks.Remove(key, out var oldOwned))
                foreach (var b in oldOwned) b.Dispose();
            _proceduralBanks[key] = clips;
            _customBanks.Remove(key);
        }
        else
        {
            _customBanks[key] = clips;
        }
    }

    /// <summary>Maps a <see cref="SurfaceSample" /> to its effective footstep bank tag, prioritizing snow cover.</summary>
    public static string ResolveSurfaceTag(in SurfaceSample sample)
    {
        if (sample.SnowWeight > SnowWeightThreshold)
            return "snow";
        return NormalizeTag(sample.FootstepTag);
    }

    /// <summary>
    ///     Advances stride distance and fires surface-aware 3D footsteps or landing thuds.
    /// </summary>
    /// <param name="dt">Elapsed seconds.</param>
    /// <param name="feetPosition">World position of the character's feet.</param>
    /// <param name="horizontalSpeed">Current horizontal ground speed in m/s.</param>
    /// <param name="grounded">Whether the character is standing on ground.</param>
    /// <param name="sprinting">Whether sprint stride cadence applies.</param>
    /// <param name="landingSpeed">Downward impact speed (positive m/s) on the frame the character touches down.</param>
    public void Update(float dt, Vector3 feetPosition, float horizontalSpeed, bool grounded, bool sprinting = false,
        float landingSpeed = 0f)
    {
        if (_disposed || dt < 0f) return;

        // Landing impact when transitioning from airborne to grounded
        if (grounded && !_wasGrounded && landingSpeed > 2.0f)
        {
            var landGain = Math.Clamp((landingSpeed - 1.5f) / 8.0f, 0.35f, 1.25f);
            TriggerStep(feetPosition, landGain, pitchScale: 0.90f);
            _strideAccum = 0f;
        }

        _wasGrounded = grounded;

        if (!grounded || horizontalSpeed < 0.25f)
        {
            if (!grounded) _strideAccum = 0f;
            return;
        }

        var stride = sprinting ? SprintStrideMeters : WalkStrideMeters;
        _strideAccum += horizontalSpeed * dt;
        if (_strideAccum >= stride)
        {
            _strideAccum %= stride;
            var speedGain = Math.Clamp(horizontalSpeed / 5.5f, 0.35f, 1.1f);
            TriggerStep(feetPosition, speedGain, pitchScale: sprinting ? 1.05f : 1.0f);
        }
    }

    /// <summary>Triggers a single footstep sound immediately at <paramref name="feetPosition" />.</summary>
    public void TriggerStep(Vector3 feetPosition, float intensity = 1f, float pitchScale = 1f)
    {
        if (_disposed) return;

        var water = _world.QueryWater(feetPosition.X, feetPosition.Z);
        string tag;
        if (water.InWater && water.SurfaceY - feetPosition.Y > 0.05f)
        {
            tag = "water";
        }
        else
        {
            var surface = _world.QuerySurface(feetPosition.X, feetPosition.Z);
            tag = ResolveSurfaceTag(surface);
        }
        var bank = GetOrCreateBank(tag);
        if (bank.Length == 0) return;

        var index = PickNonRepeatingIndex(tag, bank.Length);
        var jitter = 1f + ((float)_rng.NextDouble() * 2f - 1f) * 0.08f; // ±8% pitch jitter
        var volume = Math.Clamp(Volume * intensity, 0f, 2f);
        var pitch = Math.Clamp(pitchScale * jitter, 0.5f, 2f);

        bank[index].PlayOnce3D(
            new NVector3(feetPosition.X, feetPosition.Y, feetPosition.Z),
            volume: volume,
            pitch: pitch,
            minDistance: 0.8f,
            maxDistance: 18f,
            rolloff: 1.2f,
            lowPassCutoffHz: 20000f,
            bus: _bus);

        LastPlayedTag = tag;
        StepCount++;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var bank in _proceduralBanks.Values)
            foreach (var buf in bank)
                buf.Dispose();
        _proceduralBanks.Clear();
        _customBanks.Clear();
    }

    private AudioBuffer[] GetOrCreateBank(string tag)
    {
        if (_customBanks.TryGetValue(tag, out var custom))
            return custom;
        if (_proceduralBanks.TryGetValue(tag, out var proc))
            return proc;
        var created = ProceduralAudioClips.CreateFootstepBank(_device, tag, variants: 3);
        _proceduralBanks[tag] = created;
        return created;
    }

    private int PickNonRepeatingIndex(string tag, int count)
    {
        if (count <= 1) return 0;
        var prev = _lastClipIndex.TryGetValue(tag, out var last) ? last : -1;
        var idx = _rng.Next(count);
        if (idx == prev) idx = (idx + 1 + _rng.Next(count - 1)) % count;
        _lastClipIndex[tag] = idx;
        return idx;
    }

    private static string NormalizeTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "dirt";
        return raw.Trim().ToLowerInvariant() switch
        {
            "rock" or "gravel" or "cobble" or "cliff" => "stone",
            "foliage" or "leaf" or "forest_floor" or "litter" => "leaves",
            "mud" or "earth" or "soil" or "sand" => "dirt",
            "timber" or "planks" or "bark" => "wood",
            "meadow" or "turf" => "grass",
            var other => other
        };
    }
}
