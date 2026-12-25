using Android.Util;
using Serilog.Core;
using Serilog.Events;

namespace Sundex.Engine.Android;

/// <summary>Writes the app's log to the system's, under the app's name.</summary>
internal sealed class LogcatSink(string tag) : ILogEventSink
{
    public void Emit(LogEvent logEvent)
    {
        var priority = logEvent.Level switch
        {
            LogEventLevel.Verbose => LogPriority.Verbose,
            LogEventLevel.Debug => LogPriority.Debug,
            LogEventLevel.Information => LogPriority.Info,
            LogEventLevel.Warning => LogPriority.Warn,
            LogEventLevel.Error => LogPriority.Error,
            _ => LogPriority.Assert
        };
        Log.WriteLine(priority, tag, logEvent.RenderMessage());
        // A log entry holds about 4000 bytes, and an exception can be longer.
        if (logEvent.Exception?.ToString() is { } exception)
            foreach (var line in exception.Split('\n')) Log.WriteLine(priority, tag, line);
    }
}
