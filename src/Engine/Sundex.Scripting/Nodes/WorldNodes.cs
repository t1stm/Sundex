using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;

namespace Sundex.Scripting;

internal static class WorldNodes
{
    private const string LightSocket = "A light, or an object, for the lights on it and under it. This object when it's left empty.";
    private const string ObjectSocket = "The object, or this one when it's left empty.";

    private static readonly string[] WeatherNames = Enum.GetNames<WeatherMode>();

    [SundexNode("light/setEnabled", DisplayName = "Set light on", Description =
        "Switches lights on or off. One that is switched back to what its schedule has at that time follows its schedule again.")]
    public static void SetEnabled(NodeContext c, [Socket(LightSocket)] Guid light, bool enabled = true)
    {
        foreach (var id in c.Host.LightsOf(light))
        {
            var on = c.Host.ScheduleOf(id) > 0.5f == enabled ? (bool?)null : enabled;
            c.Runtime.OverrideLight(id, c.Runtime.LightOverrideOf(id) with { On = on });
        }
    }

    [SundexNode("light/isEnabled", DisplayName = "Is light on", Description = "Whether any of the lights is on now.", Pure = true)]
    [return: Socket(Name = "enabled")]
    public static bool IsEnabled(NodeContext c, [Socket(LightSocket)] Guid light)
    {
        foreach (var id in c.Host.LightsOf(light))
            if (c.Runtime.LightOverrideOf(id).On ?? c.Host.ScheduleOf(id) > 0.5f)
                return true;
        return false;
    }

    [SundexNode("light/setIntensity", DisplayName = "Set light intensity", Description = "Changes how bright lights are when they're on.")]
    public static void SetIntensity(NodeContext c, [Socket(LightSocket)] Guid light, [Socket("Candela.")] float intensity = 40f)
    {
        foreach (var id in c.Host.LightsOf(light))
        {
            c.Host.Claim(id, Channel.Light);
            c.Runtime.OverrideLight(id, c.Runtime.LightOverrideOf(id) with { Intensity = MathF.Max(0f, intensity) });
        }
    }

    [SundexNode("light/fadeTo", DisplayName = "Fade light", Description = "Changes how bright lights are over some seconds.")]
    public static IEnumerator<float> FadeTo(NodeContext c, [Socket(LightSocket)] Guid light, [Socket("Candela.")] float intensity = 0f, float seconds = 1f)
    {
        var lights = c.Host.LightsOf(light).ToArray();
        var from = new float[lights.Length];
        var claims = new int[lights.Length];
        for (var i = 0; i < lights.Length; i++) (from[i], claims[i]) = (c.Host.IntensityOf(lights[i]), c.Host.Claim(lights[i], Channel.Light));
        for (var t = 0f; t < 1f;)
        {
            yield return 0f;
            t = ObjectNodes.Advance(t, seconds, c.DeltaTime);
            var mine = lights.Length == 0;
            for (var i = 0; i < lights.Length; i++)
            {
                if (!c.Host.Owns(lights[i], Channel.Light, claims[i])) continue;
                mine = true;
                c.Runtime.OverrideLight(lights[i], c.Runtime.LightOverrideOf(lights[i]) with { Intensity = MathF.Max(0f, MathHelper.Lerp(from[i], intensity, t)) });
            }
            if (!mine) yield return NodeContext.Cancelled;
        }
    }

    [SundexNode("light/setColor", DisplayName = "Set light colour", Description = "Changes the colour of lights.")]
    public static void SetColor(NodeContext c, [Socket(LightSocket)] Guid light, [Socket("Red, green and blue from 0 to 1.", Default = "[1,0.75,0.45]")] Vector3 color)
    {
        foreach (var id in c.Host.LightsOf(light)) c.Runtime.OverrideLight(id, c.Runtime.LightOverrideOf(id) with { Color = color });
    }

    [SundexNode("material/setGlow", DisplayName = "Set glow", Description = "Changes the light that the surface of an object gives off, and of those under it.")]
    public static void SetGlow(NodeContext c, [Socket(ObjectSocket)] Guid @object,
        [Socket("Red, green and blue. Above 1 is brighter.", Default = "[1,0.6,0.25]")] Vector3 color, float strength = 1f) =>
        c.Host.ForEachUnder(@object, color * strength, static (runtime, id, glow) => runtime.SetObjectGlow(id, glow));

