using OpenTK.Mathematics;
using Serilog;
using Sundex.Audio;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Levels;
using NVector3 = System.Numerics.Vector3;

namespace Sundex.Render3D.Landscape.Audio;

/// <summary>
///     Runtime bridge connecting <see cref="Level" />, <see cref="World" />, <see cref="DayNight" />, and
///     <see cref="LevelPhysics" /> to <see cref="AudioDevice" />:
///     3D listener updates, <see cref="LevelVolumeKind.Audio" /> acoustic zone reverb &amp; weather muffling,
///     distance-culled/pooled 3D emitters (up to 48 active), amortized occlusion raycasts, weather beds,
///     and surface-aware footsteps.
/// </summary>
public sealed class LevelAudioRuntime : IDisposable
{
    public const int MaxActiveSpatialVoices = 48;
    public const int MaxOcclusionQueriesPerFrame = 8;
    public const float OpenAirCutoffHz = 20000f;
    public const float MuffledRainCutoffHz = 700f;
    public const float MuffledRainGain = 0.355f; // ~ -9 dB
    public const float MuffledWindGain = 0.30f;
    public const float OccludedCutoffHz = 900f;
    public const float OccludedGain = 0.50f;     // ~ -6 dB
    public const float OcclusionDampSeconds = 0.15f;

    private sealed class ActiveEmitterVoice(LevelAudioEmitter data, AudioVoice voice, string clipKey)
    {
        public LevelAudioEmitter Data = data;
        public AudioVoice Voice = voice;
        public string ClipKey = clipKey;
        public float TargetObstruction;
        public float CurrentObstruction;
        public float EffectiveGainMultiplier = 1f;
    }

    private readonly World _world;
    private readonly DayNight? _dayNight;
    private readonly LevelPhysics? _physics;
    private readonly Func<string, Stream>? _openAsset;
    private readonly Func<string, bool>? _assetExists;
    private readonly bool _ownsDevice;

    private readonly Dictionary<string, AudioBuffer> _clipCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, ActiveEmitterVoice> _activeVoices = [];
    private readonly List<LevelVolume> _zoneScratch = [];
    private readonly List<(LevelAudioEmitter Emitter, float DistSq, float Score)> _candidateScratch = [];
    private readonly HashSet<Guid> _wantedIdsScratch = [];
    private readonly List<Guid> _removeScratch = [];
    private readonly List<Guid> _occlusionOrder = [];

    private Level _level;
    private AudioBuffer? _fallbackEmitterBuffer;
    private AudioBuffer? _windBuffer;
    private AudioBuffer? _rainBuffer;
    private AudioVoice? _windVoice;
    private AudioVoice? _rainVoice;

    private string _activeZoneClip = "";
    private AudioVoice? _zoneAmbientVoice;
    private AudioVoice? _fadingOutZoneVoice;
    private float _zoneAmbientFade;
    private float _fadingOutZoneGain;

    private ReverbPreset _currentReverb = ReverbPreset.ForestOpen;
    private float _currentWeatherLpf = OpenAirCutoffHz;
    private float _currentRainMuffleGain = 1f;
    private float _currentWindMuffleGain = 1f;
    private float _masterVolume = 1f;
    private float _sfxVolume = 1f;
    private float _ambientVolume = 1f;
    private float _weatherVolume = 0.7f;
    private float _footstepsVolume = 0.75f;
    private int _occlusionCursor;
    private bool _disposed;

