using System.Diagnostics;
using System.Numerics;
using Serilog;

namespace Sundex.Audio.Null;

/// <summary>
///     Plays nothing but keeps time like a device would, so a clock read off a voice or a stream
///     still moves when audio is off or no output opens: voices advance while unpaused and stop at
///     their end (or wrap while looping), streams advance while unpaused and stall where the data
///     runs out. Mirrors all 3D spatial, bus, and reverb properties for deterministic testing.
/// </summary>
public sealed class NullAudioDevice(ILogger logger, int sampleRate) : AudioDevice(logger)
{
    private readonly Lock _eventsLock = new();
    private readonly List<OneShot3DEvent> _oneShots3D = [];

    public override string Name => "Null";
    public override int SampleRate { get; } = sampleRate;
    public override double LatencySeconds => 0;
    public override bool Suspended => false;

    public override void SetPaused(bool paused) { }
    public override float Volume { get; set; } = 1;

    /// <summary>Listener cone last set via <see cref="AudioDevice.SetListenerCone" />.</summary>
    public (float InnerRadians, float OuterRadians, float OuterGain) LastListenerCone { get; private set; }
        = (MathF.PI * 2f, MathF.PI * 2f, 1f);

    /// <summary>Snapshot of 3D one-shots played on this device (for deterministic unit testing).</summary>
    public IReadOnlyList<OneShot3DEvent> OneShots3D
    {
        get
        {
            lock (_eventsLock) return [.._oneShots3D];
        }
    }

    public void ClearRecordedOneShots()
    {
        lock (_eventsLock) _oneShots3D.Clear();
    }

    internal void RecordOneShot3D(in OneShot3DEvent evt)
    {
        lock (_eventsLock)
        {
            if (_oneShots3D.Count >= 512) _oneShots3D.RemoveAt(0);
            _oneShots3D.Add(evt);
        }
    }

    protected override AudioBus CreateBusCore(AudioBus? parent) => new NullAudioBus(this, parent);

    protected override void SetListenerCore(uint index, in AudioListener3D listener)
    {
    }

    protected override void SetListenerConeCore(uint index, float innerRadians, float outerRadians, float outerGain)
    {
        if (index == 0) LastListenerCone = (innerRadians, outerRadians, outerGain);
    }

    protected override void SetReverbCore(in ReverbPreset preset)
    {
    }

    protected override AudioBuffer CreateBufferCore(ReadOnlySpan<byte> samples, SampleFormat format, int channels,
        int rate, long frames)
    {
        return new Buffer(this, channels, rate, frames);
    }

    protected override AudioStream CreateStreamCore(int rate, int channels, int capacityFrames)
    {
        return new Stream(this, rate, channels, capacityFrames);
    }

    protected override void Close()
    {
    }

    /// <summary>A playhead in frames that runs on the stopwatch while unpaused, up to a limit.</summary>
    private struct Clock(int rate)
    {
        private long _last = Stopwatch.GetTimestamp();
        private bool _running;

        public double Frames { get; private set; }

        /// <summary>Frames per stopwatch frame: a stream's <see cref="AudioStream.Rate" /> or voice pitch.</summary>
        public double Speed { get; set; } = 1;

        public bool Running => _running;

        public void Advance(double limit, bool looping = false)
        {
            var now = Stopwatch.GetTimestamp();
            if (_running && limit > 0)
            {
                var next = Frames + (double)(now - _last) * rate * Speed / Stopwatch.Frequency;
                Frames = looping ? next % limit : Math.Min(next, limit);
            }
            _last = now;
        }

        public void Run(bool running, double limit, bool looping = false)
        {
            Advance(limit, looping);
            _running = running;
        }

        public void Set(double frames)
        {
            _last = Stopwatch.GetTimestamp();
            Frames = frames;
        }
    }

    private sealed class NullAudioBus(AudioDevice device, AudioBus? parent) : AudioBus(device, parent)
    {
        protected override void SetVolume(float volume) { }
        protected override void SetLowPass(float cutoffHz) { }
        protected override void SetReverbSend(float wetGain) { }
        protected override void Free() { }
    }

