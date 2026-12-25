using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using Serilog;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer;
using Sundex.Engine.Scenes;
using Sundex.Engine.Scenes.Arguments;
using Sundex.Engine.Threading;
using Sundex.Reactive;

namespace Sundex.Engine;

/// <summary>
///     Runs scenes: assets, globals, the scene manager, queued work and each frame. The host owns
///     the graphics context and calls <see cref="Update" /> and <see cref="Render" /> once a frame,
///     on the thread that context is current on.
/// </summary>
public sealed class GameRuntime(ILogger logger, Assembly[] assemblies, IGraphicsDevice device, IGameHost host)
    : IDisposable
{
    private readonly Queue<Action<GameRuntime>> _enqueuedEvents = new();
    private HdrWindow? _hdrWindow;

    public ILogger Logger { get; } = logger;
    public IGameHost Host { get; } = host;
    public AssetProvider AssetProvider { get; } = new(logger, [typeof(GameRuntime).Assembly, .. assemblies]);
    public Assembly[] AssetAssemblies => AssetProvider.AssetAssemblies;
    public SceneManager SceneManager { get; } = new(logger);
    public ThreadRunner ThreadRunner => AssetProvider.ThreadRunner;
    public GameGlobals Globals { get; } = new();

    /// <summary>What the context supports; filled in once it exists, before any scene initializes.</summary>
    public IGraphicsDevice Device => device;

    /// <inheritdoc cref="IGameHost.ClientSize" />
    public Vector2i ClientSize => Host.ClientSize;

    /// <inheritdoc cref="IGameHost.FramebufferSize" />
    public Vector2i FramebufferSize => Host.FramebufferSize;

    /// <summary>The pointer as the last update saw it.</summary>
    public PointerInput Pointer { get; private set; }

    /// <summary>The keyboard as the last update saw it.</summary>
    public KeyboardInput Keyboard { get; private set; }

    /// <summary>Connected gamepads as the last update saw them.</summary>
    public GamepadInput Gamepad { get; private set; }

    /// <summary>The fingers on the screen as the last update saw them.</summary>
    public TouchInput Touch { get; private set; }

    /// <summary>Named action map and prioritized input context stack.</summary>
    public InputSystem Input { get; } = new();

    /// <summary>Raised at the start of every update, before queued work and the scenes.</summary>
    public event Action<FrameEventArgs>? UpdateFrame;

    /// <summary>
    ///     Raised with a title and a message when a window action the platform refuses is
    ///     attempted; today only fullscreen on Wayland. The engine has no UI of its own, so
    ///     the active scene wires this to whatever it shows dialogs with - unwired, the
    ///     refusal only reaches the log.
    /// </summary>
    public Action<string, string>? OnWindowActionUnavailable { get; set; }

    /// <summary>
    ///     Ratio between physical framebuffer pixels and logical window (client) size, measured
    ///     as FramebufferSize / ClientSize rather than read from the platform's reported DPI or
    ///     content scale, which can disagree with the real framebuffer (on X11 a desktop scale
    ///     may only change Xft.dpi while the framebuffer stays 1:1 with the window). Correct on
    ///     every platform by construction, so no per-platform special-casing. False when the
    ///     client size is not yet known, in which case both scales come back as 1.
    /// </summary>
    public bool TryGetScreenScale(out float horizontalScale, out float verticalScale)
    {
        var client = ClientSize;
        var framebuffer = FramebufferSize;

        if (client.X <= 0 || client.Y <= 0)
        {
            horizontalScale = 1f;
            verticalScale = 1f;
            return false;
        }

        horizontalScale = (float)framebuffer.X / client.X;
        verticalScale = (float)framebuffer.Y / client.Y;
        return true;
    }

    /// <summary>Call once, with the initialized graphics context current.</summary>
    public void Initialize()
    {
        // This thread is the UI thread from here on: awaits come back to it, and reactive state
        // written from anywhere else is caught in Debug builds.
        Frame.Install();
        Rx.OnError = (exception, where) => Logger.Error(exception, "[Reactive] {Where} threw", where);
        Clipboard.Read = () => Host.ClipboardString;
        Clipboard.Write = text => Host.ClipboardString = text;

        AssetProvider.PreloadGraphics();

        // Some windowing backends don't reliably deliver a framebuffer-resize event on the
        // very first frame, so the viewport and the scenes are sized from the current
        // framebuffer here as well as from the event.
        Resize(FramebufferSize);
    }

    /// <summary>Sizes the viewport and the scenes to a new framebuffer.</summary>
    public void Resize(Vector2i framebufferSize)
    {
        var (width, height) = framebufferSize;
        SceneManager.Resize(width, height);
        Device.Resize(width, height);
    }

    /// <summary>Whether any deferred work is waiting in <see cref="Enqueue" />.</summary>
    public bool HasEnqueued
    {
        get
        {
            lock (_enqueuedEvents)
            {
                return _enqueuedEvents.Count > 0;
            }
        }
    }

    /// <summary>Whether the last <see cref="Update" /> ran a deferred action from <see cref="Enqueue" />.</summary>
    public bool LastUpdateDequeued { get; private set; }

    /// <summary>Runs <paramref name="action" /> on the frame thread at the start of a later update.</summary>
    public void Enqueue(Action<GameRuntime> action)
    {
        lock (_enqueuedEvents)
        {
            _enqueuedEvents.Enqueue(action);
        }

        Frame.Wake?.Invoke();
    }

    public void Update(double delta, PointerInput pointer, KeyboardInput keyboard, GamepadInput gamepad = default,
        TouchInput touch = default)
    {
        Pointer = pointer;
        Keyboard = keyboard;
        Gamepad = gamepad;
        Touch = touch;
        Input.Update(keyboard, pointer, gamepad);
        UpdateFrame?.Invoke(new FrameEventArgs(delta));
        AssetProvider.Update();
        ThreadRunner.Update();
        // Posted work, timers and tickers, then every effect whose state changed, before the
        // scenes lay out: ten writes in one handler cost one update.
        Frame.Pump();

        var initArguments = new InitArguments
        {
            StartingResolution = ClientSize,
            Capabilities = Device.Capabilities
        };

        LastUpdateDequeued = false;
        lock (_enqueuedEvents)
        {
            // One per frame, not the whole queue: an enqueued event is typically a scene
            // being built, so spreading them keeps a single frame from stalling on all of
            // them at once.
            if (_enqueuedEvents.TryDequeue(out var action))
            {
                LastUpdateDequeued = true;
                action(this);
                // initialize scenes enqueued using Enqueue() before anything else runs.
                SceneManager.Initialize(initArguments);
            }
        }

        SceneManager.Initialize(initArguments);
        SceneManager.Input(pointer, keyboard, gamepad, touch);
        SceneManager.Update(new UpdateArguments { Delta = delta });
    }

    /// <param name="delta">Seconds since the last frame.</param>
    /// <param name="afterPass">Runs after the frame pass and before presentation, when pixel readback reads the frame.</param>
    public void Render(double delta, Action? afterPass = null)
    {
        var commands = Device.BeginFrame();
        SceneManager.RenderOffscreen(new RenderArguments { Commands = commands, Delta = delta });
        // A minimized window has no size to make a stand-in for, and its passes draw nothing.
        var size = FramebufferSize;
        var hdr = Device.Capabilities.HdrOutput && size is { X: > 0, Y: > 0 }
            ? _hdrWindow ??= new HdrWindow(AssetProvider.ShaderPool.GetOrLoad("Assets/Shaders/HdrWindow"))
            : null;
        commands.BeginPass(new PassDescription(hdr?.Target(size), Vector4.Zero));
        SceneManager.Render(new RenderArguments { Commands = commands, Delta = delta });
        commands.EndPass();
        afterPass?.Invoke();
        hdr?.Present(commands);
        Device.EndFrame();
    }

    /// <summary>Releases the device. Shut the scenes down first.</summary>
    public void Dispose()
    {
        _hdrWindow?.Dispose();
        device.Dispose();
    }
}
