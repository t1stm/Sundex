using System.Numerics;

namespace Sundex.Audio;

/// <summary>
///     A playhead of its own on an <see cref="AudioBuffer" />: position, pause, volume, pan, looping,
///     pitch, 3D spatialization, and per-voice low-pass occlusion filtering over samples it shares with
///     the buffer's other voices. Starts paused at frame 0. Every member is thread-safe, and does
///     nothing once the voice or its buffer is disposed.
/// </summary>
public abstract class AudioVoice(AudioBuffer buffer, AudioBus? bus, bool spatial) : IDisposable
{
    private bool _disposed;
    private Vector3 _worldPosition;
    private Vector3 _velocity;
    private Vector3 _direction = -Vector3.UnitZ;
    private AudioAttenuationModel _attenuationModel = AudioAttenuationModel.Inverse;
    private float _minDistance = 1f;
    private float _maxDistance = 50f;
    private float _rolloff = 1f;
    private float _dopplerFactor = 1f;
    private float _coneInnerRadians = MathF.PI * 2f;
    private float _coneOuterRadians = MathF.PI * 2f;
    private float _coneOuterGain = 1f;

    public AudioBuffer Buffer { get; } = buffer;
    public AudioBus? Bus { get; } = bus;

    private bool Gone => _disposed || Buffer.Disposed;

    /// <summary>The frame playing now, in the buffer's frames. Excludes the device's latency.</summary>
    public long Position
    {
        get
        {
            lock (Buffer.Gate) return Gone ? 0 : GetPosition();
        }
    }

    public bool Paused
    {
        get => Volatile.Read(ref field);
        set
        {
            lock (Buffer.Gate)
            {
                Volatile.Write(ref field, value);
                if (!Gone) SetPaused(value);
            }
        }
    } = true;

    /// <summary>Linear gain: 1 plays the samples as they are, past 1 amplifies them.</summary>
    public float Volume
    {
        get => Volatile.Read(ref field);
        set
        {
            lock (Buffer.Gate)
            {
                Volatile.Write(ref field, value);
                if (!Gone) SetVolume(value);
            }
        }
    } = 1;

    /// <summary>-1 left, 0 centre, 1 right (2D voices).</summary>
    public float Pan
    {
        get => Volatile.Read(ref field);
        set
        {
            lock (Buffer.Gate)
            {
                Volatile.Write(ref field, Math.Clamp(value, -1, 1));
                if (!Gone) SetPan(field);
            }
        }
    }

    public bool Looping
    {
        get => Volatile.Read(ref field);
        set
        {
            lock (Buffer.Gate)
            {
                Volatile.Write(ref field, value);
                if (!Gone) SetLooping(value);
            }
        }
    }

    /// <summary>Resampling pitch multiplier (1 = natural pitch, 2 = octave up).</summary>
    public float Pitch
    {
        get => Volatile.Read(ref field);
        set
        {
            var clamped = Math.Clamp(value, 0.05f, 8f);
            lock (Buffer.Gate)
            {
                Volatile.Write(ref field, clamped);
                if (!Gone) SetPitch(clamped);
            }
        }
    } = 1f;

    public bool IsPlaying
    {
        get
        {
            lock (Buffer.Gate) return !Gone && GetIsPlaying();
        }
    }

    public bool AtEnd
    {
        get
        {
            lock (Buffer.Gate) return !Gone && GetAtEnd();
        }
    }

    public bool Spatial
    {
        get => Volatile.Read(ref field);
        set
        {
            lock (Buffer.Gate)
            {
                Volatile.Write(ref field, value);
                if (!Gone) SetSpatial(value);
            }
        }
    } = spatial;

    /// <summary>3D world position in right-handed metres.</summary>
    public Vector3 WorldPosition
    {
        get
        {
            lock (Buffer.Gate) return _worldPosition;
        }
        set
        {
            lock (Buffer.Gate)
            {
                _worldPosition = value;
                if (!Gone) SetWorldPosition(value);
            }
        }
    }

    /// <summary>3D velocity in metres per second for Doppler calculation.</summary>
    public Vector3 Velocity
    {
        get
        {
            lock (Buffer.Gate) return _velocity;
        }
        set
        {
            lock (Buffer.Gate)
            {
                _velocity = value;
                if (!Gone) SetVelocity(value);
            }
        }
    }

    /// <summary>3D forward direction for directional cone attenuation.</summary>
    public Vector3 Direction
    {
        get
        {
            lock (Buffer.Gate) return _direction;
        }
        set
        {
            lock (Buffer.Gate)
            {
                _direction = value;
                if (!Gone) SetDirection(value);
            }
        }
    }

    public AudioAttenuationModel AttenuationModel
    {
        get
        {
            lock (Buffer.Gate) return _attenuationModel;
        }
        set
        {
            lock (Buffer.Gate)
            {
                _attenuationModel = value;
                if (!Gone) PushAttenuation();
            }
        }
    }

