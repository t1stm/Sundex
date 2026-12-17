using System.Buffers.Binary;
using System.Numerics;
using Serilog.Core;
using Sundex.Audio.Miniaudio;
using Sundex.Audio.Null;

namespace Sundex.Audio.Tests;

/// <summary>
///     Verifies 3D listener, sound buses, shared algorithmic reverb, spatial voices, occlusion LPF,
///     3D one-shots, and WAV decoding on both NullAudioDevice and native MiniaudioDevice.
/// </summary>
public class SpatialAudioTests
{
    private const int Rate = AudioDevice.DefaultSampleRate;

    public static TheoryData<string> Backends => ["null", "miniaudio"];

    private static AudioDevice Open(string backend)
    {
        return backend == "null"
            ? new NullAudioDevice(Logger.None, Rate)
            : MiniaudioDevice.TryOpen(Logger.None, MiniaudioBackend.Null, null, Rate)
              ?? throw new InvalidOperationException("The native audio library did not load.");
    }

    private static float[] SineFrames(int frames, int channels = 1, float freqHz = 440f)
    {
        var data = new float[frames * channels];
        for (var i = 0; i < frames; i++)
        {
            var s = MathF.Sin(2f * MathF.PI * freqHz * i / Rate) * 0.25f;
            for (var c = 0; c < channels; c++)
                data[i * channels + c] = s;
        }
        return data;
    }

