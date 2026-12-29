using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;
using Serilog.Extensions.Logging;
using SixLabors.ImageSharp;
using Image = SixLabors.ImageSharp.Image;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer;
using Sundex.Reactive;
using Rgba32 = SixLabors.ImageSharp.PixelFormats.Rgba32;
using MILogger = Microsoft.Extensions.Logging.ILogger;
using WakeTimer = System.Threading.Timer;

namespace Sundex.Engine;

/// <summary>The desktop window: a GLFW window that hosts a <see cref="GameRuntime" />.</summary>
public class Game : GameWindow, IGameHost
{
    private readonly string _id;
    private readonly IGraphicsDevice _device;
    private readonly Action _afterRenderPass;
    private readonly Action _wake;

    private static readonly (MouseButton Button, string Name)[] TracedButtons =
        [(MouseButton.Left, "left"), (MouseButton.Middle, "middle"), (MouseButton.Right, "right")];

    // Distinct: MouseButton has aliases (Left is Button1).
    private static readonly MouseButton[] PointerButtons = [.. Enum.GetValues<MouseButton>().Distinct()];

    // Distinct: Keys has aliases, which would log one press twice.
    private static readonly Keys[] TracedKeys =
        [.. Enum.GetValues<Keys>().Where(key => key != Keys.Unknown).Distinct()];

    /// <summary>The input trace's logger and the pointer position it last wrote; see <see cref="LogInput" />.</summary>
    private readonly MILogger _inputLogger;

    private Vector2 _loggedPointer = new(float.NaN);

    /// <summary>Text events since the last drawn frame, held for <see cref="LogInput" />.</summary>
    private readonly List<string> _pendingText = [];

    private WindowState _preFullscreenState = WindowState.Normal;

    private readonly SourceWatcher? _sourceWatcher;
    private bool _runtimeDisposed;
    private VSyncMode _vsync;

    /// <summary>Frames rendered so far; the first is 1.</summary>
    private int _frame;

    /// <summary>Where <see cref="SundexEnvironment.GpuTimings" /> rows go, and each pass's samples for the summary.</summary>
    private StreamWriter? _gpuTimings;

    private readonly Dictionary<string, List<double>> _passSamples = [];
    private KeySet _previousKeys;
    private readonly uint[] _previousGamepadButtons = new uint[GamepadInput.MaxGamepads];

    private const int QuietFramesBeforeSleep = 3;
    private int _quietFrames;
    private bool _skipRender;
    private int _waiting;
    private bool _eventActivity;
    private Vector2 _lastPointer = new(float.NaN);
    private WakeTimer? _wakeTimer;

    /// <summary>
    ///     Opens the window with the first of <paramref name="backends" /> this machine runs, or the one
    ///     <see cref="SundexEnvironment.RenderBackend" /> names.
    /// </summary>
    public Game(ILogger serilogLogger, Assembly[] assemblies, GameWindowSettings gameSettings,
        NativeWindowSettings nativeWindowSettings, string id, IReadOnlyList<GraphicsBackend> backends) :
        this(serilogLogger, assemblies, gameSettings, nativeWindowSettings, id,
            GraphicsBackend.Select(backends, SundexEnvironment.RenderBackend,
                serilogLogger.ForContext("SourceContext", "Setup")))
    {
    }

    private Game(ILogger serilogLogger, Assembly[] assemblies, GameWindowSettings gameSettings,
        NativeWindowSettings nativeWindowSettings, string id, GraphicsBackend backend) :
        base(gameSettings, Configure(backend, nativeWindowSettings))
    {
        _id = id;
        _vsync = nativeWindowSettings.Vsync;

        Logger = serilogLogger.ForContext<Game>();
        _device = backend.CreateDevice(this, Logger);
        _inputLogger = new SerilogLoggerFactory(serilogLogger).CreateLogger("Input");

        Runtime = new GameRuntime(Logger, assemblies, _device, this);
        _afterRenderPass = AfterRenderPass;
        _wake = Wake;

        if (!SundexDevelopment.Enabled) return;
        // The IDE callback and file watcher run on their own threads. Rebuilding the UI
        // touches GL objects, so reloads land on the render thread's frame queue.
        HotReload.Requested = scope => Runtime.Enqueue(runtime =>
        {
            if (scope == ReloadScope.Shaders) runtime.AssetProvider.ShaderPool.Reload();
            else runtime.SceneManager.Reload(scope);
        });
        _sourceWatcher = new SourceWatcher(Logger, Runtime.AssetProvider.SourceRoots);
    }