    public LevelAudioRuntime(
        Level level,
        World world,
        DayNight? dayNight = null,
        LevelPhysics? physics = null,
        Func<string, Stream>? openAsset = null,
        Func<string, bool>? assetExists = null,
        AudioDevice? device = null,
        bool ownsDevice = false,
        ILogger? logger = null)
    {
        _level = level;
        _world = world;
        _dayNight = dayNight;
        _physics = physics;
        _openAsset = openAsset;
        _assetExists = assetExists;

        if (device is not null)
        {
            Device = device;
            _ownsDevice = ownsDevice;
        }
        else
        {
            Device = AudioDevice.Open(logger ?? Log.Logger);
            _ownsDevice = true;
        }

        SfxBus = Device.CreateBus();
        SfxBus.ReverbSend = 0.35f;

        AmbientBus = Device.CreateBus();
        AmbientBus.ReverbSend = 0.45f;

        WeatherBus = Device.CreateBus();
        WeatherBus.ReverbSend = 0.12f;

        FootstepsBus = Device.CreateBus();
        FootstepsBus.ReverbSend = 0.25f;

        Footsteps = new FootstepController(world, Device, FootstepsBus);

        Device.SetReverb(_currentReverb);
        ApplyBusVolumes();
        InitWeatherBeds();
    }

    public AudioDevice Device { get; }
    public AudioBus SfxBus { get; }
    public AudioBus AmbientBus { get; }
    public AudioBus WeatherBus { get; }
    public AudioBus FootstepsBus { get; }
    public FootstepController Footsteps { get; }

    public ReverbPreset CurrentReverb => _currentReverb;
    public LevelVolume? ActiveAudioVolume { get; private set; }
    public int ActiveSpatialVoiceCount => _activeVoices.Count;
    public float CurrentWeatherLowPassHz => _currentWeatherLpf;
    public float CurrentRainMuffleGain => _currentRainMuffleGain;
    public float CurrentWindMuffleGain => _currentWindMuffleGain;

    public float MasterVolume
    {
        get => _masterVolume;
        set
        {
            _masterVolume = Math.Clamp(value, 0f, 2f);
            if (!_disposed) Device.Volume = _masterVolume;
        }
    }

    public float SfxVolume
    {
        get => _sfxVolume;
        set
        {
            _sfxVolume = Math.Clamp(value, 0f, 2f);
            ApplyBusVolumes();
        }
    }

    public float AmbientVolume
    {
        get => _ambientVolume;
        set
        {
            _ambientVolume = Math.Clamp(value, 0f, 2f);
            ApplyBusVolumes();
        }
    }

    public float WeatherVolume
    {
        get => _weatherVolume;
        set
        {
            _weatherVolume = Math.Clamp(value, 0f, 2f);
            ApplyBusVolumes();
        }
    }

    public float FootstepsVolume
    {
        get => _footstepsVolume;
        set
        {
            _footstepsVolume = Math.Clamp(value, 0f, 2f);
            Footsteps.Volume = _footstepsVolume;
            ApplyBusVolumes();
        }
    }

    /// <summary>Replaces the level reference after a level switch, releasing stale emitter voices.</summary>
    public void SwitchLevel(Level level)
    {
        _level = level;
        ReleaseAllEmitterVoices();
        StopZoneAmbient();
    }

    /// <summary>Synchronizes live voices immediately after level hot-reload or editor emitter edits.</summary>
    public void SyncEmitters()
    {
        if (_disposed) return;

        var byId = new Dictionary<Guid, LevelAudioEmitter>(_level.AudioEmitters.Count);
        foreach (var em in _level.AudioEmitters)
            byId[em.Id] = em;

        _removeScratch.Clear();
        foreach (var (id, active) in _activeVoices)
        {
            if (!byId.TryGetValue(id, out var updated) || !updated.Enabled
                || !string.Equals(active.ClipKey, updated.Clip, StringComparison.OrdinalIgnoreCase))
            {
                _removeScratch.Add(id);
            }
            else
            {
                active.Data = updated;
                ConfigureVoiceFromEmitter(active.Voice, updated, active.CurrentObstruction, active.EffectiveGainMultiplier);
            }
        }

        foreach (var id in _removeScratch)
            RemoveActiveVoice(id);
    }

    /// <summary>Returns the current active <see cref="AudioVoice" /> for an emitter ID, if active.</summary>
    public AudioVoice? TryGetEmitterVoice(Guid emitterId) =>
        _activeVoices.TryGetValue(emitterId, out var active) ? active.Voice : null;

