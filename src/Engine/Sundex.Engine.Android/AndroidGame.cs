using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Android.Content;
using Android.Runtime;
using Android.Views;
using Android.Views.InputMethods;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Common.Input;
using Serilog;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer;
using Sundex.Reactive;
using KeyModifiers = OpenTK.Windowing.GraphicsLibraryFramework.KeyModifiers;
using Environment = System.Environment;
using Keys = OpenTK.Windowing.GraphicsLibraryFramework.Keys;

namespace Sundex.Engine.Android;

/// <summary>
///     Runs a <see cref="GameRuntime" /> on a thread of its own and hands it what the activity's thread gets: the surface,
///     touches, keys and gamepads.
/// </summary>
internal sealed partial class AndroidGame : IGameHost
{
    private readonly SundexActivity _activity;
    private readonly ILogger _logger;
    private readonly Assembly[] _assemblies;
    private readonly Action<GameRuntime> _start;
    private readonly Thread _thread;
    private readonly float _density;
    private readonly AndroidVulkanWindow _window;
    private readonly GraphicsDrivers _drivers;
    private readonly TouchTracker _touch = new();

    /// <summary>What the activity's thread wants done before the next update.</summary>
    private readonly ConcurrentQueue<Action<GameRuntime>> _events = new();

    // Guarded by _state: what the activity's thread last said, and what the game's thread has taken over.
    private readonly object _state = new();
    private nint _wantedWindow, _usedWindow;
    private Vector2i _wantedSize;
    private bool _isActive, _isStopping, _wasActive;

    private KeySet _held, _pressed, _released;
    private uint _gamepadButtons, _previousGamepadButtons;
    private Vector2 _leftStick, _rightStick;
    private float _leftTrigger, _rightTrigger;
    private bool _hasGamepad;

    /// <summary>The first scene builds in the first frame, and the next ones have it on the screen.</summary>
    private const int LoadingFrames = 4;

    private int _frame, _loggedFrames;
    private double _loggedTime, _worstFrame;

    private GameRuntime? _runtime;
    private VkGraphicsDevice? _device;

    public AndroidGame(SundexActivity activity, ILogger logger, Assembly[] assemblies, Action<GameRuntime> start)
    {
        (_activity, _logger, _assemblies, _start) = (activity, logger, assemblies, start);
        _density = Math.Max(activity.Resources!.DisplayMetrics!.Density, 1f);
        _drivers = new GraphicsDrivers(activity);
        _window = new AndroidVulkanWindow(this) { OpenVulkan = () => _drivers.Open(logger) };
        View = new GameView(activity, this);
        _thread = new Thread(Run, 16 * 1024 * 1024) { Name = "Game" };
        _thread.Start();
    }

    public GameView View { get; }

    // IGameHost, on the game's thread.
    public Vector2i ClientSize => new((int)(_window.FramebufferSize.X / _density), (int)(_window.FramebufferSize.Y / _density));
    public Vector2i FramebufferSize => _window.FramebufferSize;
    public bool IsCursorInWindow => true;
    public bool CursorCaptured { get; set; }
    public VSyncMode VSync { get; set; } = SundexEnvironment.VSync == "off" ? VSyncMode.Off : VSyncMode.On;

