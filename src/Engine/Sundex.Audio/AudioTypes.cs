using System.Buffers.Binary;
using System.Numerics;
using Sundex.Audio.Miniaudio;

namespace Sundex.Audio;

/// <summary>Distance attenuation curve for a 3D spatial <see cref="AudioVoice" />. Values match miniaudio.</summary>
public enum AudioAttenuationModel
{
    None = 0,
    Inverse = 1,
    Linear = 2,
    Exponential = 3
}

/// <summary>Right-handed 3D listener pose (+X right, +Y up, -Z forward) matching Sundex and miniaudio.</summary>
public readonly record struct AudioListener3D(
    Vector3 Position,
    Vector3 Forward,
    Vector3 Up,
    Vector3 Velocity = default)
{
    public static AudioListener3D Default => new(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, Vector3.Zero);
}

/// <summary>Parameters for the device's shared algorithmic reverb node.</summary>
public readonly record struct ReverbPreset(
    float RoomSize,
    float Damping,
    float WetLevel,
    float PreDelayMs)
{
    public static ReverbPreset None => new(0f, 0.5f, 0f, 0f);
    public static ReverbPreset ForestOpen => new(0.22f, 0.72f, 0.14f, 18f);
    public static ReverbPreset WoodRoom => new(0.38f, 0.62f, 0.28f, 10f);
    public static ReverbPreset StoneHall => new(0.68f, 0.42f, 0.45f, 22f);
    public static ReverbPreset Cave => new(0.88f, 0.58f, 0.62f, 38f);
    public static ReverbPreset Underwater => new(0.45f, 0.92f, 0.55f, 6f);

    public static ReverbPreset Lerp(in ReverbPreset a, in ReverbPreset b, float t)
    {
        var u = Math.Clamp(t, 0f, 1f);
        return new ReverbPreset(
            a.RoomSize + (b.RoomSize - a.RoomSize) * u,
            a.Damping + (b.Damping - a.Damping) * u,
            a.WetLevel + (b.WetLevel - a.WetLevel) * u,
            a.PreDelayMs + (b.PreDelayMs - a.PreDelayMs) * u);
    }

    public static ReverbPreset FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return None;
        return name.Trim().ToLowerInvariant() switch
        {
            "none" => None,
            "forest_open" or "forestopen" or "forest" or "outdoor" => ForestOpen,
            "wood_room" or "woodroom" or "wood" or "room" or "indoor" => WoodRoom,
            "stone_hall" or "stonehall" or "hall" or "stone" => StoneHall,
            "cave" or "cavern" => Cave,
            "underwater" or "water" => Underwater,
            _ => None
        };
    }
}

/// <summary>Interleaved float32 PCM samples decoded from an audio file or memory buffer.</summary>
public readonly record struct DecodedAudio(float[] Samples, int Channels, int SampleRate, long Frames);

/// <summary>Recorded 3D one-shot invocation, exposed by <see cref="Null.NullAudioDevice" /> for deterministic testing.</summary>
public readonly record struct OneShot3DEvent(
    AudioBuffer Buffer,
    AudioBus? Bus,
    Vector3 Position,
    float Volume,
    float Pitch,
    float MinDistance,
    float MaxDistance,
    float Rolloff,
    float LowPassCutoffHz);

