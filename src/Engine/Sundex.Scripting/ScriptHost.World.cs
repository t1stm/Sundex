using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenTK.Mathematics;
using Sundex.Audio;
using Sundex.ECS;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Audio;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Scripting;

/// <summary>What nodes that go on over time change about an object. The newest one on a channel ends the others.</summary>
internal enum Channel : byte
{
    Position,
    Rotation,
    Light
}

// What the nodes do to the level.
public sealed partial class ScriptHost
{
    private const int MaxDepth = 32;

    private readonly record struct Sound(Guid Object, string Clip, AudioVoice Voice);

    private readonly Dictionary<(Guid Object, Channel Channel), int> _claims = [];
    private readonly Dictionary<string, JsonElement> _defaults = new(StringComparer.Ordinal);
    private readonly List<Guid> _lights = [];
    private readonly List<Sound> _sounds = [];

    /// <summary>The level as it runs, for a node that can't do without.</summary>
    internal LevelRuntime Running => Runtime ?? throw new InvalidOperationException("This node needs a level that is running.");

    /// <summary>Takes a channel of an object over from whatever changes it. Returns a number for <see cref="Owns" />.</summary>
    internal int Claim(Guid id, Channel channel) => _claims[(id, channel)] = _claims.GetValueOrDefault((id, channel)) + 1;

    internal bool Owns(Guid id, Channel channel, int claim) => _claims.GetValueOrDefault((id, channel)) == claim;

    internal Guid Spawn(string asset, Vector3 position, Vector3 rotation)
    {
        var runtime = Running;
        if (asset.Length == 0) return Guid.Empty;
        if (!asset.EndsWith(LevelPrefab.FileExtension, StringComparison.OrdinalIgnoreCase))
            return runtime.SpawnObject(new LevelObject { Name = Path.GetFileName(asset), Mesh = asset, Position = position, Rotation = rotation }).Id;
        var objects = runtime.LoadPrefab(asset).Instantiate(asset, position, rotation).Objects;
        foreach (var obj in objects) runtime.SpawnObject(obj);
        return objects.Count > 0 ? objects[0].Id : Guid.Empty;
    }

    internal void Destroy(Guid id)
    {
        var runtime = Running;
        if (runtime.FindObject(id) is null) return;
        foreach (var graph in _instances)
            if (runtime.IsUnder(graph.Object, id))
            {
                _destroyed.Add(graph.Object);
                graph.Stop();
            }
        for (var i = _sounds.Count - 1; i >= 0; i--)
            if (runtime.IsUnder(_sounds[i].Object, id))
                StopSound(i);
        runtime.DestroyObject(id);
    }

    internal Guid FindNearest(Guid from, string wanted, Func<LevelObject, string, bool> matches)
    {
        var runtime = Running;
        var (nearest, best) = (Guid.Empty, float.MaxValue);
        var at = runtime.PoseOf(from)?.Position ?? Vector3.Zero;
        foreach (var live in runtime.Objects) Try(live);
        foreach (var live in runtime.Spawned) Try(live);
        return nearest;

        void Try(LevelObjectRuntime live)
        {
            if (live.Id == from || !matches(live.Data, wanted) || _destroyed.Contains(live.Id)) return;
            var distance = (live.WorldMatrix.Row3.Xyz - at).LengthSquared;
            if (distance < best) (nearest, best) = (live.Id, distance);
        }
    }

    internal void ForEachUnder<T>(Guid id, T argument, Action<LevelRuntime, Guid, T> change)
    {
        var runtime = Running;
        if (runtime.FindObject(id) is not null) Visit(id, 0);

        void Visit(Guid at, int depth)
        {
            change(runtime, at, argument);
            if (depth >= MaxDepth) return;
            foreach (var child in runtime.ChildrenOf(at)) Visit(child.Id, depth + 1);
        }
    }

    /// <summary>The light with <paramref name="id" />, or those on an object and under it. The next call uses the list again.</summary>
    internal List<Guid> LightsOf(Guid id)
    {
        _lights.Clear();
        var runtime = Running;
        if (id == Guid.Empty) return _lights;
        foreach (var light in Level.Lights)
            if (light.Id == id || runtime.IsUnder(light.ParentId, id))
                _lights.Add(light.Id);
        ForEachUnder(id, _lights, static (level, at, lights) =>
        {
            if (ComponentLights.Find(level.FindObject(at)!.Components) is not null) lights.Add(at);
        });
        return _lights;
    }

    /// <summary>The share of its intensity that a light has now by its own settings.</summary>
    internal float ScheduleOf(Guid id)
    {
        var runtime = Running;
        if (Level.FindLight(id) is { } light)
            return light.Intensity > 0f ? light.EvaluateIntensity(runtime.DayNight.TimeOfDay, SunAltitude(runtime)) / light.Intensity : 0f;
        return ComponentLights.Find(runtime.FindObject(id)?.Components ?? []) is { } component
               && ComponentLights.IsScheduled(ComponentLights.Read(component), SunAltitude(runtime))
            ? 1f
            : 0f;
    }