    [SundexNode("material/resetGlow", DisplayName = "Reset glow", Description = "Gives the surface of an object the glow of its own materials back, and those under it.")]
    public static void ResetGlow(NodeContext c, [Socket(ObjectSocket)] Guid @object) =>
        c.Host.ForEachUnder(@object, 0, static (runtime, id, _) => runtime.SetObjectGlow(id, null));

    [SundexNode("audio/play", DisplayName = "Play sound", Description = "Plays a sound where an object is. Without a clip it does nothing.")]
    public static void Play(NodeContext c, [Socket("A sound file of the level.")] string clip, [Socket(ObjectSocket)] Guid @object,
        float volume = 1f, [Socket("1 for as it was recorded, 2 for twice as fast and high.")] float pitch = 1f,
        [Socket("Whether it starts over until it's stopped.")] bool looping = false) => c.Host.PlaySound(@object, clip, volume, pitch, looping);

    [SundexNode("audio/stop", DisplayName = "Stop sound", Description = "Stops the sounds that nodes play on an object.")]
    public static void Stop(NodeContext c, [Socket(ObjectSocket)] Guid @object, [Socket("Only this sound, or all of them when it's empty.")] string clip = "") =>
        c.Host.StopSounds(@object, clip);

    [SundexNode("environment/getTime", DisplayName = "Get time", Description = "The time of day in hours, from 0 to 24.", Pure = true)]
    [return: Socket(Name = "hours")]
    public static float GetTime(NodeContext c) => c.Runtime.DayNight.TimeOfDay;

    [SundexNode("environment/setTime", DisplayName = "Set time", Description = "Sets the clock.")]
    public static void SetTime(NodeContext c, [Socket("From 0 to 24.")] float hours = 12f)
    {
        c.Runtime.OverrideEnvironment();
        c.Runtime.DayNight.TimeOfDay = hours - 24f * MathF.Floor(hours / 24f);
        c.Host.SkipTime();
    }

    [SundexNode("environment/getSeason", DisplayName = "Get season", Description = "The time of year.", Pure = true)]
    [return: Socket("From 0 to 4, as the level's settings have it.", Name = "season")]
    public static float GetSeason(NodeContext c) => c.Runtime.World.Season;

    [SundexNode("environment/setSeason", DisplayName = "Set season", Description = "Changes the time of year.")]
    public static void SetSeason(NodeContext c, [Socket("From 0 to 4, as the level's settings have it.")] float season)
    {
        c.Runtime.OverrideEnvironment();
        c.Runtime.World.Season = season - 4f * MathF.Floor(season / 4f);
    }

    [SundexNode("environment/getWeather", DisplayName = "Get weather", Description = "The weather.", Pure = true)]
    [return: Socket(Name = "weather")]
    public static string GetWeather(NodeContext c) => WeatherNames[(int)c.Runtime.World.Weather];

    [SundexNode("environment/setWeather", DisplayName = "Set weather", Description = "Changes the weather.")]
    public static void SetWeather(NodeContext c,
        [Socket(Choices = ["Auto", "Clear", "LightSnow", "HeavySnow", "LightRain", "HeavyRain"])] string weather = "Auto")
    {
        if (!Enum.TryParse<WeatherMode>(weather, ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
            throw new ArgumentException($"There's no weather '{weather}'. It can be {string.Join(", ", WeatherNames)}.");
        c.Runtime.OverrideEnvironment();
        c.Runtime.World.Weather = mode;
    }

    [SundexNode("environment/isNight", DisplayName = "Is night", Description = "Whether the sun is down.", Pure = true)]
    [return: Socket(Name = "night")]
    public static bool IsNight(NodeContext c) => c.Host.IsNight;

    [SundexNode("component/get", DisplayName = "Get component value", Category = "Components", Description = "A value of a component on an object.", Pure = true)]
    public static void GetComponent(NodeContext c, [Socket(ObjectSocket)] Guid @object, out GraphValue value,
        [Socket("Whether the object has the component.")] out bool found,
        [NodeChoice("The component, such as sundex.light_emitter.")] string component = "",
        [NodeChoice("The field, with a dot into nested ones.")] string field = "") =>
        found = c.Host.TryGetField(@object, component, field, out value);

    [SundexNode("component/set", DisplayName = "Set component value", Category = "Components", Description = "Changes a value of a component on an object.")]
    [return: Socket("Whether the object has the component.", Name = "found")]
    public static bool SetComponent(NodeContext c, [Socket(ObjectSocket)] Guid @object, GraphValue value,
        [NodeChoice("The component, such as sundex.light_emitter.")] string component = "",
        [NodeChoice("The field, with a dot into nested ones.")] string field = "") => c.Host.TrySetField(@object, component, field, value);
}
