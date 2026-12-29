using System.Globalization;
using System.Reflection;

namespace Sundex.Reactive;

/// <summary>Names the environment variable a <see cref="SundexEnvironment" /> property is read from.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SundexVariableAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    /// <summary>A former name, still read when <see cref="Name" /> is unset.</summary>
    public string? OldName { get; set; }

    /// <summary>The accepted values or tokens, separated by '|'. Any value when unset.</summary>
    public string? Values { get; set; }

    /// <summary>Numbers and sizes are clamped to this range.</summary>
    public double Min { get; set; } = double.NegativeInfinity;

    /// <inheritdoc cref="Min" />
    public double Max { get; set; } = double.PositiveInfinity;
}

/// <summary>
///     The SUNDEX_* environment variables, read together once at startup. An unset, blank or invalid
///     variable reads as null, or as an empty set. Setting a property overrides its variable for the
///     rest of the process.
/// </summary>
public static class SundexEnvironment
{
    // Declared before the properties whose initializers read it.
    private static readonly IReadOnlySet<string> Empty = new HashSet<string>();

    static SundexEnvironment() => Probe();

    /// <summary>Overrides the Sundex.Development switch.</summary>
    [SundexVariable("SUNDEX_DEV")]
    public static bool? Development { get; set; }

    /// <summary>Name of the graphics backend to use instead of the first that runs.</summary>
    [SundexVariable("SUNDEX_RENDER_BACKEND")]
    public static string? RenderBackend { get; set; }

    /// <summary>Part of the name of the Vulkan device to use.</summary>
    [SundexVariable("SUNDEX_VULKAN_DEVICE")]
    public static string? VulkanDevice { get; set; }

    /// <summary>Extra validation-layer checks for development builds.</summary>
    [SundexVariable("SUNDEX_VULKAN_VALIDATION", Values = "sync|gpu")]
    public static IReadOnlySet<string> VulkanValidation { get; set; } = Empty;

    /// <summary>Device features to treat as missing.</summary>
    [SundexVariable("SUNDEX_DISABLE_FEATURES", OldName = "SUNDEX_VULKAN_DISABLE",
        Values = "async-compute|transfer-queue|mesh-shader|task-shader|acceleration-structure|ray-query|opacity-micromap|divisor|rebar|wave64|shading-rate|push-descriptor|block-compression")]
    public static IReadOnlySet<string> DisabledFeatures { get; set; } = Empty;

    /// <summary>Opens the compute queue that async compute runs on, where the device has one.</summary>
    [SundexVariable("SUNDEX_ASYNC_COMPUTE")]
    public static bool AsyncCompute { get; set; }

    /// <summary>
    ///     How many of the first frames run one render pass at a time: each is submitted, waited for and logged, so the log's
    ///     last line names the pass that hangs the GPU.
    /// </summary>
    [SundexVariable("SUNDEX_GPU_STEPS", Min = 0)]
    public static int GpuSteps { get; set; }

    /// <summary>
    ///     Whether the GPU notes each render pass it starts and finishes, so that the log names the one it stopped in. Unlike
    ///     <see cref="GpuSteps" />, passes keep overlapping as they do without it.
    /// </summary>
    [SundexVariable("SUNDEX_GPU_MARKS")]
    public static bool GpuMarks { get; set; }

    /// <summary>Vulkan pipeline cache folder, or <c>off</c>.</summary>
    [SundexVariable("SUNDEX_PIPELINE_CACHE")]
    public static string? PipelineCache { get; set; }

    /// <summary>The Vulkan driver of an Android app, by the name of one that it brings along.</summary>
    [SundexVariable("SUNDEX_GRAPHICS_DRIVER")]
    public static string? GraphicsDriver { get; set; }

    [SundexVariable("SUNDEX_SLANGC")]
    public static string? Slangc { get; set; }

    [SundexVariable("SUNDEX_SPIRV_CROSS")]
    public static string? SpirvCross { get; set; }

    [SundexVariable("SUNDEX_SPIRV_VAL")]
    public static string? SpirvVal { get; set; }