    public ILogger Logger { get; }

    /// <summary>What runs the scenes in this window.</summary>
    public GameRuntime Runtime { get; }

    /// <summary>
    ///     Title and text shown when the fullscreen shortcut is pressed on Wayland - see
    ///     <see cref="GameRuntime.OnWindowActionUnavailable" />. Says what to do, not why: the GLFW
    ///     reason goes to the log.
    /// </summary>
    public const string WaylandFullscreenTitle = "Fullscreen is up to your desktop";

    /// <inheritdoc cref="WaylandFullscreenTitle" />
    public const string WaylandFullscreenMessage =
        "On Wayland, apps can't switch themselves to fullscreen.\n" +
        "Use your window manager's shortcut instead, often Super+F or F11.";

    /// <inheritdoc cref="IGameHost.VSync" />
    public new VSyncMode VSync
    {
        get => Context is not null ? base.VSync : _vsync;
        set
        {
            _vsync = value;
            if (Context is not null) base.VSync = value;
        }
    }

    /// <inheritdoc />
    public int FrameRateLimit
    {
        get => (int)UpdateFrequency;
        set => UpdateFrequency = value;
    }

    /// <inheritdoc />
    public bool IsCursorInWindow { get; private set; }

    /// <inheritdoc />
    public bool CursorCaptured { get; set; }

    /// <summary>What the context supports; filled in once it exists, before any scene initializes.</summary>
    public IGraphicsDevice Device => _device;

    /// <summary>
    ///     Skips drawing and waits on window events when nothing is moving or waiting to run. Opt-in:
    ///     games that redraw every frame leave it off; UI apps turn it on and wire <see cref="Busy" />.
    /// </summary>
    public bool RenderOnDemand { get; set; }

    /// <summary>Returns true while the scene still needs frames (e.g. a <c>UIContext.IsBusy</c> check).</summary>
    public Func<bool>? Busy { get; set; }

    /// <summary>Wakes an event-driven wait from any thread. Safe to call when already awake.</summary>
    public void Wake()
    {
        if (Interlocked.Exchange(ref _waiting, 0) == 1) GLFW.PostEmptyEvent();
    }

    /// <inheritdoc cref="GameRuntime.TryGetScreenScale" />
    public bool TryGetScreenScale(out float horizontalScale, out float verticalScale) =>
        Runtime.TryGetScreenScale(out horizontalScale, out verticalScale);

    private static NativeWindowSettings Configure(GraphicsBackend backend, NativeWindowSettings settings)
    {
        backend.ConfigureWindow(settings);
        if (SundexEnvironment.Resolution is { } size) settings.ClientSize = (size.Width, size.Height);
        if (SundexEnvironment.Maximize is { } maximize)
            settings.WindowState = maximize ? WindowState.Maximized : WindowState.Normal;
        settings.Vsync = SundexEnvironment.VSync switch
        {
            "on" => VSyncMode.On,
            "off" => VSyncMode.Off,
            "adaptive" => VSyncMode.Adaptive,
            _ => settings.Vsync
        };
        return settings;
    }

    protected override void OnLoad()
    {
        base.OnLoad();
        LogSetup();

        if (SundexEnvironment.GpuTimings is { } timings)
        {
            CreateParentDirectory(timings);
            _gpuTimings = new StreamWriter(timings);
            _gpuTimings.WriteLine("frame,pass,gpu_ms");
        }

        // Enter/leave only report changes, so the state at startup has to be asked for.
        unsafe
        {
            IsCursorInWindow = GLFW.GetWindowAttrib(WindowPtr, WindowAttributeGetBool.Hovered);
        }

        RenderMarker.Debug("Game Window Initialized");
        Frame.Wake = _wake;
        _wakeTimer = new WakeTimer(_ => Wake(), null, Timeout.Infinite, Timeout.Infinite);
        Runtime.Initialize();

        AppDomain.CurrentDomain.UnhandledException +=
            (_, args) =>
            {
                Logger.Fatal(args.ExceptionObject as Exception,
                    "[Unhandled Exception]: ({GameName}, {Id}) ", nameof(Game), _id);
            };

        RenderMarker.Debug("Finished OnLoad() Procedure");
    }