    private sealed class Buffer(NullAudioDevice device, int channels, int rate, long frames)
        : AudioBuffer(device, channels, rate, frames)
    {
        protected override void PlayOnceCore(float volume, float pan)
        {
        }

        protected override void PlayOnce3DCore(
            AudioBus? bus,
            float volume,
            float pitch,
            Vector3 position,
            float minDistance,
            float maxDistance,
            float rolloff,
            float lowPassCutoffHz)
        {
            device.RecordOneShot3D(new OneShot3DEvent(
                this, bus, position, volume, pitch, minDistance, maxDistance, rolloff, lowPassCutoffHz));
        }

        protected override AudioVoice CreateVoiceCore(AudioBus? bus, bool spatial)
        {
            return new Voice(this, bus, spatial);
        }

        protected override void Free()
        {
        }
    }

    private sealed class Voice(AudioBuffer buffer, AudioBus? bus, bool spatial) : AudioVoice(buffer, bus, spatial)
    {
        private Clock _clock = new(buffer.SampleRate);
        private bool _ended;
        private bool _looping;

        protected override long GetPosition()
        {
            _clock.Advance(Buffer.Frames, _looping);
            if (!_looping && _clock.Frames >= Buffer.Frames) _ended = true;
            return (long)_clock.Frames;
        }

        protected override void SeekTo(long frame)
        {
            _clock.Set(frame);
            _ended = false;
        }

        protected override void SetPaused(bool paused)
        {
            // as a real voice does, one unpaused at its end plays again from the start
            GetPosition();
            if (!paused && _ended) SeekTo(0);
            _clock.Run(!paused, Buffer.Frames, _looping);
        }

        protected override void SetVolume(float volume) { }
        protected override void SetPan(float pan) { }

        protected override void SetLooping(bool looping)
        {
            _clock.Advance(Buffer.Frames, _looping);
            _looping = looping;
            if (looping) _ended = false;
        }

        protected override void SetPitch(float pitch)
        {
            _clock.Advance(Buffer.Frames, _looping);
            _clock.Speed = pitch;
        }

        protected override bool GetIsPlaying()
        {
            GetPosition();
            return _clock.Running && !_ended;
        }

        protected override bool GetAtEnd()
        {
            GetPosition();
            return !_looping && _ended;
        }

        protected override void SetSpatial(bool enabled) { }
        protected override void SetWorldPosition(Vector3 position) { }
        protected override void SetVelocity(Vector3 velocity) { }
        protected override void SetDirection(Vector3 direction) { }
        protected override void SetAttenuationCore(AudioAttenuationModel model, float minDistance, float maxDistance,
            float rolloff, float dopplerFactor) { }
        protected override void SetConeCore(float innerRadians, float outerRadians, float outerGain) { }
        protected override void SetLowPass(float cutoffHz) { }
        protected override void Free() { }
    }

    private sealed class Stream(AudioDevice device, int rate, int channels, int capacityFrames)
        : AudioStream(device, rate, channels, capacityFrames)
    {
        private long _base;
        private Clock _clock = new(rate);
        private long _put;

        protected override long GetQueued()
        {
            _clock.Advance(_put);
            return _put - (long)_clock.Frames;
        }

        protected override long GetPlayed()
        {
            _clock.Advance(_put);
            return _base + (long)_clock.Frames;
        }

        protected override int PutCore(ReadOnlySpan<float> interleaved)
        {
            var frames = (int)Math.Min(interleaved.Length / Channels, CapacityFrames - GetQueued());
            _put += frames;
            return frames;
        }

        protected override void FlushCore(long basePosition)
        {
            _base = basePosition;
            _put = 0;
            _clock.Set(0);
        }

        protected override void SetPaused(bool paused)
        {
            _clock.Run(!paused, _put);
        }

        protected override void SetVolume(float volume) { }

        protected override void SetRate(float rate)
        {
            _clock.Advance(_put);
            _clock.Speed = rate;
        }

        protected override void Free() { }
    }
}