    /// <summary>Window client size.</summary>
    [SundexVariable("SUNDEX_RESOLUTION", Min = 1, Max = 16384)]
    public static (int Width, int Height)? Resolution { get; set; }

    /// <summary>Shows HDR, where the desktop offers it.</summary>
    [SundexVariable("SUNDEX_HDR")]
    public static bool? Hdr { get; set; }

    /// <summary>Opens the window maximized, or not.</summary>
    [SundexVariable("SUNDEX_MAXIMIZE")]
    public static bool? Maximize { get; set; }

    [SundexVariable("SUNDEX_VSYNC", Values = "on|off|adaptive")]
    public static string? VSync { get; set; }

    /// <summary>Minimum log level, a Serilog level name.</summary>
    [SundexVariable("SUNDEX_LOG_LEVEL", Values = "verbose|debug|information|warning|error|fatal")]
    public static string? LogLevel { get; set; }

    /// <summary>Plays no audio when false.</summary>
    [SundexVariable("SUNDEX_AUDIO")]
    public static bool? Audio { get; set; }

    /// <summary>Overrides the desktop's reduced-motion setting.</summary>
    [SundexVariable("SUNDEX_REDUCED_MOTION")]
    public static bool? ReducedMotion { get; set; }

    /// <summary>Makes the left mouse button a finger on a touch screen, to try touch controls on a desktop.</summary>
    [SundexVariable("SUNDEX_TOUCH")]
    public static bool? Touch { get; set; }

    /// <summary>Seconds passed to every update and render instead of the measured frame time.</summary>
    [SundexVariable("SUNDEX_FIXED_DT", Min = 1e-4, Max = 1)]
    public static double? FixedDelta { get; set; }

    /// <summary>Closes the window after this many frames.</summary>
    [SundexVariable("SUNDEX_EXIT_AFTER", Min = 1)]
    public static int? ExitAfter { get; set; }

    /// <summary>Saves this frame as a PNG, written <c>frame:path</c>.</summary>
    [SundexVariable("SUNDEX_CAPTURE", Min = 1)]
    public static (int Frame, string Path)? Capture { get; set; }

    /// <summary>CSV file for per-pass GPU timings.</summary>
    [SundexVariable("SUNDEX_GPU_TIMINGS")]
    public static string? GpuTimings { get; set; }

    [SundexVariable("SUNDEX_RTGI", Values =
        "0|off|false|1|true|cache|cacheonly|2|half|halfres|finalgatherhalfres|3|full|fullres|finalgatherfullres|4|path|pathtraced")]
    public static string? RtGi { get; set; }

    /// <summary>How path-traced light follows its paths, as numbers separated by commas (<c>RtPathSettings</c>).</summary>
    [SundexVariable("SUNDEX_RT_PATH")]
    public static string? RtPath { get; set; }

    [SundexVariable("SUNDEX_RTGI_FG_DIST", Min = 4, Max = 125)]
    public static double? RtGiFinalGatherDistance { get; set; }

    [SundexVariable("SUNDEX_RTGI_FG_TMAX", Min = 8, Max = 300)]
    public static double? RtGiFinalGatherRayMax { get; set; }

    [SundexVariable("SUNDEX_RTGI_SHADOWMAP")]
    public static bool? RtGiShadowMap { get; set; }

    [SundexVariable("SUNDEX_RT_DEBUG", Values =
        "off|normals|normal|primarynormals|kind|geometrykind|pathtracer|referencepathtracer|average|averagedpaths")]
    public static string? RtDebug { get; set; }

    /// <summary>How the 3D renderer shades opaque geometry.</summary>
    [SundexVariable("SUNDEX_OPAQUE_PIPELINE", Values = "forward|visbuf")]
    public static string? OpaquePipeline { get; set; }

    [SundexVariable("SUNDEX_UPSCALER", Values = "off|fsr3|fsr4")]
    public static string? Upscaler { get; set; }

