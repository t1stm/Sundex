using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Audio;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     A placed 3D spatial audio emitter stored in a <see cref="Level" /> (<c>audioEmitters[]</c>) and driven at
///     runtime by <see cref="Audio.LevelAudioRuntime" />.
/// </summary>
public sealed record LevelAudioEmitter
{
    private static readonly Dictionary<string, JsonElement> EmptyProperties = [];

    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? ParentId { get; init; }
    public Guid? PrefabInstanceId { get; init; }
    public string? PrefabMemberId { get; init; }
    public string Name { get; init; } = "Audio Emitter";

    /// <summary>Relative path or <c>$alias/path</c> to an audio file (WAV/FLAC/MP3). Empty uses a subtle procedural bed.</summary>
    public string Clip { get; init; } = "";

    public Vector3 Position { get; init; }
    public float Volume { get; init; } = 0.85f;
    public float Pitch { get; init; } = 1.0f;
    public float MinDistance { get; init; } = 2.0f;
    public float MaxDistance { get; init; } = 28.0f;
    public float Rolloff { get; init; } = 1.2f;
    public AudioAttenuationModel Attenuation { get; init; } = AudioAttenuationModel.Inverse;
    public bool Looping { get; init; } = true;
    public bool Occlude { get; init; } = true;
    public bool NightOnly { get; init; }
    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement> Properties { get; init; } = EmptyProperties;

    /// <summary>Returns the [0, 1] diurnal multiplier based on sun altitude when <see cref="NightOnly" /> is set.</summary>
    public float EvaluateTimeMultiplier(float sunAltitudeDeg)
    {
        if (!Enabled || Volume <= 0f || MaxDistance <= 0f) return 0f;
        return NightOnly ? LevelLight.NightFactor(sunAltitudeDeg) : 1f;
    }
}