    private static byte[] BuildTestWav16(int frames, int channels, int sampleRate)
    {
        var dataBytes = frames * channels * 2;
        var wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(36 + dataBytes));
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), (ushort)channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), (ushort)(channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), (uint)dataBytes);

        for (var i = 0; i < frames; i++)
        {
            var s = (short)(MathF.Sin(2f * MathF.PI * 440f * i / sampleRate) * 16000f);
            for (var c = 0; c < channels; c++)
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + (i * channels + c) * 2, 2), s);
        }
        return wav;
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ListenerAndReverbStateUpdatesCleanly(string backend)
    {
        using var device = Open(backend);
        var pose = new AudioListener3D(
            new Vector3(10f, 2f, -5f),
            Vector3.Normalize(new Vector3(1f, 0f, -1f)),
            Vector3.UnitY,
            new Vector3(3f, 0f, 0f));

        device.SetListener(pose);
        device.SetListenerCone(0.8f, 1.8f, 0.35f);
        Assert.Equal(pose, device.LastListener);

        var cave = ReverbPreset.Cave;
        device.SetReverb(cave);
        Assert.Equal(cave, device.LastReverb);

        var blend = ReverbPreset.Lerp(ReverbPreset.ForestOpen, ReverbPreset.StoneHall, 0.5f);
        device.SetReverb(blend);
        Assert.Equal(blend, device.LastReverb);
        Assert.Equal(ReverbPreset.WoodRoom, ReverbPreset.FromName("wood_room"));
        Assert.Equal(ReverbPreset.Cave, ReverbPreset.FromName("CAVE"));
        Assert.Equal(ReverbPreset.None, ReverbPreset.FromName("unknown"));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void SoundBusesSupportHierarchyLpfAndReverbSend(string backend)
    {
        using var device = Open(backend);
        using var sfxBus = device.CreateBus();
        using var weatherBus = device.CreateBus(sfxBus);

        sfxBus.Volume = 0.8f;
        sfxBus.ReverbSend = 0.4f;
        weatherBus.Volume = 0.6f;
        weatherBus.LowPassCutoffHz = 700f;
        weatherBus.ReverbSend = 0.15f;

        Assert.Equal(0.8f, sfxBus.Volume, 3);
        Assert.Equal(0.4f, sfxBus.ReverbSend, 3);
        Assert.Equal(700f, weatherBus.LowPassCutoffHz, 1);
        Assert.Same(sfxBus, weatherBus.Parent);

        using var buffer = device.CreateBuffer(SineFrames(Rate / 4), 1, Rate);
        using var voice = buffer.CreateVoice(weatherBus, spatial: true);
        Assert.Same(weatherBus, voice.Bus);
        Assert.True(voice.Spatial);

        device.SetReverb(ReverbPreset.StoneHall);
        voice.WorldPosition = new Vector3(4f, 1.5f, -3f);
        voice.Paused = false;
        Thread.Sleep(80);
        Assert.True(voice.IsPlaying);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void SpatialVoicePropertiesLoopingPitchAndOcclusionWork(string backend)
    {
        using var device = Open(backend);
        using var bus = device.CreateBus();
        using var buffer = device.CreateBuffer(SineFrames(Rate / 10), 1, Rate);
        using var voice = buffer.CreateVoice(bus, spatial: true);

        voice.Looping = true;
        voice.Pitch = 1.25f;
        voice.WorldPosition = new Vector3(5f, 2f, -8f);
        voice.Velocity = new Vector3(1f, 0f, 0f);
        voice.Direction = new Vector3(0f, 0f, 1f);
        voice.SetAttenuation(AudioAttenuationModel.Inverse, 2f, 30f, 1.5f, 0.5f);
        voice.SetCone(0.5f, 1.2f, 0.25f);
        voice.LowPassCutoffHz = 950f;

        Assert.True(voice.Looping);
        Assert.Equal(1.25f, voice.Pitch, 3);
        Assert.Equal(new Vector3(5f, 2f, -8f), voice.WorldPosition);
        Assert.Equal(new Vector3(1f, 0f, 0f), voice.Velocity);
        Assert.Equal(new Vector3(0f, 0f, 1f), voice.Direction);
        Assert.Equal(AudioAttenuationModel.Inverse, voice.AttenuationModel);
        Assert.Equal(2f, voice.MinDistance, 3);
        Assert.Equal(30f, voice.MaxDistance, 3);
        Assert.Equal(1.5f, voice.Rolloff, 3);
        Assert.Equal(0.5f, voice.DopplerFactor, 3);
        Assert.Equal(950f, voice.LowPassCutoffHz, 1);

        voice.Paused = false;
        Thread.Sleep(220);
        // Looping voice stays playing past the 100 ms clip duration
        Assert.True(voice.IsPlaying);
        Assert.False(voice.AtEnd);

        voice.Looping = false;
        Thread.Sleep(220);
        Assert.True(voice.AtEnd);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void PlayOnce3DRunsAndReclaimsWithoutCrash(string backend)
    {
        using var device = Open(backend);
        using var bus = device.CreateBus();
        using var buffer = device.CreateBuffer(SineFrames(Rate / 20), 1, Rate);

        for (var i = 0; i < 6; i++)
        {
            buffer.PlayOnce3D(
                new Vector3(i * 2f, 0f, -3f),
                volume: 0.7f,
                pitch: 0.95f + i * 0.02f,
                minDistance: 1f,
                maxDistance: 25f,
                rolloff: 1.1f,
                lowPassCutoffHz: i % 2 == 0 ? 20000f : 1200f,
                bus: bus);
        }

        Thread.Sleep(120);
        // Trigger one more to exercise one-shot reclamation
        buffer.PlayOnce3D(Vector3.Zero, bus: bus);

        if (device is NullAudioDevice nullDev)
        {
            Assert.Equal(7, nullDev.OneShots3D.Count);
            Assert.Equal(1200f, nullDev.OneShots3D[1].LowPassCutoffHz, 1);
            Assert.Same(bus, nullDev.OneShots3D[0].Bus);
        }
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void DeviceDisposeCleansUpNestedBusesAndSpatialVoices(string backend)
    {
        var device = Open(backend);
        var rootBus = device.CreateBus();
        var childBus = device.CreateBus(rootBus);
        var buffer = device.CreateBuffer(SineFrames(Rate / 4), 1, Rate);
        var voice = buffer.CreateVoice(childBus, spatial: true);
        device.SetReverb(ReverbPreset.Cave);
        rootBus.ReverbSend = 0.5f;
        voice.Paused = false;
        Thread.Sleep(40);

        // Disposing device must cleanly tear down voices, buffers, child buses, parent buses, and reverb node.
        device.Dispose();
        Assert.False(voice.IsPlaying);
        childBus.Volume = 0.1f; // harmless after dispose
        voice.LowPassCutoffHz = 500f; // harmless after dispose
    }

    [Fact]
    public void AudioLoaderDecodesPcmWavViaNativeAndManagedFallback()
    {
        var wav = BuildTestWav16(frames: 4800, channels: 2, sampleRate: 48000);

        var decoded = AudioLoader.DecodeMemory(wav);
        Assert.Equal(2, decoded.Channels);
        Assert.Equal(48000, decoded.SampleRate);
        Assert.Equal(4800, decoded.Frames);
        Assert.Equal(4800 * 2, decoded.Samples.Length);
        Assert.Contains(decoded.Samples, s => MathF.Abs(s) > 0.1f);

        Assert.True(AudioLoader.TryDecodePcmWavManaged(wav, out var managed));
        Assert.Equal(decoded.Channels, managed.Channels);
        Assert.Equal(decoded.SampleRate, managed.SampleRate);
        Assert.Equal(decoded.Frames, managed.Frames);

        using var device = MiniaudioDevice.TryOpen(Logger.None, MiniaudioBackend.Null, null, Rate)!;
        using var buf = AudioLoader.LoadBuffer(device, wav, targetChannels: 1);
        Assert.Equal(1, buf.Channels);
        Assert.Equal(4800, buf.Frames);
    }
}