    /// <summary>Returns the current smoothed obstruction factor [0..1] for an active emitter.</summary>
    public float GetEmitterObstruction(Guid emitterId) =>
        _activeVoices.TryGetValue(emitterId, out var active) ? active.CurrentObstruction : 0f;

    /// <summary>Auditions an audio clip path once in 2D (for editor Inspector preview).</summary>
    public bool AuditionClip(string clipPath, float volume = 0.85f)
    {
        if (_disposed) return false;
        var buffer = ResolveClipBuffer(clipPath, allowFallback: false);
        if (buffer is null) return false;
        buffer.PlayOnce(Math.Clamp(volume, 0f, 2f));
        return true;
    }

    /// <summary>
    ///     Plays a clip at a place in the level and returns its voice, which the caller disposes. Null when there's no such
    ///     clip.
    /// </summary>
    public AudioVoice? Play(string clipPath, Vector3 position, float volume = 1f, float pitch = 1f, bool looping = false)
    {
        if (_disposed || ResolveClipBuffer(clipPath, allowFallback: false) is not { } buffer) return null;
        var voice = buffer.CreateVoice(SfxBus, spatial: true);
        voice.SetAttenuation(AudioAttenuationModel.Inverse, 1.5f, 40f);
        voice.WorldPosition = ToNumerics(position);
        voice.Volume = Math.Clamp(volume, 0f, 4f);
        voice.Pitch = Math.Clamp(pitch, 0.1f, 4f);
        voice.Looping = looping;
        voice.Paused = false;
        return voice;
    }

    /// <summary>Moves a voice of <see cref="Play" />.</summary>
    public static void Place(AudioVoice voice, Vector3 position) => voice.WorldPosition = ToNumerics(position);

    /// <summary>Convenience overload accepting OpenTK vectors.</summary>
    public void Update(float dt, Vector3 position, Vector3 forward, Vector3 up, Vector3 velocity = default)
    {
        var listener = new AudioListener3D(
            ToNumerics(position),
            ToNumerics(forward),
            ToNumerics(up),
            ToNumerics(velocity));
        Update(dt, listener);
    }

    /// <summary>Updates listener pose, acoustic zone blending, 3D emitter pooling, occlusion raycasts, and weather beds.</summary>
    public void Update(float dt, in AudioListener3D listener)
    {
        if (_disposed) return;
        dt = Math.Clamp(dt, 0f, 0.25f);

        // 1. Listener transform
        Device.SetListener(listener);
        var listenerPosTk = ToOpenTk(listener.Position);

        // 2. Acoustic zone blending (LevelVolumeKind.Audio)
        UpdateAcousticZones(dt, listenerPosTk);

        // 3. Distance-culled & pooled 3D emitters + diurnal NightOnly syncing
        UpdateEmitters(dt, listenerPosTk);

        // 4. Amortized raycast occlusion (up to 8 queries/frame round-robin)
        UpdateOcclusion(dt, listenerPosTk);

        // 5. Dynamic weather beds (wind + rain)
        UpdateWeatherBeds();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ReleaseAllEmitterVoices();
        StopZoneAmbient();
        _windVoice?.Dispose();
        _rainVoice?.Dispose();
        _windBuffer?.Dispose();
        _rainBuffer?.Dispose();
        _fallbackEmitterBuffer?.Dispose();
        foreach (var buf in _clipCache.Values) buf.Dispose();
        _clipCache.Clear();

        Footsteps.Dispose();
        FootstepsBus.Dispose();
        WeatherBus.Dispose();
        AmbientBus.Dispose();
        SfxBus.Dispose();

        if (_ownsDevice) Device.Dispose();
    }