    /// <summary>
    ///     Writes the user's setup to the log once the window is up: every display with its
    ///     resolution, refresh rate and scale, the window's own size and pixel scale, the OS,
    ///     runtime and culture. The graphics device logs its driver when it is created. Enough to
    ///     tell a layout or scaling fault in a bug report's log from a setup that is only unusual.
    /// </summary>
    private void LogSetup()
    {
        var logger = Logger.ForContext("SourceContext", "Setup");
        var monitors = Monitors.GetMonitors();

        foreach (var monitor in monitors)
        {
            var mode = monitor.CurrentVideoMode;
            logger.Information("Display {Name}: {Width}x{Height} @ {RefreshRate} Hz, scale {ScaleX}x{ScaleY}",
                monitor.Name, mode.Width, mode.Height, mode.RefreshRate, monitor.HorizontalScale,
                monitor.VerticalScale);
        }

        // CurrentMonitor goes by window position, which Wayland doesn't report: GLFW raises
        // FeatureUnavailable and OpenTK's default error callback throws, so it is never asked there.
        var platform = GLFW.GetPlatform();
        var display = platform == Platform.Wayland ? "an unknown display" : CurrentMonitor.Name;
        TryGetScreenScale(out var scaleX, out var scaleY);
        logger.Information(
            "Window on {Display}: {ClientWidth}x{ClientHeight}, framebuffer {FramebufferWidth}x{FramebufferHeight} " +
            "(scale {ScaleX}x{ScaleY}), {WindowState}, {Platform}",
            display, ClientSize.X, ClientSize.Y, FramebufferSize.X, FramebufferSize.Y,
            scaleX, scaleY, WindowState, platform);

        logger.Information("OS: {OS} ({OSArchitecture}), {Runtime} ({ProcessArchitecture}), culture {Culture}",
            RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture,
            RuntimeInformation.FrameworkDescription, RuntimeInformation.ProcessArchitecture,
            CultureInfo.CurrentCulture.Name);

        foreach (var (name, value) in SundexEnvironment.Set) logger.Information("{Variable}={Value}", name, value);
        foreach (var warning in SundexEnvironment.Warnings) logger.Warning("{Warning}", warning);
    }

    protected override void OnFramebufferResize(FramebufferResizeEventArgs e)
    {
        base.OnFramebufferResize(e);
        _eventActivity = true;
        Runtime.Resize((e.Width, e.Height));
    }

    protected override void OnRenderFrame(FrameEventArgs args)
    {
        if (_skipRender) return;
        _frame++;
        Runtime.Render(SundexEnvironment.FixedDelta ?? args.Time, _afterRenderPass);
        if (SundexDevelopment.Enabled) LogInput();
        if (_gpuTimings is not null) RecordGpuTimings();
        if (_frame == (SundexEnvironment.ExitAfter ?? SundexEnvironment.Capture?.Frame)) Close();
    }

    private void AfterRenderPass()
    {
        if (SundexEnvironment.Capture is { } capture && capture.Frame == _frame) SaveCapture(capture.Path);
        OnAfterRenderPass();
    }

    /// <summary>Runs after the frame pass and before presentation, when pixel readback reads the frame.</summary>
    protected virtual void OnAfterRenderPass()
    {
    }

    /// <summary>Writes the frame to a PNG. A failure is logged and fails the process's exit code.</summary>
    private void SaveCapture(string path)
    {
        try
        {
            var (width, height) = FramebufferSize;
            var pixels = new byte[width * height * 4];
            _device.ReadPixels(new Box2i(0, 0, width, height), pixels);
            // The frame pass clears to transparent black, which image viewers show as a hole.
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            CreateParentDirectory(path);
            using var image = Image.LoadPixelData<Rgba32>(pixels, width, height);
            image.SaveAsPng(path);
            Logger.Information("[Capture] Frame {Frame} saved to {Path}", _frame, path);
        }
        catch (Exception e)
        {
            Logger.Error(e, "[Capture] Frame {Frame} could not be saved to {Path}", _frame, path);
            Environment.ExitCode = 1;
        }
    }

    private void RecordGpuTimings()
    {
        var timings = _device.LastPassTimings;
        if (timings.Count == 0) return;
        foreach (var (pass, milliseconds) in timings) Record(pass, milliseconds);
        Record("Frame", _device.LastFrameGpuMs);

        void Record(string pass, double milliseconds)
        {
            _gpuTimings!.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{_frame},{pass},{milliseconds:F4}"));
            (CollectionsMarshal.GetValueRefOrAddDefault(_passSamples, pass, out _) ??= []).Add(milliseconds);
        }
    }