/// <summary>
///     Decodes WAV, FLAC, and MP3 audio from memory or disk into float32 PCM buffers using miniaudio's
///     built-in decoders, with a managed uncompressed PCM WAV fallback when the native library is unavailable.
/// </summary>
public static class AudioLoader
{
    public static unsafe DecodedAudio DecodeMemory(ReadOnlySpan<byte> data, int targetChannels = 0,
        int targetSampleRate = 0)
    {
        if (data.IsEmpty)
            throw new ArgumentException("Audio data is empty.", nameof(data));

        try
        {
            fixed (byte* ptr = data)
            {
                var result = Native.DecodeMemory(ptr, data.Length, targetChannels, targetSampleRate,
                    out var channels, out var sampleRate, out var frames, out var samplesPtr);
                if (result == 0 && samplesPtr != null)
                {
                    try
                    {
                        var totalSamples = checked((int)(frames * channels));
                        var managed = new float[totalSamples];
                        new ReadOnlySpan<float>(samplesPtr, totalSamples).CopyTo(managed);
                        return new DecodedAudio(managed, channels, sampleRate, frames);
                    }
                    finally
                    {
                        Native.DecodeFree(samplesPtr);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Fall through to managed WAV parser when native shim is absent.
        }

        if (TryDecodePcmWavManaged(data, out var wav))
            return wav;

        throw new InvalidDataException("Could not decode audio data (supported formats: WAV, FLAC, MP3).");
    }

    public static DecodedAudio DecodeFile(string path, int targetChannels = 0, int targetSampleRate = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = File.ReadAllBytes(path);
        return DecodeMemory(bytes, targetChannels, targetSampleRate);
    }

    public static AudioBuffer LoadBuffer(AudioDevice device, ReadOnlySpan<byte> encodedData, int targetChannels = 0,
        int targetSampleRate = 0)
    {
        ArgumentNullException.ThrowIfNull(device);
        var decoded = DecodeMemory(encodedData, targetChannels, targetSampleRate);
        return device.CreateBuffer(decoded.Samples, decoded.Channels, decoded.SampleRate);
    }

    public static AudioBuffer LoadBufferFromFile(AudioDevice device, string path, int targetChannels = 0,
        int targetSampleRate = 0)
    {
        ArgumentNullException.ThrowIfNull(device);
        var decoded = DecodeFile(path, targetChannels, targetSampleRate);
        return device.CreateBuffer(decoded.Samples, decoded.Channels, decoded.SampleRate);
    }

    /// <summary>Minimal managed RIFF/WAVE decoder for 8/16-bit PCM and 32-bit IEEE float WAV files.</summary>
    internal static bool TryDecodePcmWavManaged(ReadOnlySpan<byte> data, out DecodedAudio decoded)
    {
        decoded = default;
        if (data.Length < 44) return false;
        if (data[0] != (byte)'R' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'F') return false;
        if (data[8] != (byte)'W' || data[9] != (byte)'A' || data[10] != (byte)'V' || data[11] != (byte)'E') return false;

        ushort audioFormat = 0;
        ushort channels = 0;
        int sampleRate = 0;
        ushort bitsPerSample = 0;
        ReadOnlySpan<byte> pcmData = default;
        var hasFmt = false;
        var hasData = false;

        var offset = 12;
        while (offset + 8 <= data.Length)
        {
            var chunkId = data.Slice(offset, 4);
            var chunkSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            offset += 8;
            if (chunkSize < 0 || offset + chunkSize > data.Length) break;

            if (chunkId[0] == (byte)'f' && chunkId[1] == (byte)'m' && chunkId[2] == (byte)'t' && chunkId[3] == (byte)' ')
            {
                if (chunkSize < 16) return false;
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 14, 2));
                hasFmt = true;
            }
            else if (chunkId[0] == (byte)'d' && chunkId[1] == (byte)'a' && chunkId[2] == (byte)'t' && chunkId[3] == (byte)'a')
            {
                pcmData = data.Slice(offset, chunkSize);
                hasData = true;
            }

            offset += chunkSize + (chunkSize & 1);
        }

        if (!hasFmt || !hasData || channels == 0 || sampleRate <= 0) return false;

        var bytesPerSample = bitsPerSample / 8;
        if (bytesPerSample <= 0) return false;
        var sampleCount = pcmData.Length / bytesPerSample;
        var frames = sampleCount / channels;
        var samples = new float[frames * channels];

        if (audioFormat == 1 && bitsPerSample == 16)
        {
            for (var i = 0; i < samples.Length; i++)
                samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcmData.Slice(i * 2, 2)) / 32768f;
        }
        else if (audioFormat == 1 && bitsPerSample == 8)
        {
            for (var i = 0; i < samples.Length; i++)
                samples[i] = (pcmData[i] - 128) / 128f;
        }
        else if (audioFormat == 3 && bitsPerSample == 32)
        {
            for (var i = 0; i < samples.Length; i++)
                samples[i] = BinaryPrimitives.ReadSingleLittleEndian(pcmData.Slice(i * 4, 4));
        }
        else
        {
            return false;
        }

        decoded = new DecodedAudio(samples, channels, sampleRate, frames);
        return true;
    }
}