    private void UpdateAcousticZones(float dt, Vector3 listenerPos)
    {
        _zoneScratch.Clear();
        foreach (var vol in _level.Volumes)
        {
            if (vol.Kind == LevelVolumeKind.Audio && vol.Contains(listenerPos))
                _zoneScratch.Add(vol);
        }

        LevelVolume? chosen = null;
        var bestPriority = int.MinValue;
        foreach (var vol in _zoneScratch)
        {
            var priority = vol.TryGetFloat("priority", out var pf) ? (int)MathF.Round(pf) : 0;
            if (chosen is null || priority >= bestPriority)
            {
                bestPriority = priority;
                chosen = vol;
            }
        }

        ActiveAudioVolume = chosen;

        var targetReverb = ReverbPreset.ForestOpen;
        var muffleRain = false;
        var muffleWind = false;
        var targetClip = "";
        var targetAmbVol = 0.6f;
        var blendSeconds = 0.6f;

        if (chosen is not null)
        {
            if (chosen.TryGetString("reverbPreset", out var presetName) && !string.IsNullOrWhiteSpace(presetName))
                targetReverb = ReverbPreset.FromName(presetName);
            if (chosen.TryGetBool("muffleRain", out var mr))
                muffleRain = mr;
            if (chosen.TryGetBool("muffleWind", out var mw))
                muffleWind = mw;
            if (chosen.TryGetString("ambientClip", out var clip))
                targetClip = clip.Trim();
            if (chosen.TryGetFloat("ambientVolume", out var av))
                targetAmbVol = Math.Clamp(av, 0f, 2f);
            if (chosen.TryGetFloat("blendSeconds", out var bs))
                blendSeconds = Math.Clamp(bs, 0.02f, 10f);
        }

        var alpha = dt <= 0f ? 1f : 1f - MathF.Exp(-dt / MathF.Max(0.02f, blendSeconds * 0.35f));

        _currentReverb = ReverbPreset.Lerp(_currentReverb, targetReverb, alpha);
        Device.SetReverb(_currentReverb);

        var targetWeatherLpf = muffleRain ? MuffledRainCutoffHz : OpenAirCutoffHz;
        var targetRainGain = muffleRain ? MuffledRainGain : 1f;
        var targetWindGain = muffleWind ? MuffledWindGain : 1f;

        _currentWeatherLpf += (targetWeatherLpf - _currentWeatherLpf) * alpha;
        _currentRainMuffleGain += (targetRainGain - _currentRainMuffleGain) * alpha;
        _currentWindMuffleGain += (targetWindGain - _currentWindMuffleGain) * alpha;
        WeatherBus.LowPassCutoffHz = _currentWeatherLpf;

        // Zone 2D ambient bed cross-fade
        if (!string.Equals(_activeZoneClip, targetClip, StringComparison.OrdinalIgnoreCase))
        {
            _fadingOutZoneVoice?.Dispose();
            _fadingOutZoneVoice = _zoneAmbientVoice;
            _fadingOutZoneGain = _zoneAmbientVoice?.Volume ?? 0f;
            _zoneAmbientVoice = null;
            _zoneAmbientFade = 0f;
            _activeZoneClip = targetClip;

            if (!string.IsNullOrEmpty(targetClip))
            {
                var buf = ResolveClipBuffer(targetClip, allowFallback: false);
                if (buf is not null)
                {
                    _zoneAmbientVoice = buf.CreateVoice(AmbientBus, spatial: false);
                    _zoneAmbientVoice.Looping = true;
                    _zoneAmbientVoice.Volume = 0f;
                    _zoneAmbientVoice.Paused = false;
                }
            }
        }

        if (_zoneAmbientVoice is not null)
        {
            _zoneAmbientFade = Math.Min(1f, _zoneAmbientFade + (dt > 0f ? dt / MathF.Max(0.05f, blendSeconds) : 1f));
            _zoneAmbientVoice.Volume = targetAmbVol * _zoneAmbientFade;
        }

        if (_fadingOutZoneVoice is not null)
        {
            _fadingOutZoneGain = Math.Max(0f, _fadingOutZoneGain - (dt > 0f ? dt / MathF.Max(0.05f, blendSeconds) : 1f));
            if (_fadingOutZoneGain <= 1e-4f)
            {
                _fadingOutZoneVoice.Dispose();
                _fadingOutZoneVoice = null;
            }
            else
            {
                _fadingOutZoneVoice.Volume = _fadingOutZoneGain;
            }
        }
    }

