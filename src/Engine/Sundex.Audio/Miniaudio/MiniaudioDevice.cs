using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Serilog;

namespace Sundex.Audio.Miniaudio;

internal enum MiniaudioBackend
{
    /// <summary>The platform's outputs: WASAPI, Core Audio, PulseAudio, ALSA and so on.</summary>
    Default = 0,

    /// <summary>miniaudio's null backend: plays nothing, in real time, with no hardware.</summary>
    Null = 1
}

/// <summary>An <see cref="AudioDevice" /> on miniaudio through the sundex_audio shim.</summary>
internal sealed class MiniaudioDevice : AudioDevice
{
    private const int DoesNotExist = -7; // MA_DOES_NOT_EXIST

    private readonly nint _handle;

    private MiniaudioDevice(ILogger logger, nint handle) : base(logger)
    {
        _handle = handle;
        Name = Marshal.PtrToStringUTF8(Native.DeviceName(handle)) ?? "";
        SampleRate = Native.DeviceSampleRate(handle);
    }

    public override string Name { get; }
    public override int SampleRate { get; }
    public override double LatencySeconds => Native.DeviceLatency(_handle);
    public override bool Suspended => Native.DeviceSuspended(_handle) != 0;

    public override void SetPaused(bool paused) => Native.DeviceSetPaused(_handle, paused ? 1 : 0);

    public override float Volume
    {
        get => Volatile.Read(ref field);
        set
        {
            Volatile.Write(ref field, value);
            Native.DeviceSetVolume(_handle, value);
        }
    } = 1;

    /// <summary>Null when the library won't load or no output opens; says why in the log.</summary>
    public static MiniaudioDevice? TryOpen(ILogger logger, MiniaudioBackend backend, string? device, int sampleRate)
    {
        var log = logger.ForContext<MiniaudioDevice>();
        try
        {
            var result = Native.DeviceOpen((int)backend, device, sampleRate, out var handle);
            if (result == DoesNotExist)
            {
                log.Warning("[Audio] No output named {Device}. Using the default output", device);
                result = Native.DeviceOpen((int)backend, null, sampleRate, out handle);
            }

            if (result != 0)
            {
                log.Error("[Audio] miniaudio could not open an output (result {Result})", result);
                return null;
            }

            var opened = new MiniaudioDevice(logger, handle);
            log.Information("[Audio] Playing on {Name} at {Rate} Hz, {Latency:F1} ms latency", opened.Name,
                opened.SampleRate, opened.LatencySeconds * 1000);
            return opened;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            log.Error(exception, "[Audio] The native audio library is missing; audio is silent");
            return null;
        }
    }

    /// <summary>The names of the outputs there are now; none when the library won't load or can't tell, which the log says.</summary>
    public static unsafe string[] Outputs(ILogger logger, MiniaudioBackend backend)
    {
        var log = logger.ForContext<MiniaudioDevice>();
        try
        {
            var names = new byte[16384];
            int result;
            fixed (byte* start = names) result = Native.Outputs((int)backend, start, names.Length);
            if (result != 0) log.Warning("[Audio] miniaudio could not list the outputs (result {Result})", result);
            return Encoding.UTF8.GetString(names, 0, Array.IndexOf(names, (byte)0))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            log.Error(exception, "[Audio] The native audio library is missing; there are no outputs to list");
            return [];
        }
    }

    protected override AudioBus CreateBusCore(AudioBus? parent)
    {
        var parentHandle = parent is Bus mb ? mb.Handle : 0;
        var result = Native.BusCreate(_handle, parentHandle, out var busHandle);
        if (result != 0) throw new InvalidOperationException($"miniaudio could not create the bus (result {result}).");
        return new Bus(this, parent, busHandle);
    }

    protected override void SetListenerCore(uint index, in AudioListener3D listener)
    {
        Native.DeviceSetListener(
            _handle, index,
            listener.Position.X, listener.Position.Y, listener.Position.Z,
            listener.Forward.X, listener.Forward.Y, listener.Forward.Z,
            listener.Up.X, listener.Up.Y, listener.Up.Z,
            listener.Velocity.X, listener.Velocity.Y, listener.Velocity.Z);
    }

    protected override void SetListenerConeCore(uint index, float innerRadians, float outerRadians, float outerGain)
    {
        Native.DeviceSetListenerCone(_handle, index, innerRadians, outerRadians, outerGain);
    }

    protected override void SetReverbCore(in ReverbPreset preset)
    {
        Native.DeviceSetReverb(_handle, preset.RoomSize, preset.Damping, preset.WetLevel, preset.PreDelayMs);
    }

    protected override unsafe AudioBuffer CreateBufferCore(ReadOnlySpan<byte> samples, SampleFormat format,
        int channels, int sampleRate, long frames)
    {
        nint handle;
        int result;
        fixed (byte* data = samples)
        {
            result = Native.BufferCreate(_handle, data, (int)format, channels, sampleRate, frames, out handle);
        }

        if (result != 0) throw new InvalidOperationException($"miniaudio could not hold the buffer (result {result}).");
        return new Buffer(this, handle, channels, sampleRate, frames);
    }

