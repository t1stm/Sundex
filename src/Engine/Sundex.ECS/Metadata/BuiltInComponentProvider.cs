using System.Buffers;
using System.Text.Json;
using Arch.Core;
using OpenTK.Mathematics;
using Sundex.ECS.Components;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.ECS;

/// <summary>Provides built-in <see cref="ComponentRegistration" /> entries for standard engine components.</summary>
public sealed class BuiltInComponentProvider : ISundexComponentProvider
{
    public static BuiltInComponentProvider Instance { get; } = new();

    private static readonly IReadOnlyList<ComponentRegistration> BuiltIns =
    [
        CreateLightEmitterRegistration(),
        CreateAudioSourceRegistration(),
        CreateGrownTreeRegistration()
    ];

    public IReadOnlyList<ComponentRegistration> GetRegistrations() => BuiltIns;

    /// <summary>A <c>sundex.light_emitter</c> component's JSON as the <see cref="LightEmitter" /> a game entity gets.</summary>
    public static LightEmitter ReadLightEmitter(JsonElement json)
    {
        var value = LightEmitter.Default;
        if (json.ValueKind != JsonValueKind.Object) return value;
        if (json.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
            && Enum.TryParse<LevelLightType>(t.GetString(), true, out var lt))
            value.Type = lt;
        if (json.TryGetProperty("color", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() == 3)
            value.Color = new Vector3(c[0].GetSingle(), c[1].GetSingle(), c[2].GetSingle());
        if (json.TryGetProperty("intensity", out var i) && i.TryGetSingle(out var iv)) value.Intensity = iv;
        if (json.TryGetProperty("radius", out var r) && r.TryGetSingle(out var rv)) value.Radius = rv;
        if (json.TryGetProperty("innerCone", out var ic) && ic.TryGetSingle(out var icv)) value.InnerCone = icv;
        if (json.TryGetProperty("outerCone", out var oc) && oc.TryGetSingle(out var ocv)) value.OuterCone = ocv;
        if (json.TryGetProperty("nightOnly", out var n) && (n.ValueKind == JsonValueKind.True || n.ValueKind == JsonValueKind.False))
            value.NightOnly = n.GetBoolean();
        return value;
    }

    private static ComponentRegistration CreateLightEmitterRegistration()
    {
        var schema = new ComponentSchema(
            TypeId: "sundex.light_emitter",
            DisplayName: "Light Emitter",
            Category: "Engine",
            Gizmo: ComponentGizmo.Sphere,
            Fields:
            [
                new ComponentFieldSchema("Type", "type", "Type", "Light", ComponentFieldKind.Enum,
                    EnumNames: ["Point", "Spot"], DefaultValueJson: "\"Point\""),
                new ComponentFieldSchema("Color", "color", "Color", "Light", ComponentFieldKind.Vector3,
                    Widget: FieldWidget.Color, DefaultValueJson: "[1,0.72,0.42]"),
                new ComponentFieldSchema("Intensity", "intensity", "Intensity (cd)", "Light", ComponentFieldKind.Float,
                    Min: 0, Step: 5, DefaultValueJson: "140"),
                new ComponentFieldSchema("Radius", "radius", "Radius", "Light", ComponentFieldKind.Float,
                    Min: 0.5, Max: 100, Step: 0.5, DrivesGizmoRadius: true, DefaultValueJson: "16"),
                new ComponentFieldSchema("InnerCone", "innerCone", "Inner Cone", "Spot", ComponentFieldKind.Float,
                    Min: 1, Max: 85, Step: 1, DefaultValueJson: "22"),
                new ComponentFieldSchema("OuterCone", "outerCone", "Outer Cone", "Spot", ComponentFieldKind.Float,
                    Min: 1, Max: 89, Step: 1, DefaultValueJson: "38"),
                new ComponentFieldSchema("NightOnly", "nightOnly", "Night Only", "Schedule", ComponentFieldKind.Bool,
                    DefaultValueJson: "false")
            ]);

        static LightEmitter Read(JsonElement json) => ReadLightEmitter(json);

        static JsonElement Write(in LightEmitter value)
        {
            var buffer = new ArrayBufferWriter<byte>(256);
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WriteString("type", value.Type.ToString());
                w.WritePropertyName("color");
                w.WriteStartArray();
                w.WriteNumberValue(value.Color.X);
                w.WriteNumberValue(value.Color.Y);
                w.WriteNumberValue(value.Color.Z);
                w.WriteEndArray();
                w.WriteNumber("intensity", value.Intensity);
                w.WriteNumber("radius", value.Radius);
                w.WriteNumber("innerCone", value.InnerCone);
                w.WriteNumber("outerCone", value.OuterCone);
                w.WriteBoolean("nightOnly", value.NightOnly);
                w.WriteEndObject();
            }
            using var doc = JsonDocument.Parse(buffer.WrittenMemory);
            return doc.RootElement.Clone();
        }

        return new ComponentRegistration(
            schema,
            createDefaultJson: () => { var d = LightEmitter.Default; return Write(in d); },
            attachFromJson: (world, entity, json) =>
            {
                var comp = Read(json);
                if (world.Has<LightEmitter>(entity)) world.Set(entity, in comp);
                else world.Add(entity, in comp);
            },
            serializeFromEntity: (world, entity) =>
                world.Has<LightEmitter>(entity) ? Write(in world.Get<LightEmitter>(entity)) : null,
            removeFromEntity: (world, entity) =>
            {
                if (world.Has<LightEmitter>(entity)) world.Remove<LightEmitter>(entity);
            },
            hasOnEntity: (world, entity) => world.Has<LightEmitter>(entity),
            normalizeJson: json => { var c = Read(json); return Write(in c); });
    }

