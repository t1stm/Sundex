using System.Runtime.Versioning;
using System.Text;
using Android.Content;
using Android.OS;
using ActivityManager = Android.App.ActivityManager;
using ApplicationExitInfo = Android.App.ApplicationExitInfo;
using Reason = Android.App.ApplicationExitInfoReason;

namespace Sundex.Engine.Android;

/// <summary>What Android and the log know about a crash of the app's last run.</summary>
internal sealed class CrashReport(Context context)
{
    private const int LogLines = 15;
    private const int TraceLines = 60;

    private readonly string _log = Path.Combine((context.GetExternalFilesDir(null) ?? context.FilesDir)!.AbsolutePath, "log.txt");
    private readonly string _playing = Path.Combine(context.FilesDir!.AbsolutePath, "playing");
    private readonly string _reported = Path.Combine(context.FilesDir!.AbsolutePath, "reported");

    /// <summary>The path of a new log file. The last run's log stays next to it, as log-last.txt.</summary>
    public string StartLog()
    {
        if (File.Exists(_log)) File.Move(_log, Path.ChangeExtension(_log, null) + "-last.txt", overwrite: true);
        return _log;
    }

    /// <summary>Remembers whether the game is on the screen: Android may end it in the background, and that's no crash.</summary>
    public void MarkPlaying(bool isPlaying)
    {
        if (isPlaying) File.WriteAllText(_playing, "");
        else File.Delete(_playing);
    }

    /// <summary>The report of the last run, or null when it ended well or was reported already.</summary>
    public string? TakeLast()
    {
        var wasPlaying = File.Exists(_playing);
        MarkPlaying(false);
        try
        {
            return OperatingSystem.IsAndroidVersionAtLeast(30) ? Read(wasPlaying) : null;
        }
        catch (Exception exception)
        {
            // A broken report must not keep the game from starting.
            return $"The crash can't be read: {exception.Message}";
        }
    }

    [SupportedOSPlatform("android30.0")]
    private string? Read(bool wasPlaying)
    {
        var manager = (ActivityManager)context.GetSystemService(Context.ActivityService)!;
        if (manager.GetHistoricalProcessExitReasons(context.PackageName, 0, 1) is not [{ } last]) return null;
        var isCrash = (Reason)last.Reason is Reason.CrashNative or Reason.Crash or Reason.Anr or Reason.InitializationFailure;
        if (!isCrash && !(wasPlaying && (Reason)last.Reason is Reason.LowMemory or Reason.Signaled or Reason.ExcessiveResourceUsage)) return null;

        var time = last.Timestamp.ToString();
        if (File.Exists(_reported) && File.ReadAllText(_reported) == time) return null;
        File.WriteAllText(_reported, time);

        var report = new StringBuilder();
        report.AppendLine($"{(Reason)last.Reason}, status {last.Status}, {last.Rss >> 10} MB resident. {last.Description}");
        report.AppendLine($"{Build.Manufacturer} {Build.Model}, {Build.Hardware}, Android {Build.VERSION.Release}");
        if (File.Exists(_log))
            foreach (var line in File.ReadLines(_log).TakeLast(LogLines)) report.AppendLine(line);
        foreach (var line in Trace(last)) report.AppendLine(line);
        return report.ToString();
    }

    // ponytail: a native crash's trace is a protobuf, of which only the readable strings are taken: the abort message, the
    // functions and the libraries. Parse tombstone.proto if their order isn't enough.
    [SupportedOSPlatform("android30.0")]
    private static IEnumerable<string> Trace(ApplicationExitInfo info)
    {
        using var stream = info.TraceInputStream;
        if (stream is null) return [];
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var lines = new List<string>();
        var text = new StringBuilder();
        foreach (var b in bytes.ToArray())
        {
            if (b is >= 32 and < 127)
            {
                text.Append((char)b);
                continue;
            }
            if (text.Length >= 6) lines.Add(text.ToString());
            text.Clear();
        }
        // The crashed thread comes first, after the device's build and the registers.
        return lines.Distinct().Take(TraceLines);
    }
}