    protected override AudioStream CreateStreamCore(int sampleRate, int channels, int capacityFrames)
    {
        var result = Native.StreamCreate(_handle, sampleRate, channels, capacityFrames, out var handle);
        if (result != 0) throw new InvalidOperationException($"miniaudio could not make the stream (result {result}).");
        return new Stream(this, handle, sampleRate, channels, capacityFrames);
    }

    protected override void Close()
    {
        Native.DeviceClose(_handle);
    }

    private sealed class Bus(AudioDevice device, AudioBus? parent, nint handle) : AudioBus(device, parent)
    {
        public nint Handle { get; } = handle;

        protected override void SetVolume(float volume) => Native.BusSetVolume(Handle, volume);
        protected override void SetLowPass(float cutoffHz) => Native.BusSetLowpass(Handle, cutoffHz);
        protected override void SetReverbSend(float wetGain) => Native.BusSetReverbSend(Handle, wetGain);
        protected override void Free() => Native.BusFree(Handle);
    }

    private sealed class Buffer(AudioDevice device, nint handle, int channels, int sampleRate, long frames)
        : AudioBuffer(device, channels, sampleRate, frames)
    {
        protected override void PlayOnceCore(float volume, float pan)
        {
            var result = Native.BufferPlayOnce(handle, volume, pan);
            if (result != 0) throw new InvalidOperationException($"miniaudio could not play the buffer (result {result}).");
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
            var busHandle = bus is Bus mb ? mb.Handle : 0;
            var result = Native.BufferPlayOnce3D(
                handle, busHandle, volume, pitch,
                position.X, position.Y, position.Z,
                minDistance, maxDistance, rolloff, lowPassCutoffHz);
            if (result != 0) throw new InvalidOperationException($"miniaudio could not play the 3D buffer (result {result}).");
        }

        protected override AudioVoice CreateVoiceCore(AudioBus? bus, bool spatial)
        {
            var busHandle = bus is Bus mb ? mb.Handle : 0;
            var result = Native.VoiceCreateEx(handle, busHandle, spatial ? 1 : 0, out var voice);
            return result != 0
                ? throw new InvalidOperationException($"miniaudio could not make the voice (result {result}).")
                : new Voice(this, bus, spatial, voice);
        }

        protected override void Free()
        {
            Native.BufferFree(handle);
        }
    }

    private sealed class Voice(AudioBuffer buffer, AudioBus? bus, bool spatial, nint handle)
        : AudioVoice(buffer, bus, spatial)
    {
        protected override long GetPosition() => Native.VoicePosition(handle);
        protected override void SeekTo(long frame) => Native.VoiceSeek(handle, frame);
        protected override void SetPaused(bool paused) => Native.VoiceSetPaused(handle, paused ? 1 : 0);
        protected override void SetVolume(float volume) => Native.VoiceSetVolume(handle, volume);
        protected override void SetPan(float pan) => Native.VoiceSetPan(handle, pan);
        protected override void SetLooping(bool looping) => Native.VoiceSetLooping(handle, looping ? 1 : 0);
        protected override void SetPitch(float pitch) => Native.VoiceSetPitch(handle, pitch);
        protected override bool GetIsPlaying() => Native.VoiceIsPlaying(handle) != 0;
        protected override bool GetAtEnd() => Native.VoiceAtEnd(handle) != 0;
        protected override void SetSpatial(bool enabled) => Native.VoiceSetSpatial(handle, enabled ? 1 : 0);
        protected override void SetWorldPosition(Vector3 position) =>
            Native.VoiceSetPosition(handle, position.X, position.Y, position.Z);
        protected override void SetVelocity(Vector3 velocity) =>
            Native.VoiceSetVelocity(handle, velocity.X, velocity.Y, velocity.Z);
        protected override void SetDirection(Vector3 direction) =>
            Native.VoiceSetDirection(handle, direction.X, direction.Y, direction.Z);
        protected override void SetAttenuationCore(AudioAttenuationModel model, float minDistance, float maxDistance,
            float rolloff, float dopplerFactor) =>
            Native.VoiceSetAttenuation(handle, (int)model, minDistance, maxDistance, rolloff, dopplerFactor);
        protected override void SetConeCore(float innerRadians, float outerRadians, float outerGain) =>
            Native.VoiceSetCone(handle, innerRadians, outerRadians, outerGain);
        protected override void SetLowPass(float cutoffHz) => Native.VoiceSetLowpass(handle, cutoffHz);
        protected override void Free() => Native.VoiceFree(handle);
    }

    private sealed class Stream(AudioDevice device, nint handle, int sampleRate, int channels, int capacityFrames)
        : AudioStream(device, sampleRate, channels, capacityFrames)
    {
        protected override long GetQueued() => Native.StreamQueued(handle);
        protected override long GetPlayed() => Native.StreamPlayed(handle);

        protected override unsafe int PutCore(ReadOnlySpan<float> interleaved)
        {
            fixed (float* samples = interleaved)
            {
                return (int)Native.StreamPut(handle, samples, interleaved.Length / Channels);
            }
        }

        protected override void FlushCore(long basePosition) => Native.StreamFlush(handle, basePosition);
        protected override void SetPaused(bool paused) => Native.StreamSetPaused(handle, paused ? 1 : 0);
        protected override void SetVolume(float volume) => Native.StreamSetVolume(handle, volume);
        protected override void SetRate(float rate) => Native.StreamSetRate(handle, rate);
        protected override void Free() => Native.StreamFree(handle);
    }
}