    /// <summary>Per-axis fraction of the output size the 3D scene renders at.</summary>
    [SundexVariable("SUNDEX_RENDER_SCALE", Min = 0.33, Max = 1)]
    public static double? RenderScale { get; set; }

    /// <summary>A library that exports AMD's <c>ffx_api</c> for Vulkan, to use for FSR 4 instead of the app's own.</summary>
    [SundexVariable("SUNDEX_FFX_LIBRARY")]
    public static string? FfxLibrary { get; set; }

    /// <summary>The variables the last <see cref="Probe" /> found set, with their raw values.</summary>
    public static IReadOnlyList<(string Name, string Value)> Set { get; private set; } = [];

    /// <summary>What the last <see cref="Probe" /> ignored, renamed or clamped.</summary>
    public static IReadOnlyList<string> Warnings { get; private set; } = [];

    /// <summary>Reads every variable again, replacing any value set in code.</summary>
    public static void Probe()
    {
        var set = new List<(string, string)>();
        var warnings = new List<string>();
        foreach (var property in typeof(SundexEnvironment).GetProperties(BindingFlags.Public | BindingFlags.Static))
        {
            if (property.GetCustomAttribute<SundexVariableAttribute>() is not { } variable) continue;

            var name = variable.Name;
            var raw = Read(name);
            if (raw is null && variable.OldName is { } oldName && Read(oldName) is { } old)
            {
                warnings.Add($"{oldName} is now {name}");
                (name, raw) = (oldName, old);
            }

            object? value = null;
            if (raw is not null)
            {
                set.Add((name, raw));
                value = Parse(property.PropertyType, raw, variable, out var problem);
                if (problem is not null) warnings.Add($"{name}='{raw}' {problem}");
            }

            property.SetValue(null, value ?? (property.PropertyType == typeof(IReadOnlySet<string>) ? Empty : null));
        }

        Set = set;
        Warnings = warnings;
    }

    private static string? Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    internal static object? Parse(Type propertyType, string raw, SundexVariableAttribute variable, out string? problem)
    {
        problem = null;
        var values = variable.Values?.Split('|');
        var lower = raw.ToLowerInvariant();
        var type = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        if (type == typeof(string))
        {
            if (values is null) return raw;
            if (values.Contains(lower)) return lower;
            problem = $"is ignored: expected {variable.Values}";
            return null;
        }

        if (type == typeof(IReadOnlySet<string>))
        {
            var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in lower.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (values is null || values.Contains(token)) tokens.Add(token);
                else problem = $"has unknown tokens, ignored: expected {variable.Values}";
            return tokens;
        }

        if (type == typeof(bool))
        {
            switch (lower)
            {
                case "1" or "true" or "on" or "yes": return true;
                case "0" or "false" or "off" or "no": return false;
            }
        }
        else if (type == typeof(int) && int.TryParse(raw, CultureInfo.InvariantCulture, out var integer))
        {
            return (int)Clamp(integer, variable, ref problem);
        }
        else if (type == typeof(double) && double.TryParse(raw, CultureInfo.InvariantCulture, out var number))
        {
            return Clamp(number, variable, ref problem);
        }
        else if (type == typeof((int, int)) && lower.Split('x') is [var w, var h] &&
                 int.TryParse(w, CultureInfo.InvariantCulture, out var width) &&
                 int.TryParse(h, CultureInfo.InvariantCulture, out var height))
        {
            return ((int)Clamp(width, variable, ref problem), (int)Clamp(height, variable, ref problem));
        }
        else if (type == typeof((int, string)) && raw.Split(':', 2) is [var f, { Length: > 0 } path] &&
                 int.TryParse(f, CultureInfo.InvariantCulture, out var frame))
        {
            return ((int)Clamp(frame, variable, ref problem), path);
        }

        problem = "is ignored: it doesn't parse";
        return null;
    }

    private static double Clamp(double value, SundexVariableAttribute variable, ref string? problem)
    {
        var clamped = Math.Clamp(value, variable.Min, variable.Max);
        if (clamped != value) problem = $"is clamped to {variable.Min}..{variable.Max}";
        return clamped;
    }
}
