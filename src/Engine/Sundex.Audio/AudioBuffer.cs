using System.Numerics;

namespace Sundex.Audio;

/// <summary>How a buffer's samples are stored. The values are miniaudio's own.</summary>
public enum SampleFormat
{
    UInt8 = 1,
    Int16 = 2,
    Float32 = 5
}

public static class SampleFormatExtensions
{
    /// <summary>Bytes per sample.</summary>
    public static int Size(this SampleFormat format)
    {
        return format switch
        {
            SampleFormat.UInt8 => 1,
            SampleFormat.Int16 => 2,
            SampleFormat.Float32 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };
    }
}

/// <summary>
///     Samples held by the device, played by any number of <see cref="AudioVoice" />s that share
///     them rather than copy them. Disposing the buffer disposes its voices. Thread-safe.
/// </summary>
public abstract class AudioBuffer(AudioDevice device, int channels, int sampleRate, long frames)
    : IDisposable
{
    private bool _disposed;

    public AudioDevice Device { get; } = device;
    public int Channels { get; } = channels;
    public int SampleRate { get; } = sampleRate;
    public long Frames { get; } = frames;

    /// <summary>Guards the buffer's native state; its voices take it too.</summary>
    protected internal Lock Gate { get; } = new();

    protected internal bool Disposed
    {
        get
        {
            lock (Gate)
            {
                return _disposed;
            }
        }
    }

    /// <summary>Plays the whole buffer once on a 2D voice of its own, freed after it ends.</summary>
    /// <param name="volume">The volume of the voice.</param>
    /// <param name="pan">-1 left, 0 centre, 1 right.</param>
    public void PlayOnce(float volume = 1, float pan = 0)
    {
        lock (Gate)
        {
            if (_disposed) return;
            PlayOnceCore(volume, Math.Clamp(pan, -1, 1));
        }
    }

    /// <summary>Plays the whole buffer once at a 3D world position on a fire-and-forget voice.</summary>
    public void PlayOnce3D(
        Vector3 position,
        float volume = 1f,
        float pitch = 1f,
        float minDistance = 1f,
        float maxDistance = 50f,
        float rolloff = 1f,
        float lowPassCutoffHz = 20000f,
        AudioBus? bus = null)
    {
        if (bus != null && bus.Device != Device)
            throw new ArgumentException("AudioBus belongs to a different AudioDevice.", nameof(bus));

        lock (Gate)
        {
            if (_disposed) return;
            if (bus != null && bus.Disposed) return;
            PlayOnce3DCore(
                bus,
                Math.Max(0f, volume),
                Math.Clamp(pitch, 0.05f, 8f),
                position,
                Math.Max(0.01f, minDistance),
                Math.Max(minDistance, maxDistance),
                Math.Max(0f, rolloff),
                Math.Clamp(lowPassCutoffHz, 20f, 20000f));
        }
    }

    /// <summary>A playhead of its own on this buffer's samples. Starts paused at frame 0.</summary>
    public AudioVoice CreateVoice(AudioBus? bus = null, bool spatial = false)
    {
        if (bus != null && bus.Device != Device)
            throw new ArgumentException("AudioBus belongs to a different AudioDevice.", nameof(bus));

        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (bus != null && bus.Disposed)
                throw new ObjectDisposedException(nameof(AudioBus));
            return CreateVoiceCore(bus, spatial);
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed) return;
            _disposed = true;
            Free();
        }

        Device.Forget(this);
        GC.SuppressFinalize(this);
    }

    protected abstract void PlayOnceCore(float volume, float pan);

    protected abstract void PlayOnce3DCore(
        AudioBus? bus,
        float volume,
        float pitch,
        Vector3 position,
        float minDistance,
        float maxDistance,
        float rolloff,
        float lowPassCutoffHz);

    protected abstract AudioVoice CreateVoiceCore(AudioBus? bus, bool spatial);

    /// <summary>Frees the samples and every voice on them, under <see cref="Gate" />.</summary>
    protected abstract void Free();
}