    private void UpdateEmitters(float dt, Vector3 listenerPos)
    {
        var sunAlt = _dayNight is not null ? Ephemeris.Altitude(_dayNight.Sky.TowardSun) : 25f;

        _candidateScratch.Clear();
        foreach (var em in _level.AudioEmitters)
        {
            if (!em.Enabled || em.Volume <= 0f || em.MaxDistance <= 0f) continue;
            var timeMul = em.EvaluateTimeMultiplier(sunAlt);
            if (timeMul <= 1e-3f) continue;

            var cullDist = em.MaxDistance * 1.15f;
            var distSq = (em.Position - listenerPos).LengthSquared;
            if (distSq > cullDist * cullDist) continue;

            var dist = MathF.Sqrt(distSq);
            var score = (em.Volume * timeMul) / MathF.Max(dist, em.MinDistance);
            _candidateScratch.Add((em, distSq, score));
        }

        if (_candidateScratch.Count > MaxActiveSpatialVoices)
            _candidateScratch.Sort((a, b) => b.Score.CompareTo(a.Score));

        var limit = Math.Min(_candidateScratch.Count, MaxActiveSpatialVoices);
        _wantedIdsScratch.Clear();
        for (var i = 0; i < limit; i++)
            _wantedIdsScratch.Add(_candidateScratch[i].Emitter.Id);

        // Release distant / disabled / removed emitter voices
        _removeScratch.Clear();
        foreach (var id in _activeVoices.Keys)
            if (!_wantedIdsScratch.Contains(id))
                _removeScratch.Add(id);
        foreach (var id in _removeScratch)
            RemoveActiveVoice(id);

        // Spawn or update active voices
        for (var i = 0; i < limit; i++)
        {
            var em = _candidateScratch[i].Emitter;
            var timeMul = em.EvaluateTimeMultiplier(sunAlt);

            if (_activeVoices.TryGetValue(em.Id, out var active))
            {
                if (!string.Equals(active.ClipKey, em.Clip, StringComparison.OrdinalIgnoreCase))
                {
                    RemoveActiveVoice(em.Id);
                    SpawnEmitterVoice(em, timeMul);
                }
                else
                {
                    active.Data = em;
                    active.EffectiveGainMultiplier = timeMul;
                    ConfigureVoiceFromEmitter(active.Voice, em, active.CurrentObstruction, timeMul);
                }
            }
            else
            {
                SpawnEmitterVoice(em, timeMul);
            }
        }
    }

    private void SpawnEmitterVoice(LevelAudioEmitter em, float timeMul)
    {
        var buffer = ResolveClipBuffer(em.Clip, allowFallback: true);
        if (buffer is null) return;

        var voice = buffer.CreateVoice(AmbientBus, spatial: true);
        ConfigureVoiceFromEmitter(voice, em, obstruction: 0f, timeMul: timeMul);
        voice.Paused = false;

        var active = new ActiveEmitterVoice(em, voice, em.Clip)
        {
            EffectiveGainMultiplier = timeMul
        };
        _activeVoices[em.Id] = active;
        _occlusionOrder.Add(em.Id);
    }

    private void RemoveActiveVoice(Guid id)
    {
        if (!_activeVoices.Remove(id, out var active)) return;
        active.Voice.Dispose();
        _occlusionOrder.Remove(id);
    }

    private void ReleaseAllEmitterVoices()
    {
        foreach (var active in _activeVoices.Values)
            active.Voice.Dispose();
        _activeVoices.Clear();
        _occlusionOrder.Clear();
        _occlusionCursor = 0;
    }

