using Sundex.Audio;

namespace Sundex.Render3D.Landscape.Audio;

/// <summary>
///     Deterministic procedural PCM audio clip generators (mono, 48 kHz) used as zero-asset fallbacks
///     for wind, rain, ambient beds, and material-specific footsteps when custom clips are not supplied.
/// </summary>
public static class ProceduralAudioClips
{
    public const int SampleRate = AudioDevice.DefaultSampleRate;

    /// <summary>Generates a seamless looping filtered pink/brown wind bed (3 seconds).</summary>
    public static AudioBuffer CreateWindBed(AudioDevice device, int seed = 101)
    {
        var frames = SampleRate * 3;
        var samples = new float[frames];
        var rng = new Random(seed);
        float lp1 = 0f, lp2 = 0f;
        for (var i = 0; i < frames; i++)
        {
            var white = (float)(rng.NextDouble() * 2.0 - 1.0);
            lp1 += 0.035f * (white - lp1);
            lp2 += 0.015f * (lp1 - lp2);
            var mod = 0.75f + 0.25f * MathF.Sin(2f * MathF.PI * i / frames);
            samples[i] = Math.Clamp(lp2 * 2.6f * mod, -0.5f, 0.5f);
        }
        CrossfadeLoopSeam(samples, SampleRate / 10);
        return device.CreateBuffer(samples, 1, SampleRate);
    }

    /// <summary>Generates a seamless looping filtered rain patter bed (2.5 seconds).</summary>
    public static AudioBuffer CreateRainBed(AudioDevice device, int seed = 202)
    {
        var frames = (int)(SampleRate * 2.5f);
        var samples = new float[frames];
        var rng = new Random(seed);
        float lp = 0f, hpPrev = 0f;
        for (var i = 0; i < frames; i++)
        {
            var white = (float)(rng.NextDouble() * 2.0 - 1.0);
            // Band-shaped noise (~400 Hz .. 5 kHz) plus occasional soft raindrop ticks
            lp += 0.22f * (white - lp);
            var hp = lp - hpPrev;
            hpPrev = lp * 0.94f;
            var drop = rng.NextDouble() < 0.0018 ? (float)(rng.NextDouble() * 0.25 - 0.125) : 0f;
            samples[i] = Math.Clamp((hp * 0.42f + drop) * 0.55f, -0.5f, 0.5f);
        }
        CrossfadeLoopSeam(samples, SampleRate / 12);
        return device.CreateBuffer(samples, 1, SampleRate);
    }

    /// <summary>Generates a subtle warm ambient hum/crackle loop for emitters without a clip file.</summary>
    public static AudioBuffer CreateAmbientFallback(AudioDevice device, int seed = 303)
    {
        var frames = SampleRate * 2;
        var samples = new float[frames];
        var rng = new Random(seed);
        float lp = 0f;
        for (var i = 0; i < frames; i++)
        {
            var white = (float)(rng.NextDouble() * 2.0 - 1.0);
            lp += 0.045f * (white - lp);
            var crackle = rng.NextDouble() < 0.0008 ? (float)(rng.NextDouble() * 0.35 - 0.175) : 0f;
            var warmth = 0.04f * MathF.Sin(2f * MathF.PI * 110f * i / SampleRate);
            samples[i] = Math.Clamp(lp * 0.65f + crackle + warmth, -0.5f, 0.5f);
        }
        CrossfadeLoopSeam(samples, SampleRate / 12);
        return device.CreateBuffer(samples, 1, SampleRate);
    }

    /// <summary>Generates a 3-variant footstep clip bank tuned to the given surface tag.</summary>
    public static AudioBuffer[] CreateFootstepBank(AudioDevice device, string surfaceTag, int variants = 3)
    {
        var tag = string.IsNullOrWhiteSpace(surfaceTag) ? "dirt" : surfaceTag.Trim().ToLowerInvariant();
        var result = new AudioBuffer[Math.Max(1, variants)];
        for (var v = 0; v < result.Length; v++)
            result[v] = CreateFootstepVariant(device, tag, HashCode.Combine(tag, v) & 0x7FFFFFFF);
        return result;
    }

    private static AudioBuffer CreateFootstepVariant(AudioDevice device, string tag, int seed)
    {
        var rng = new Random(seed);
        var durationSec = tag switch
        {
            "snow" => 0.16f,
            "leaves" => 0.15f,
            "grass" => 0.13f,
            "water" => 0.18f,
            "stone" => 0.09f,
            "wood" => 0.11f,
            _ => 0.12f
        };
        var frames = (int)(SampleRate * durationSec);
        var samples = new float[frames];

        // Material synthesis parameters: thud pitch, noise low-pass alpha, high-freq crunch mix
        var (thudHz, lpAlpha, crunchMix, gain) = tag switch
        {
            "stone" => (175f, 0.38f, 0.55f, 0.42f),
            "wood" => (135f, 0.24f, 0.35f, 0.46f),
            "snow" => (85f, 0.52f, 0.80f, 0.38f),
            "leaves" => (95f, 0.60f, 0.85f, 0.36f),
            "grass" => (90f, 0.34f, 0.65f, 0.32f),
            "water" => (120f, 0.48f, 0.90f, 0.42f),
            _ => (110f, 0.22f, 0.48f, 0.38f) // dirt
        };

        thudHz *= 0.92f + (float)rng.NextDouble() * 0.16f;
        float lp = 0f, prevLp = 0f;
        for (var i = 0; i < frames; i++)
        {
            var t = (float)i / SampleRate;
            var u = (float)i / frames;
            var attack = Math.Min(1f, u / 0.06f);
            var env = attack * MathF.Exp(-u * 6.2f);
            var noise = (float)(rng.NextDouble() * 2.0 - 1.0);
            lp += lpAlpha * (noise - lp);
            var band = lp - prevLp * 0.65f;
            prevLp = lp;

            var thudEnv = attack * MathF.Exp(-t * 36f);
            var thud = MathF.Sin(2f * MathF.PI * thudHz * t * (1f - 0.35f * u)) * thudEnv;
            var s = (thud * (1f - crunchMix * 0.5f) + band * crunchMix) * env * gain;
            samples[i] = Math.Clamp(s, -0.75f, 0.75f);
        }

        return device.CreateBuffer(samples, 1, SampleRate);
    }

    private static void CrossfadeLoopSeam(float[] samples, int fadeFrames)
    {
        var n = Math.Min(fadeFrames, samples.Length / 4);
        if (n <= 1) return;
        for (var i = 0; i < n; i++)
        {
            var t = (float)i / n;
            var tailIdx = samples.Length - n + i;
            samples[i] = samples[i] * t + samples[tailIdx] * (1f - t);
        }
    }
}