    private static ComponentRegistration CreateGrownTreeRegistration()
    {
        var schema = new ComponentSchema(
            TypeId: LevelGrownTree.ComponentType,
            DisplayName: "Grown Tree",
            Category: "Engine",
            Gizmo: ComponentGizmo.None,
            Fields:
            [
                new ComponentFieldSchema("Species", "species", "Species", "Tree", ComponentFieldKind.Enum,
                    EnumNames: Enum.GetNames<TreeKind>(), DefaultValueJson: "\"Oak\""),
                new ComponentFieldSchema("Age", "age", "Age", "Tree", ComponentFieldKind.Float,
                    Min: 0, Max: 1, Step: 0.05, DefaultValueJson: "0.7"),
                new ComponentFieldSchema("Dead", "dead", "Dead", "Tree", ComponentFieldKind.Bool, DefaultValueJson: "false")
            ]);

        static GrownTree Read(JsonElement json)
        {
            var (species, age, dead) = LevelGrownTree.Read(json);
            return new GrownTree { Species = species, Age = age, Dead = dead };
        }

        static JsonElement Write(in GrownTree value) =>
            JsonSerializer.SerializeToElement(new { species = value.Species.ToString(), age = value.Age, dead = value.Dead });

        return new ComponentRegistration(
            schema,
            createDefaultJson: () => Write(Read(default)),
            attachFromJson: (world, entity, json) =>
            {
                var comp = Read(json);
                if (world.Has<GrownTree>(entity)) world.Set(entity, in comp);
                else world.Add(entity, in comp);
            },
            serializeFromEntity: (world, entity) =>
                world.Has<GrownTree>(entity) ? Write(in world.Get<GrownTree>(entity)) : null,
            removeFromEntity: (world, entity) =>
            {
                if (world.Has<GrownTree>(entity)) world.Remove<GrownTree>(entity);
            },
            hasOnEntity: (world, entity) => world.Has<GrownTree>(entity),
            normalizeJson: json => Write(Read(json)));
    }

    private static ComponentRegistration CreateAudioSourceRegistration()
    {
        var schema = new ComponentSchema(
            TypeId: "sundex.audio_source",
            DisplayName: "Audio Source",
            Category: "Engine",
            Gizmo: ComponentGizmo.Sphere,
            Fields:
            [
                new ComponentFieldSchema("Clip", "clip", "Clip", "Audio", ComponentFieldKind.String,
                    Widget: FieldWidget.AssetPath, AssetFilter: ".ogg;.wav", DefaultValueJson: "\"\""),
                new ComponentFieldSchema("Volume", "volume", "Volume", "Audio", ComponentFieldKind.Float,
                    Min: 0, Max: 2, Step: 0.05, DefaultValueJson: "0.85"),
                new ComponentFieldSchema("MinDist", "minDist", "Min Distance", "Attenuation", ComponentFieldKind.Float,
                    Min: 0.1, Max: 50, Step: 0.5, DefaultValueJson: "2"),
                new ComponentFieldSchema("MaxDist", "maxDist", "Max Distance", "Attenuation", ComponentFieldKind.Float,
                    Min: 1, Max: 200, Step: 1, DrivesGizmoRadius: true, DefaultValueJson: "28"),
                new ComponentFieldSchema("Looping", "looping", "Looping", "Audio", ComponentFieldKind.Bool,
                    DefaultValueJson: "true")
            ]);

        static AudioSource Read(JsonElement json)
        {
            var value = AudioSource.Default;
            if (json.ValueKind != JsonValueKind.Object) return value;
            if (json.TryGetProperty("clip", out var c) && c.ValueKind == JsonValueKind.String) value.Clip = c.GetString() ?? "";
            if (json.TryGetProperty("volume", out var v) && v.TryGetSingle(out var vv)) value.Volume = vv;
            if (json.TryGetProperty("minDist", out var mn) && mn.TryGetSingle(out var mnv)) value.MinDist = mnv;
            if (json.TryGetProperty("maxDist", out var mx) && mx.TryGetSingle(out var mxv)) value.MaxDist = mxv;
            if (json.TryGetProperty("looping", out var l) && (l.ValueKind == JsonValueKind.True || l.ValueKind == JsonValueKind.False))
                value.Looping = l.GetBoolean();
            return value;
        }

        static JsonElement Write(in AudioSource value)
        {
            var buffer = new ArrayBufferWriter<byte>(256);
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WriteString("clip", value.Clip ?? "");
                w.WriteNumber("volume", value.Volume);
                w.WriteNumber("minDist", value.MinDist);
                w.WriteNumber("maxDist", value.MaxDist);
                w.WriteBoolean("looping", value.Looping);
                w.WriteEndObject();
            }
            using var doc = JsonDocument.Parse(buffer.WrittenMemory);
            return doc.RootElement.Clone();
        }

        return new ComponentRegistration(
            schema,
            createDefaultJson: () => { var d = AudioSource.Default; return Write(in d); },
            attachFromJson: (world, entity, json) =>
            {
                var comp = Read(json);
                if (world.Has<AudioSource>(entity)) world.Set(entity, in comp);
                else world.Add(entity, in comp);
            },
            serializeFromEntity: (world, entity) =>
                world.Has<AudioSource>(entity) ? Write(in world.Get<AudioSource>(entity)) : null,
            removeFromEntity: (world, entity) =>
            {
                if (world.Has<AudioSource>(entity)) world.Remove<AudioSource>(entity);
            },
            hasOnEntity: (world, entity) => world.Has<AudioSource>(entity),
            normalizeJson: json => { var c = Read(json); return Write(in c); });
    }
}