    private void CloseGpuTimings()
    {
        if (_gpuTimings is null) return;
        foreach (var (pass, samples) in _passSamples)
            Logger.Information("[GPU] {Pass}: p50 {P50:F3} ms, p95 {P95:F3} ms, p99 {P99:F3} ms over {Count} frames",
                pass, GpuTimer.Percentile(samples, 50), GpuTimer.Percentile(samples, 95),
                GpuTimer.Percentile(samples, 99), samples.Count);
        _gpuTimings.Dispose();
        _gpuTimings = null;
    }

    private static void CreateParentDirectory(string path) =>
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

    protected override void OnUpdateFrame(FrameEventArgs args)
    {
        base.OnUpdateFrame(args);
        var woke = IsEventDriven;
        if (woke)
        {
            IsEventDriven = false;
            Interlocked.Exchange(ref _waiting, 0);
            _wakeTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        // A window without a GL context has nothing to bind.
        Context?.MakeCurrent();

        CursorState = CursorCaptured ? CursorState.Grabbed : CursorState.Normal;
        var pointer = ReadPointer();
        var keyboard = ReadKeyboard();
        var touch = _touch is null ? default : ReadTouch(ref pointer);
        Runtime.Update(SundexEnvironment.FixedDelta ?? args.Time, pointer, keyboard, ReadGamepads(), touch);

        if (QuitShortcut && KeyboardState.IsKeyDown(Keys.LeftControl) && KeyboardState.IsKeyDown(Keys.Q))
            Close();

        UpdateDemandState(woke, pointer, keyboard);
    }

    private void UpdateDemandState(bool woke, PointerInput pointer, KeyboardInput keyboard)
    {
        var eventActivity = _eventActivity;
        _eventActivity = false;
        var pointerActive = pointer.Position != _lastPointer || pointer.Delta != Vector2.Zero ||
                            pointer.ScrollDelta != Vector2.Zero || pointer.HasButtonActivity;
        _lastPointer = pointer.Position;

        if (!RenderOnDemand || SundexEnvironment.ExitAfter is not null || SundexEnvironment.Capture is not null)
        {
            _quietFrames = 0;
            _skipRender = false;
            return;
        }

        var keyboardActive = !keyboard.Held.IsEmpty || !keyboard.Pressed.IsEmpty || !keyboard.Released.IsEmpty;
        var active = woke || eventActivity || pointerActive || keyboardActive ||
                     Frame.LastPumpActive || Frame.TickerCount > 0 || Frame.PostedCount > 0 ||
                     Rx.PendingCount > 0 || Runtime.LastUpdateDequeued || Runtime.HasEnqueued ||
                     Busy?.Invoke() == true;

        if (active)
        {
            _quietFrames = 0;
            _skipRender = false;
            return;
        }

        _quietFrames++;
        if (_quietFrames < QuietFramesBeforeSleep)
        {
            _skipRender = false;
            return;
        }

        // Publish waiting before re-checking async queues so a post from another thread either sees
        // _waiting == 1 and posts an empty GLFW event, or lands before our check below.
        Interlocked.Exchange(ref _waiting, 1);
        if (Frame.PostedCount > 0 || Runtime.HasEnqueued || Busy?.Invoke() == true)
        {
            Interlocked.Exchange(ref _waiting, 0);
            _quietFrames = 0;
            _skipRender = false;
            return;
        }

        var nextDue = Frame.NextDue;
        if (!double.IsPositiveInfinity(nextDue))
        {
            var delayMs = nextDue - Frame.Now;
            if (delayMs <= 0)
            {
                Interlocked.Exchange(ref _waiting, 0);
                _quietFrames = 0;
                _skipRender = false;
                return;
            }

            _wakeTimer?.Change(Math.Clamp((int)Math.Ceiling(delayMs), 1, int.MaxValue - 1), Timeout.Infinite);
        }

        _skipRender = true;
        IsEventDriven = true;
    }

    private PointerInput ReadPointer()
    {
        var mouse = MouseState;
        uint buttons = 0, previous = 0;
        foreach (var button in PointerButtons)
        {
            if (mouse.IsButtonDown(button)) buttons |= PointerInput.Bit(button);
            if (mouse.WasButtonDown(button)) previous |= PointerInput.Bit(button);
        }

        return new PointerInput(mouse.Position, mouse.Delta, mouse.ScrollDelta, buttons, previous);
    }

    private readonly TouchTracker? _touch = SundexEnvironment.Touch == true ? new TouchTracker() : null;

    bool IGameHost.HasTouchScreen => _touch is not null;

    /// <summary>The left button as a finger, for SUNDEX_TOUCH.</summary>
    private TouchInput ReadTouch(ref PointerInput pointer)
    {
        if (pointer.IsButtonPressed(MouseButton.Left)) _touch!.Down(0, pointer.Position);
        _touch!.Move(0, pointer.Position);
        if (pointer.IsButtonReleased(MouseButton.Left)) _touch.Up(0);
        var touch = _touch.Next();
        pointer = _touch.Pointer;
        return touch;
    }

    private KeyboardInput ReadKeyboard()
    {
        var keyboard = KeyboardState;
        KeySet held = default, pressed = default, released = default;
        if (!keyboard.IsAnyKeyDown && _previousKeys.IsEmpty)
            return new KeyboardInput(held, pressed, released);

        foreach (var key in TracedKeys)
        {
            var isDown = keyboard.IsKeyDown(key);
            var wasDown = _previousKeys.Contains(key);
            if (isDown)
            {
                held.Add(key);
                if (!wasDown || !keyboard.WasKeyDown(key)) pressed.Add(key);
            }
            else if (wasDown || keyboard.IsKeyReleased(key))
            {
                released.Add(key);
            }
        }

        _previousKeys = held;
        return new KeyboardInput(held, pressed, released);
    }

    private unsafe GamepadInput ReadGamepads()
    {
        GamepadSlot pad0 = default, pad1 = default, pad2 = default, pad3 = default;
        for (var i = 0; i < GamepadInput.MaxGamepads; i++)
        {
            var slot = PollGamepadSlot(i);
            switch (i)
            {
                case 0: pad0 = slot; break;
                case 1: pad1 = slot; break;
                case 2: pad2 = slot; break;
                case 3: pad3 = slot; break;
            }
        }

        return new GamepadInput(pad0, pad1, pad2, pad3);
    }

    private unsafe GamepadSlot PollGamepadSlot(int index)
    {
        if (!GLFW.JoystickPresent(index) || !GLFW.GetGamepadState(index, out var state))
        {
            _previousGamepadButtons[index] = 0;
            return default;
        }

        uint buttons = 0;
        for (var b = 0; b < 15; b++)
        {
            if (state.Buttons[b] != 0)
                buttons |= 1u << b;
        }

        var previous = _previousGamepadButtons[index];
        _previousGamepadButtons[index] = buttons;

        // GLFW stick Y is +1 downward; invert to +1 upward so it matches 2D composite input.
        var leftStick = new Vector2(state.Axes[0], -state.Axes[1]);
        var rightStick = new Vector2(state.Axes[2], -state.Axes[3]);
        var leftTrigger = Math.Clamp((state.Axes[4] + 1f) * 0.5f, 0f, 1f);
        var rightTrigger = Math.Clamp((state.Axes[5] + 1f) * 0.5f, 0f, 1f);

        return new GamepadSlot(true, buttons, previous, leftStick, rightStick, leftTrigger, rightTrigger);
    }

    protected override void OnMouseEnter()
    {
        base.OnMouseEnter();
        _eventActivity = true;
        IsCursorInWindow = true;
    }

    protected override void OnMouseLeave()
    {
        base.OnMouseLeave();
        _eventActivity = true;
        IsCursorInWindow = false;
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        _eventActivity = true;
        Runtime.SceneManager.TextInput(e);
        LogTextInput(e);
    }

    /// <summary>
    ///     Writes the frame's input once the frame that handled it is on screen: pointer moves,
    ///     button and key presses and releases, scroll, and the text typed since the last frame.
    ///     Debug builds only, since a moving mouse writes a line a frame. A line means the polled
    ///     MouseState/KeyboardState saw the input and its result has been drawn - what a headless
    ///     driver needs before letting go of a button or taking a screenshot (viz.sh in the
    ///     visualizer-headless skill). Runs after SwapBuffers: OpenTK 5 renders once per update,
    ///     so the edges read here are the ones that update handled.
    /// </summary>
    private void LogInput()
    {
        foreach (var text in _pendingText) _inputLogger.TextEntered(text);
        _pendingText.Clear();

        var mouse = MouseState;
        var (x, y) = ((int)mouse.X, (int)mouse.Y);
        if (mouse.Position != _loggedPointer)
        {
            _loggedPointer = mouse.Position;
            _inputLogger.PointerMoved(x, y);
        }

        foreach (var (button, name) in TracedButtons)
        {
            if (mouse.IsButtonPressed(button)) _inputLogger.PointerPressed(name, x, y);
            if (mouse.IsButtonReleased(button)) _inputLogger.PointerReleased(name, x, y);
        }

        if (mouse.ScrollDelta != Vector2.Zero) _inputLogger.Scrolled(mouse.ScrollDelta.X, mouse.ScrollDelta.Y);

        foreach (var key in TracedKeys)
            if (KeyboardState.IsKeyPressed(key)) _inputLogger.KeyPressed(key);
            else if (KeyboardState.IsKeyReleased(key)) _inputLogger.KeyReleased(key);
    }

    /// <summary>Text arrives as events, not polled state, so it is held for the next drawn frame's <see cref="LogInput" />.</summary>
    private void LogTextInput(TextInputEventArgs args)
    {
        if (SundexDevelopment.Enabled) _pendingText.Add(args.AsString);
    }

    /// <summary>Whether Alt+Enter (Ctrl+Cmd+F on macOS) toggles fullscreen before the scene sees the key.</summary>
    public bool FullscreenShortcut { get; set; } = true;

    /// <summary>Whether Ctrl+Q closes the game before the scene sees it.</summary>
    public bool QuitShortcut { get; set; } = true;

    protected override void OnKeyDown(KeyboardKeyEventArgs e)
    {
        base.OnKeyDown(e);
        _eventActivity = true;

        if (FullscreenShortcut && !e.IsRepeat && IsFullscreenShortcut(e))
        {
            ToggleFullscreen();
            return;
        }

        Runtime.SceneManager.KeyDown(e);
    }

    protected override void OnKeyUp(KeyboardKeyEventArgs e)
    {
        base.OnKeyUp(e);
        _eventActivity = true;
    }

    protected override void OnFocusedChanged(FocusedChangedEventArgs e)
    {
        base.OnFocusedChanged(e);
        _eventActivity = true;
    }

    protected override void OnRefresh()
    {
        base.OnRefresh();
        _eventActivity = true;
    }

    /// <summary>
    ///     Alt+Enter on Windows/Linux, Ctrl+Cmd+F on macOS - the platform-native
    ///     "toggle fullscreen" chord in both cases.
    /// </summary>
    private static bool IsFullscreenShortcut(KeyboardKeyEventArgs args)
    {
        if (OperatingSystem.IsMacOS())
            return args.Key == Keys.F &&
                   (args.Modifiers & (KeyModifiers.Super | KeyModifiers.Control)) ==
                   (KeyModifiers.Super | KeyModifiers.Control);

        return (args.Key is Keys.Enter or Keys.KeyPadEnter) && args.Modifiers.HasFlag(KeyModifiers.Alt);
    }

    private void ToggleFullscreen()
    {
        // GLFW's Wayland backend has no way to fullscreen a window on the application's
        // own initiative - the compositor owns window state there - so the assignment
        // below would silently do nothing. Say so instead of swallowing the key.
        if (GLFW.GetPlatform() == Platform.Wayland)
        {
            Logger.Information("[Fullscreen] Refused: GLFW leaves window state to the compositor on Wayland");
            Runtime.OnWindowActionUnavailable?.Invoke(WaylandFullscreenTitle, WaylandFullscreenMessage);
            return;
        }

        if (WindowState == WindowState.Fullscreen)
        {
            // Restore whatever the window was before, so leaving fullscreen doesn't
            // silently un-maximize a maximized window.
            WindowState = _preFullscreenState;
            return;
        }

        _preFullscreenState = WindowState;
        WindowState = WindowState.Fullscreen;
    }

    protected override void OnFileDrop(FileDropEventArgs e)
    {
        base.OnFileDrop(e);
        _eventActivity = true;
        if (e.FileNames.Length < 1) return;

        Runtime.SceneManager.FileDropped(e.FileNames);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Runtime.SceneManager.CloseRequested())
        {
            e.Cancel = true;
            return;
        }

        base.OnClosing(e);
        if (ReferenceEquals(Frame.Wake, _wake)) Frame.Wake = null;
        _wakeTimer?.Dispose();
        _wakeTimer = null;
        CloseGpuTimings();
        Runtime.SceneManager.Shutdown();
        if (_sourceWatcher == null) return;
        HotReload.Requested = null;
        _sourceWatcher.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_runtimeDisposed)
        {
            _runtimeDisposed = true;
            Context?.MakeCurrent();
            Runtime.Dispose();
        }

        base.Dispose(disposing);
    }
}