    private void UpdateOcclusion(float dt, Vector3 listenerPos)
    {
        if (_occlusionOrder.Count == 0) return;

        var queries = Math.Min(MaxOcclusionQueriesPerFrame, _occlusionOrder.Count);
        for (var q = 0; q < queries; q++)
        {
            if (_occlusionCursor >= _occlusionOrder.Count) _occlusionCursor = 0;
            var id = _occlusionOrder[_occlusionCursor++];
            if (!_activeVoices.TryGetValue(id, out var active)) continue;

            active.TargetObstruction = active.Data.Occlude
                ? EvaluateObstruction(listenerPos, active.Data.Position)
                : 0f;
        }

        var dampAlpha = dt <= 0f ? 1f : 1f - MathF.Exp(-dt / OcclusionDampSeconds);
        foreach (var active in _activeVoices.Values)
        {
            var next = active.CurrentObstruction + (active.TargetObstruction - active.CurrentObstruction) * dampAlpha;
            if (MathF.Abs(next - active.TargetObstruction) < 1e-4f) next = active.TargetObstruction;
            active.CurrentObstruction = next;
            ApplyOcclusionToVoice(active.Voice, active.Data, next, active.EffectiveGainMultiplier);
        }
    }

    /// <summary>
    ///     Computes obstruction in [0, 1] between listener and emitter using <see cref="LevelPhysics" /> solid raycasts
    ///     plus a coarse 4-step <see cref="World.HeightAt" /> hill-crest check for distant emitters.
    /// </summary>
    public float EvaluateObstruction(Vector3 listenerPos, Vector3 emitterPos)
    {
        var delta = emitterPos - listenerPos;
        var dist = delta.Length;
        if (dist < 0.25f) return 0f;

        // Slight inward trim so a collider right at the emitter anchor doesn't false-hit the emitter itself.
        var dir = delta / dist;
        var castLen = MathF.Max(0.1f, dist - 0.15f);
        var rayOrigin = listenerPos + dir * 0.08f;
        var rayDelta = dir * castLen;

        var obstruction = 0f;
        if (_physics is not null
            && _physics.Physics.CastRay((Vector3d)rayOrigin, rayDelta, out var hit,
                CollisionLayers.Solid & ~CollisionLayers.Character))
        {
            var kind = LandscapeColliders.KindOf(_physics.Physics.GetUserData(hit.Shape));
            obstruction = kind == ColliderKind.Tree ? 0.35f : 1.0f;
        }

        // Coarse 4-step terrain hill-crest check beyond physics streaming margin (or when physics is absent).
        if (obstruction < 1.0f && (_physics is null || dist > _physics.Landscape.Margin))
        {
            for (var step = 1; step <= 4; step++)
            {
                var t = step * 0.2f;
                var samplePos = listenerPos + delta * t;
                var groundY = _world.HeightAt(samplePos.X, samplePos.Z);
                if (groundY > samplePos.Y + 0.35f)
                {
                    obstruction = 1.0f;
                    break;
                }
            }
        }

        return obstruction;
    }

    private static void ConfigureVoiceFromEmitter(AudioVoice voice, LevelAudioEmitter em, float obstruction, float timeMul)
    {
        voice.Looping = em.Looping;
        voice.Pitch = em.Pitch;
        voice.WorldPosition = ToNumerics(em.Position);
        voice.SetAttenuation(em.Attenuation, em.MinDistance, em.MaxDistance, em.Rolloff);
        ApplyOcclusionToVoice(voice, em, obstruction, timeMul);
    }

    private static void ApplyOcclusionToVoice(AudioVoice voice, LevelAudioEmitter em, float obstruction, float timeMul)
    {
        var occ = Math.Clamp(obstruction, 0f, 1f);
        // Log-frequency interpolation from 20000 Hz (clear) down to 900 Hz (occluded).
        var logClear = MathF.Log(OpenAirCutoffHz);
        var logOccl = MathF.Log(OccludedCutoffHz);
        var cutoff = MathF.Exp(logClear + (logOccl - logClear) * occ);
        var gainMul = 1f + (OccludedGain - 1f) * occ;

        voice.LowPassCutoffHz = cutoff;
        voice.Volume = em.Volume * timeMul * gainMul;
    }

