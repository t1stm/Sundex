using System.Diagnostics;
using System.Runtime.InteropServices;
using Sundex.Reactive;

namespace Sundex.Components.Abstractions;

/// <summary>The desktop's own say on motion, the one a browser reads for <c>prefers-reduced-motion</c>.</summary>
public static partial class Motion
{
    private static readonly Lazy<bool> Reduced = new(Read);

    /// <summary>
    ///     Whether the desktop turned animations off: GTK's <c>gtk-enable-animations</c> on Linux (KDE mirrors
    ///     its own switch into it; GNOME keeps it in gsettings), client-area animation on Windows. Read once.
    ///     <see cref="SundexEnvironment.ReducedMotion" /> overrides the desktop.
    /// </summary>
    public static bool SystemPrefersReduced() => Reduced.Value;

    private static bool Read()
    {
        if (SundexEnvironment.ReducedMotion is { } forced) return forced;
        try
        {
            if (OperatingSystem.IsWindows()) return SystemParametersInfo(0x1042, 0, out var animate, 0) && !animate;
            if (OperatingSystem.IsLinux()) return GtkSettings() ?? GSettings() ?? false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
        }

        // ponytail: macOS reads as no preference; its flag is NSWorkspace.accessibilityDisplayShouldReduceMotion.
        return false;
    }

    private static bool? GtkSettings()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        var file = Path.Combine(config, "gtk-3.0", "settings.ini");
        if (!File.Exists(file)) return null;
        foreach (var line in File.ReadLines(file))
        {
            var pieces = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pieces is ["gtk-enable-animations", var value]) return value is "false" or "0";
        }

        return null;
    }

    private static bool? GSettings()
    {
        using var process = Process.Start(new ProcessStartInfo("gsettings", "get org.gnome.desktop.interface enable-animations")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        });
        if (process is null) return null;
        if (!process.WaitForExit(1000))
        {
            process.Kill();
            return null;
        }

        var output = process.StandardOutput.ReadToEnd().Trim();
        return output is "true" or "false" ? output == "false" : null;
    }

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint parameter, [MarshalAs(UnmanagedType.Bool)] out bool value, uint winIni);
}