    public int FrameRateLimit
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            _activity.RunOnUiThread(() =>
            {
                _activity.HoldDisplayMode(value);
                View.HoldFrameRate(value);
            });
        }
    }

    public IReadOnlyList<string> GraphicsDrivers => _drivers.Names;

    public string GraphicsDriver
    {
        get => _drivers.Picked;
        set => _drivers.Picked = value;
    }

    public string Title { get; set; } = "";
    public MouseCursor Cursor { get; set; } = MouseCursor.Default;
    public bool HasTouchScreen => true;
    public Vector4 SafeArea { get; private set; }

    public string ClipboardString
    {
        get => Clipboard?.PrimaryClip is { ItemCount: > 0 } clip ? clip.GetItemAt(0)?.CoerceToText(_activity) ?? "" : "";
        set
        {
            if (Clipboard is { } clipboard) clipboard.PrimaryClip = ClipData.NewPlainText("", value);
        }
    }

    private ClipboardManager? Clipboard => field ??= (ClipboardManager?)_activity.GetSystemService(Context.ClipboardService);

    public void Close() => _activity.RunOnUiThread(_activity.FinishAndRemoveTask);

    public void ShowKeyboard(bool show) => _activity.RunOnUiThread(() =>
    {
        if (_activity.GetSystemService(Context.InputMethodService) is not InputMethodManager keyboard) return;
        View.TakesText = show;
        keyboard.RestartInput(View);
        if (show)
        {
            View.RequestFocus();
            keyboard.ShowSoftInput(View, ShowFlags.Implicit);
        }
        else keyboard.HideSoftInputFromWindow(View.WindowToken, HideSoftInputFlags.None);
    });

    /// <summary>Whether the app has the screen. The game rests while it doesn't.</summary>
    public void SetActive(bool isActive)
    {
        lock (_state)
        {
            _isActive = isActive;
            Monitor.PulseAll(_state);
        }
        if (!isActive) _touch.CancelAll();
    }

    /// <summary>Gives the game a surface or takes it away, and waits until the game has let go of the last one.</summary>
    public void SetSurface(Surface? surface, int width, int height)
    {
        lock (_state)
        {
            var window = surface is { IsValid: true } ? ANativeWindow_fromSurface(JNIEnv.Handle, surface.Handle) : 0;
            // The same window again, in another size: one reference is enough.
            if (window != 0 && window == _wantedWindow) ANativeWindow_release(window);
            var last = _wantedWindow;
            (_wantedWindow, _wantedSize) = (window, new Vector2i(width, height));
            Monitor.PulseAll(_state);
            if (last == 0 || last == window) return;
            while (_usedWindow == last && !_isStopping) Monitor.Wait(_state);
            ANativeWindow_release(last);
        }
    }

    public void SetSafeArea(int left, int top, int right, int bottom) =>
        _events.Enqueue(runtime =>
        {
            var area = new Vector4(left, top, right, bottom) / _density;
            if (area == SafeArea) return;
            SafeArea = area;
            runtime.Resize(FramebufferSize);
        });

    public void Stop()
    {
        lock (_state)
        {
            _isStopping = true;
            Monitor.PulseAll(_state);
        }
        _thread.Join(TimeSpan.FromSeconds(3));
    }

    public bool OnTouch(MotionEvent e)
    {
        var index = e.ActionIndex;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down or MotionEventActions.PointerDown:
                _touch.Down(e.GetPointerId(index), Position(index));
                break;
            case MotionEventActions.Up or MotionEventActions.PointerUp:
                _touch.Move(e.GetPointerId(index), Position(index));
                _touch.Up(e.GetPointerId(index));
                break;
            case MotionEventActions.Move:
                for (var i = 0; i < e.PointerCount; i++) _touch.Move(e.GetPointerId(i), Position(i));
                break;
            case MotionEventActions.Cancel:
                _touch.CancelAll();
                break;
        }
        return true;

        Vector2 Position(int pointer) => new Vector2(e.GetX(pointer), e.GetY(pointer)) / _density;
    }

    public bool OnKey(KeyEvent e)
    {
        if (e.Action is not (KeyEventActions.Down or KeyEventActions.Up)) return false;
        // SundexActivity registers for it there.
        if (e.KeyCode == Keycode.Back && OperatingSystem.IsAndroidVersionAtLeast(33)) return false;
        var isDown = e.Action == KeyEventActions.Down;
        if (e.Source.HasFlag(InputSourceType.Gamepad) && AndroidKeys.ToGamepadButton(e.KeyCode) is { } button)
        {
            _events.Enqueue(_ =>
            {
                _hasGamepad = true;
                _gamepadButtons = isDown ? _gamepadButtons | 1u << button : _gamepadButtons & ~(1u << button);
            });
            return true;
        }

        var key = AndroidKeys.ToKey(e.KeyCode);
        if (key == Keys.Unknown) return false;
        // Android reuses the event once this returns.
        var (modifiers, scanCode, isRepeat, typed) = (Modifiers(e.MetaState), e.ScanCode, e.RepeatCount > 0, isDown ? e.UnicodeChar : 0);
        _events.Enqueue(runtime =>
        {
            if (!isDown)
            {
                _held.Remove(key);
                _released.Add(key);
                return;
            }
            _held.Add(key);
            if (!isRepeat) _pressed.Add(key);
            runtime.SceneManager.KeyDown(new KeyboardKeyEventArgs(key, scanCode, modifiers, isRepeat));
            if (typed >= ' ') runtime.SceneManager.TextInput(new TextInputEventArgs(typed));
        });
        return true;
    }

    public void OnText(string text) => _events.Enqueue(runtime =>
    {
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value == '\n') Tap(runtime, Keys.Enter);
            else runtime.SceneManager.TextInput(new TextInputEventArgs(rune.Value));
    });

    /// <summary>Back leaves menus as Escape does.</summary>
    public void OnBack() => _events.Enqueue(runtime => Tap(runtime, Keys.Escape));

    public void OnBackspace() => _events.Enqueue(runtime => Tap(runtime, Keys.Backspace));

    public bool OnMotion(MotionEvent e)
    {
        if (!e.Source.HasFlag(InputSourceType.Joystick) || e.ActionMasked != MotionEventActions.Move) return false;
        // Android's sticks have +1 at the bottom, the engine's at the top.
        var left = new Vector2(e.GetAxisValue(Axis.X), -e.GetAxisValue(Axis.Y));
        var right = new Vector2(e.GetAxisValue(Axis.Z), -e.GetAxisValue(Axis.Rz));
        var leftTrigger = Math.Max(e.GetAxisValue(Axis.Ltrigger), e.GetAxisValue(Axis.Brake));
        var rightTrigger = Math.Max(e.GetAxisValue(Axis.Rtrigger), e.GetAxisValue(Axis.Gas));
        var (hatX, hatY) = (e.GetAxisValue(Axis.HatX), e.GetAxisValue(Axis.HatY));
        _events.Enqueue(_ =>
        {
            _hasGamepad = true;
            (_leftStick, _rightStick, _leftTrigger, _rightTrigger) = (left, right, leftTrigger, rightTrigger);
            var pad = (hatY < -0.5f ? 1u << 11 : 0) | (hatX > 0.5f ? 1u << 12 : 0) | (hatY > 0.5f ? 1u << 13 : 0) | (hatX < -0.5f ? 1u << 14 : 0);
            _gamepadButtons = _gamepadButtons & ~(0xFu << 11) | pad;
        });
        return true;
    }

    private void Tap(GameRuntime runtime, Keys key)
    {
        _pressed.Add(key);
        _released.Add(key);
        runtime.SceneManager.KeyDown(new KeyboardKeyEventArgs(key, 0, 0, false));
    }

    private static KeyModifiers Modifiers(MetaKeyStates state)
    {
        KeyModifiers modifiers = 0;
        if (state.HasFlag(MetaKeyStates.ShiftOn)) modifiers |= KeyModifiers.Shift;
        if (state.HasFlag(MetaKeyStates.CtrlOn)) modifiers |= KeyModifiers.Control;
        if (state.HasFlag(MetaKeyStates.AltOn)) modifiers |= KeyModifiers.Alt;
        if (state.HasFlag(MetaKeyStates.MetaOn)) modifiers |= KeyModifiers.Super;
        return modifiers;
    }

    private void Run()
    {
        try
        {
            var clock = Stopwatch.StartNew();
            var last = clock.Elapsed;
            var due = TimeSpan.Zero;
            while (TakeState())
            {
                if (FrameRateLimit > 0)
                {
                    // Behind the display's own waits, a late frame doesn't make the next ones hurry.
                    due = due + TimeSpan.FromSeconds(1.0 / FrameRateLimit) is var next && next > clock.Elapsed ? next : clock.Elapsed;
                    if (due > clock.Elapsed) Thread.Sleep(due - clock.Elapsed);
                }
                var now = clock.Elapsed;
                var delta = (now - last).TotalSeconds;
                last = now;
                LogFrame(delta);
                // The time in the background is no time in the game.
                if (delta > 1) delta = 1 / 60d;
                DrawFrame(_runtime!, SundexEnvironment.FixedDelta ?? delta);
                if (++_frame != LoadingFrames) continue;
                // What loading left behind is several times what the game keeps.
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
                _device!.SavePipelines();
                _drivers.Works();
                _activity.RunOnUiThread(_activity.HideLoading);
            }
            _runtime?.SceneManager.Shutdown();
            _runtime?.Dispose();
        }
        catch (Exception exception)
        {
            _logger.Fatal(exception, "[Unhandled Exception]");
            _activity.RunOnUiThread(() => _activity.ShowError(exception));
        }
        finally
        {
            lock (_state)
            {
                _isStopping = true;
                _usedWindow = 0;
                Monitor.PulseAll(_state);
            }
        }
    }

    // Takes over the surface that the activity's thread wants, and waits while there's nothing to draw for. False ends the game.
    private bool TakeState()
    {
        while (true)
        {
            nint window;
            Vector2i size;
            bool isActive;
            lock (_state)
            {
                if (_isStopping) return false;
                (window, size, isActive) = (_wantedWindow, _wantedSize, _isActive);
                if (window == _usedWindow && size == _window.FramebufferSize && isActive == _wasActive && (!isActive || window == 0))
                {
                    Monitor.Wait(_state);
                    continue;
                }
                // The activity's thread frees a window that isn't in use, so it's in use from here on. The last one goes first.
                if (_usedWindow != 0 && window != _usedWindow) window = 0;
                else _usedWindow = window;
            }

            if (_runtime is not null && isActive != _wasActive) _runtime.SceneManager.Suspended(!isActive);
            _wasActive = isActive;
            if (window != _window.NativeWindow || size != _window.FramebufferSize)
            {
                UseSurface(window, size);
                lock (_state)
                {
                    _usedWindow = window;
                    Monitor.PulseAll(_state);
                }
                if (window == 0) continue;
            }
            if (isActive && window != 0) return true;
        }
    }

    private void UseSurface(nint window, Vector2i size)
    {
        _window.SetNativeWindow(window, size);
        if (_runtime is null)
        {
            if (window != 0) CreateRuntime();
            return;
        }
        if (window == 0)
        {
            _device!.ReleaseSurface();
            _device.SavePipelines();
            return;
        }
        _device!.RestoreSurface();
        _runtime.Resize(size);
    }

    private void CreateRuntime()
    {
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        if (!backend.Probe(_window, out var reason)) throw new PlatformNotSupportedException(reason);
        _device = backend.CreateDevice(_window, _logger);
        _runtime = new GameRuntime(_logger, _assemblies, _device, this);
        _logger.Information("Surface {Size}, density {Density}, {Runtime} on {OS} ({Architecture}), {Memory} MB of memory", FramebufferSize, _density,
            RuntimeInformation.FrameworkDescription, RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20);
        foreach (var (name, value) in SundexEnvironment.Set) _logger.Information("{Variable}={Value}", name, value);
        foreach (var warning in SundexEnvironment.Warnings) _logger.Warning("{Warning}", warning);
        _runtime.Initialize();
        _start(_runtime);
    }

    // One line every five seconds with SUNDEX_LOG_LEVEL=debug.
    private void LogFrame(double delta)
    {
        _loggedFrames++;
        _loggedTime += delta;
        _worstFrame = Math.Max(_worstFrame, delta);
        if (_loggedTime < 5) return;
        var memory = GC.GetGCMemoryInfo();
        _logger.Debug("{FPS:F0} FPS, worst frame {Worst:F0} ms, {Managed} MB managed of {Committed} MB, {Resident} MB resident, {Collections} full collections",
            _loggedFrames / _loggedTime, _worstFrame * 1000, GC.GetTotalMemory(false) >> 20, memory.TotalCommittedBytes >> 20,
            Environment.WorkingSet >> 20, GC.CollectionCount(2));
        (_loggedFrames, _loggedTime, _worstFrame) = (0, 0, 0);
    }

    private void DrawFrame(GameRuntime runtime, double delta)
    {
        (_pressed, _released) = (default, default);
        while (_events.TryDequeue(out var action)) action(runtime);

        var touch = _touch.Next();
        var gamepad = new GamepadInput(new GamepadSlot(_hasGamepad, _gamepadButtons, _previousGamepadButtons, _leftStick, _rightStick,
            _leftTrigger, _rightTrigger), default, default, default);
        _previousGamepadButtons = _gamepadButtons;
        runtime.Update(delta, _touch.Pointer, new KeyboardInput(_held, _pressed, _released), gamepad, touch);
        runtime.Render(delta);
    }

    [LibraryImport("android")]
    private static partial nint ANativeWindow_fromSurface(nint environment, nint surface);

    [LibraryImport("android")]
    private static partial void ANativeWindow_release(nint window);
}