    private void InitWeatherBeds()
    {
        _windBuffer = ProceduralAudioClips.CreateWindBed(Device);
        _windVoice = _windBuffer.CreateVoice(WeatherBus, spatial: false);
        _windVoice.Looping = true;
        _windVoice.Volume = 0f;
        _windVoice.Paused = false;

        _rainBuffer = ProceduralAudioClips.CreateRainBed(Device);
        _rainVoice = _rainBuffer.CreateVoice(WeatherBus, spatial: false);
        _rainVoice.Looping = true;
        _rainVoice.Volume = 0f;
        _rainVoice.Paused = false;
    }

    private void UpdateWeatherBeds()
    {
        float windSpeed;
        float gustStrength;
        if (_world.WindField is { } wf)
        {
            var stats = wf.LastStats;
            windSpeed = stats.GlobalWind.Length;
            gustStrength = stats.GustStrength;
            if (windSpeed <= 1e-4f) windSpeed = Math.Clamp(_level.Environment.WindStrength, 0f, 5f);
        }
        else
        {
            windSpeed = Math.Clamp(_level.Environment.WindStrength, 0f, 5f);
            gustStrength = 0.25f * windSpeed;
        }

        if (_windVoice is not null)
        {
            var windNorm = Math.Clamp((windSpeed + gustStrength * 0.5f) / 4.5f, 0f, 1f);
            _windVoice.Volume = windNorm * 0.22f * _currentWindMuffleGain;
            _windVoice.Pitch = 0.85f + windNorm * 0.35f;
        }

        bool isRain;
        float intensity;
        if (_world.GpuPrecipitation is { } precip && precip.LastStats.Intensity > 0f)
        {
            isRain = precip.LastStats.IsRain;
            intensity = precip.LastStats.Intensity;
        }
        else
        {
            (isRain, intensity) = _world.ResolveWeather();
            intensity *= _world.PrecipitationAmount;
        }

        if (_rainVoice is not null)
        {
            var rainGain = isRain ? Math.Clamp(intensity, 0f, 1f) * 0.42f * _currentRainMuffleGain : 0f;
            _rainVoice.Volume = rainGain;
        }
    }

    private void StopZoneAmbient()
    {
        _zoneAmbientVoice?.Dispose();
        _zoneAmbientVoice = null;
        _fadingOutZoneVoice?.Dispose();
        _fadingOutZoneVoice = null;
        _activeZoneClip = "";
        _zoneAmbientFade = 0f;
        _fadingOutZoneGain = 0f;
    }

    private AudioBuffer? ResolveClipBuffer(string clipPath, bool allowFallback)
    {
        if (string.IsNullOrWhiteSpace(clipPath))
            return allowFallback ? GetFallbackEmitterBuffer() : null;

        if (_clipCache.TryGetValue(clipPath, out var cached))
            return cached;

        if (_openAsset is not null && (_assetExists is null || _assetExists(clipPath)))
        {
            try
            {
                using var stream = _openAsset(clipPath);
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                var buf = AudioLoader.LoadBuffer(Device, ms.ToArray(), targetChannels: 1);
                _clipCache[clipPath] = buf;
                return buf;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or NotSupportedException)
            {
                // Fall through to procedural fallback when allowed
            }
        }

        return allowFallback ? GetFallbackEmitterBuffer() : null;
    }

    private AudioBuffer GetFallbackEmitterBuffer() =>
        _fallbackEmitterBuffer ??= ProceduralAudioClips.CreateAmbientFallback(Device);

    private void ApplyBusVolumes()
    {
        if (_disposed) return;
        SfxBus.Volume = _sfxVolume;
        AmbientBus.Volume = _ambientVolume;
        WeatherBus.Volume = _weatherVolume;
        FootstepsBus.Volume = _footstepsVolume;
    }

    private static NVector3 ToNumerics(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToOpenTk(NVector3 v) => new(v.X, v.Y, v.Z);
}
