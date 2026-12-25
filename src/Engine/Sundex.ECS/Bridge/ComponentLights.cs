using System.Runtime.CompilerServices;
using OpenTK.Mathematics;
using Sundex.ECS.Components;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.ECS;

/// <summary>The lights that objects of a level carry as Light Emitter components, without an ECS world.</summary>
public static class ComponentLights
{
    public const string ComponentType = "sundex.light_emitter";

    // A component is replaced when it changes, so each is parsed once.
    private static readonly ConditionalWeakTable<LevelComponentData, StrongBox<LightEmitter>> Parsed = [];

    /// <summary>The first Light Emitter among <paramref name="components" />, or null.</summary>
    public static LevelComponentData? Find(IReadOnlyList<LevelComponentData> components)
    {
        for (var i = 0; i < components.Count; i++)
            if (string.Equals(components[i].Type, ComponentType, StringComparison.Ordinal))
                return components[i];
        return null;
    }

    public static LightEmitter Read(LevelComponentData component) => Parsed.GetValue(component,
        static c => new StrongBox<LightEmitter>(BuiltInComponentProvider.ReadLightEmitter(c.Data))).Value;

    /// <summary>Whether the light is on at this time by its own settings.</summary>
    public static bool IsScheduled(in LightEmitter light, float sunAltitude) => !light.NightOnly || sunAltitude <= 0.08f;

    /// <summary>
    ///     Adds the lights of the objects of <paramref name="runtime" /> that aren't hidden, with what the running level
    ///     changed about them. Call it from <see cref="LevelRuntime.AppendLights" />.
    /// </summary>
    public static void Append(LevelRuntime runtime, LightTable lights, float sunAltitude)
    {
        Append(runtime, runtime.Objects, lights, sunAltitude);
        Append(runtime, runtime.Spawned, lights, sunAltitude);
    }

    private static void Append(LevelRuntime runtime, IReadOnlyList<LevelObjectRuntime> objects, LightTable lights, float sunAltitude)
    {
        for (var i = 0; i < objects.Count; i++)
        {
            var live = objects[i];
            if (live.Hidden || Find(live.Components) is not { } component) continue;
            var light = Read(component);
            var (intensity, color) = runtime.LightNow(live.Id, light.Intensity, light.Color, IsScheduled(light, sunAltitude) ? 1f : 0f);
            if (intensity <= 1e-4f || light.Radius <= 1e-4f) continue;
            var m = live.WorldMatrix;
            var position = new Vector3(m.M41, m.M42, m.M43);
            if (light.Type == LevelLightType.Spot)
                lights.AddSpotLight(position, Vector3.Normalize(new Vector3(-m.M31, -m.M32, -m.M33)), light.Radius,
                    color, intensity, light.InnerCone, light.OuterCone);
            else
                lights.AddPointLight(position, light.Radius, color, intensity);
        }
    }
}
