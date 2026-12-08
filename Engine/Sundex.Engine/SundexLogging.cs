using Serilog;
using Serilog.Events;
using Sundex.Reactive;

namespace Sundex.Engine;

public static class SundexLogging
{
    /// <summary>Sets the minimum level to <see cref="SundexEnvironment.LogLevel" /> when it is set.</summary>
    public static LoggerConfiguration MinimumLevelFromEnvironment(this LoggerConfiguration configuration) =>
        SundexEnvironment.LogLevel is { } level
            ? configuration.MinimumLevel.Is(Enum.Parse<LogEventLevel>(level, ignoreCase: true))
            : configuration;
}