    internal float IntensityOf(Guid id)
    {
        if (Running.LightOverrideOf(id).Intensity is { } changed) return changed;
        if (Level.FindLight(id) is { } light) return light.Intensity;
        return ComponentLights.Find(Running.FindObject(id)?.Components ?? []) is { } component ? ComponentLights.Read(component).Intensity : 0f;
    }

    /// <summary>The body of an object that physics moves by itself, or null.</summary>
    internal BodyId? FallingBody(Guid id, [NotNull] out PhysicsWorld? physics)
    {
        var level = Running.Physics ?? throw new InvalidOperationException("The level runs without physics.");
        physics = level.Physics;
        return level.IsFalling(id) ? level.GetObjectBody(id) : null;
    }

    internal bool TryGetField(Guid id, string component, string field, out GraphValue value)
    {
        value = 0f;
        if (Running.FindObject(id) is not { } live) return false;
        foreach (var data in live.Components)
        {
            if (data.Type != component) continue;
            var json = Entities is { } entities && entities.TryGetEntity(id, out var entity)
                ? entities.Registry.SerializeFromEntity(entities.World, entity, component) ?? data.Data
                : data.Data;
            if (TryRead(json, field, out value)) return true;
            // A field that was never changed can be missing from the level's file.
            if (!_defaults.TryGetValue(component, out var defaults)) _defaults[component] = defaults = Registry.Components.CreateDefaultJson(component);
            return TryRead(defaults, field, out value);
        }
        return false;
    }

    private static bool TryRead(JsonElement json, string field, out GraphValue value)
    {
        value = 0f;
        foreach (var part in field.AsSpan().Split('.'))
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(field.AsSpan(part), out json))
                return false;
        var type = json.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.False => GraphValueType.Bool,
            JsonValueKind.Number => GraphValueType.Float,
            JsonValueKind.Array => json.GetArrayLength() switch { 2 => GraphValueType.Float2, 3 => GraphValueType.Float3, _ => GraphValueType.Float4 },
            _ => GraphValueType.String
        };
        return GraphValue.TryRead(json, type, out value);
    }

    internal bool TrySetField(Guid id, string component, string field, GraphValue value)
    {
        var runtime = Running;
        if (runtime.FindObject(id) is not { } live || !Registry.Components.TryGet(component, out var registration)) return false;
        for (var i = 0; i < live.Components.Count; i++)
        {
            if (live.Components[i].Type != component) continue;
            var root = JsonObject.Create(registration.NormalizeJson(live.Components[i].Data))!;
            var parts = field.Split('.');
            var at = root;
            foreach (var part in parts.AsSpan(..^1))
                at = at[part] as JsonObject ?? throw new ArgumentException($"Component '{component}' has no field '{field}'.");
            at[parts[^1]] = JsonValue.Create(value.ToJson());
            // This also drops a value that the field can't have.
            var data = registration.NormalizeJson(JsonSerializer.SerializeToElement(root, ScriptGraphJson.Default.JsonObject));
            var components = live.Components.ToArray();
            components[i] = new LevelComponentData(component, data);
            runtime.SetObjectComponents(id, components);
            if (Entities is { } entities && entities.TryGetEntity(id, out var entity))
                entities.Registry.AttachFromJson(entities.World, entity, component, data);
            return true;
        }
        return false;
    }

    internal void PlaySound(Guid id, string clip, float volume, float pitch, bool looping)
    {
        var runtime = Running;
        if (clip.Length == 0 || runtime.FindObject(id) is not { } live) return;
        SoundPlayed?.Invoke(id, clip);
        if (runtime.Audio is not { } audio) return;
        var voice = audio.Play(clip, live.WorldMatrix.Row3.Xyz, volume, pitch, looping)
                    ?? throw new ArgumentException($"There's no sound '{clip}', or it can't be read.");
        _sounds.Add(new Sound(id, clip, voice));
    }

    internal void StopSounds(Guid id, string clip)
    {
        for (var i = _sounds.Count - 1; i >= 0; i--)
            if (_sounds[i].Object == id && (clip.Length == 0 || _sounds[i].Clip == clip))
                StopSound(i);
    }

    // Sounds stay on their objects as those move, and are freed when they're over.
    private void UpdateSounds()
    {
        for (var i = _sounds.Count - 1; i >= 0; i--)
        {
            var sound = _sounds[i];
            if (!sound.Voice.IsPlaying) StopSound(i);
            else if (Running.FindObject(sound.Object) is { } live) LevelAudioRuntime.Place(sound.Voice, live.WorldMatrix.Row3.Xyz);
        }
    }

    private void StopSound(int index)
    {
        _sounds[index].Voice.Dispose();
        _sounds.RemoveAt(index);
    }

    private void StopAllSounds()
    {
        for (var i = _sounds.Count - 1; i >= 0; i--) StopSound(i);
    }
}