    public float MinDistance
    {
        get
        {
            lock (Buffer.Gate) return _minDistance;
        }
        set
        {
            lock (Buffer.Gate)
            {
                _minDistance = Math.Max(0.01f, value);
                if (!Gone) PushAttenuation();
            }
        }
    }

    public float MaxDistance
    {
        get
        {
            lock (Buffer.Gate) return _maxDistance;
        }
        set
        {
            lock (Buffer.Gate)
            {
                _maxDistance = Math.Max(_minDistance, value);
                if (!Gone) PushAttenuation();
            }
        }
    }

    public float Rolloff
    {
        get
        {
            lock (Buffer.Gate) return _rolloff;
        }
        set
        {
            lock (Buffer.Gate)
            {
                _rolloff = Math.Max(0f, value);
                if (!Gone) PushAttenuation();
            }
        }
    }

    public float DopplerFactor
    {
        get
        {
            lock (Buffer.Gate) return _dopplerFactor;
        }
        set
        {
            lock (Buffer.Gate)
            {
                _dopplerFactor = Math.Max(0f, value);
                if (!Gone) PushAttenuation();
            }
        }
    }

    /// <summary>Per-voice low-pass occlusion filter cutoff in Hz (20..20000). 20000 Hz is unoccluded.</summary>
    public float LowPassCutoffHz
    {
        get => Volatile.Read(ref field);
        set
        {
            var clamped = Math.Clamp(value, 20f, 20000f);
            lock (Buffer.Gate)
            {
                Volatile.Write(ref field, clamped);
                if (!Gone) SetLowPass(clamped);
            }
        }
    } = 20000f;

    public float ConeInnerRadians
    {
        get { lock (Buffer.Gate) return _coneInnerRadians; }
    }

    public float ConeOuterRadians
    {
        get { lock (Buffer.Gate) return _coneOuterRadians; }
    }

    public float ConeOuterGain
    {
        get { lock (Buffer.Gate) return _coneOuterGain; }
    }

    /// <summary>Sets all distance attenuation parameters in a single call.</summary>
    public void SetAttenuation(AudioAttenuationModel model, float minDistance, float maxDistance,
        float rolloff = 1f, float dopplerFactor = 1f)
    {
        lock (Buffer.Gate)
        {
            _attenuationModel = model;
            _minDistance = Math.Max(0.01f, minDistance);
            _maxDistance = Math.Max(_minDistance, maxDistance);
            _rolloff = Math.Max(0f, rolloff);
            _dopplerFactor = Math.Max(0f, dopplerFactor);
            if (!Gone) PushAttenuation();
        }
    }

    /// <summary>Sets the directional attenuation cone in radians.</summary>
    public void SetCone(float innerRadians, float outerRadians, float outerGain)
    {
        lock (Buffer.Gate)
        {
            _coneInnerRadians = Math.Max(0f, innerRadians);
            _coneOuterRadians = Math.Max(_coneInnerRadians, outerRadians);
            _coneOuterGain = Math.Clamp(outerGain, 0f, 1f);
            if (!Gone) SetConeCore(_coneInnerRadians, _coneOuterRadians, _coneOuterGain);
        }
    }

    public void Dispose()
    {
        lock (Buffer.Gate)
        {
            if (_disposed) return;
            _disposed = true;
            // the buffer frees its voices with it
            if (!Buffer.Disposed) Free();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Moves the playhead to <paramref name="frame" />, clamped to the buffer.</summary>
    public void Seek(long frame)
    {
        lock (Buffer.Gate)
        {
            if (Gone) return;
            SeekTo(Math.Clamp(frame, 0, Buffer.Frames));
            // a voice that stopped at its end plays on from here
            if (!Paused) SetPaused(false);
        }
    }

    private void PushAttenuation() =>
        SetAttenuationCore(_attenuationModel, _minDistance, _maxDistance, _rolloff, _dopplerFactor);

    // All called under the buffer's gate, while neither voice nor buffer is disposed.
    protected abstract long GetPosition();
    protected abstract void SeekTo(long frame);
    protected abstract void SetPaused(bool paused);
    protected abstract void SetVolume(float volume);
    protected abstract void SetPan(float pan);
    protected abstract void SetLooping(bool looping);
    protected abstract void SetPitch(float pitch);
    protected abstract bool GetIsPlaying();
    protected abstract bool GetAtEnd();
    protected abstract void SetSpatial(bool enabled);
    protected abstract void SetWorldPosition(Vector3 position);
    protected abstract void SetVelocity(Vector3 velocity);
    protected abstract void SetDirection(Vector3 direction);
    protected abstract void SetAttenuationCore(AudioAttenuationModel model, float minDistance, float maxDistance,
        float rolloff, float dopplerFactor);
    protected abstract void SetConeCore(float innerRadians, float outerRadians, float outerGain);
    protected abstract void SetLowPass(float cutoffHz);
    protected abstract void Free();
}
