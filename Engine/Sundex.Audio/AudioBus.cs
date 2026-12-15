namespace Sundex.Audio;

/// <summary>
///     A mixing bus (SFX, Ambient, Weather, Footsteps, Music, etc.) with independent gain,
///     a low-pass filter for indoor muffling, and a wet send gain into the device's shared reverb.
///     Thread-safe; operations become no-ops once disposed.
/// </summary>
public abstract class AudioBus(AudioDevice device, AudioBus? parent) : IDisposable
{
    private bool _disposed;

    public AudioDevice Device { get; } = device;
    public AudioBus? Parent { get; } = parent;

    protected internal Lock Gate { get; } = new();

    protected internal bool Disposed
    {
        get
        {
            lock (Gate) return _disposed;
        }
    }

    /// <summary>Linear bus gain: 1 leaves audio unchanged, 0 mutes the bus.</summary>
    public float Volume
    {
        get => Volatile.Read(ref field);
        set
        {
            lock (Gate)
            {
                Volatile.Write(ref field, Math.Max(0f, value));
                if (!_disposed) SetVolume(field);
            }
        }
    } = 1f;

    /// <summary>Low-pass filter cutoff frequency in Hz (20..20000). 20000 Hz is effectively transparent.</summary>
    public float LowPassCutoffHz
    {
        get => Volatile.Read(ref field);
        set
        {
            var clamped = Math.Clamp(value, 20f, 20000f);
            lock (Gate)
            {
                Volatile.Write(ref field, clamped);
                if (!_disposed) SetLowPass(clamped);
            }
        }
    } = 20000f;

    /// <summary>Wet send gain into the device's shared reverb node (0..1+).</summary>
    public float ReverbSend
    {
        get => Volatile.Read(ref field);
        set
        {
            var clamped = Math.Clamp(value, 0f, 2f);
            lock (Gate)
            {
                Volatile.Write(ref field, clamped);
                if (!_disposed) SetReverbSend(clamped);
            }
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

    protected abstract void SetVolume(float volume);
    protected abstract void SetLowPass(float cutoffHz);
    protected abstract void SetReverbSend(float wetGain);
    protected abstract void Free();
}
