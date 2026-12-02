using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Renderer;

namespace Sundex.Engine.Tests;

public class GraphicsBackendTests
{
    private readonly List<string> _warnings = [];
    private readonly ILogger _logger;

    public GraphicsBackendTests() =>
        _logger = new LoggerConfiguration().WriteTo.Sink(new Collector(_warnings)).CreateLogger();

    [Fact]
    public void Select_TakesTheFirstBackendThatPassesItsProbe()
    {
        FakeBackend first = new("Vulkan", false), second = new("OpenGL", true), third = new("GLES", true);

        Assert.Same(second, GraphicsBackend.Select([first, second, third], null, _logger));
        Assert.Equal(0, third.Probes);
        Assert.Equal(["Skipping the \"Vulkan\" graphics backend: \"Vulkan is unsupported\""], _warnings);
    }

    [Fact]
    public void Select_FallsBackToTheLastBackendWithoutProbingIt()
    {
        FakeBackend first = new("Vulkan", false), last = new("OpenGL", false);

        Assert.Same(last, GraphicsBackend.Select([first, last], null, _logger));
        Assert.Equal(0, last.Probes);
    }

    [Fact]
    public void Select_TakesTheForcedBackendByNameWithoutProbing()
    {
        FakeBackend first = new("Vulkan", true), second = new("OpenGL", true);

        Assert.Same(second, GraphicsBackend.Select([first, second], "opengl", _logger));
        Assert.Equal(0, first.Probes + second.Probes);
    }

    [Fact]
    public void Select_RejectsAForcedNameTheAppDoesNotList()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            GraphicsBackend.Select([new FakeBackend("OpenGL", true)], "Metal", _logger));

        Assert.Contains("only OpenGL", error.Message);
        Assert.Throws<ArgumentException>(() => GraphicsBackend.Select([], null, _logger));
    }

    private sealed class FakeBackend(string name, bool supported) : GraphicsBackend
    {
        public int Probes { get; private set; }
        public override string Name => name;

        public override bool Probe(out string reason)
        {
            Probes++;
            reason = $"{name} is unsupported";
            return supported;
        }

        public override void ConfigureWindow(NativeWindowSettings settings) { }

        public override IGraphicsDevice CreateDevice(NativeWindow window, ILogger logger) =>
            throw new NotSupportedException();
    }

    private sealed class Collector(List<string> warnings) : ILogEventSink
    {
        public void Emit(LogEvent logEvent)
        {
            if (logEvent.Level == LogEventLevel.Warning) warnings.Add(logEvent.RenderMessage());
        }
    }
}
