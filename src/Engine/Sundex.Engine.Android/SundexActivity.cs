using System.Reflection;
using System.Runtime.Versioning;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Systems;
using Android.Views;
using Android.Widget;
using Android.Window;
using Serilog;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Reactive;
using Activity = Android.App.Activity;
using AlertDialog = Android.App.AlertDialog;
using AndroidResource = Android.Resource;
using Color = Android.Graphics.Color;
using Environment = System.Environment;
using JavaObject = Java.Lang.Object;

namespace Sundex.Engine.Android;

/// <summary>
///     The one activity of a Sundex app: a full-screen surface that a <see cref="GameRuntime" /> draws to.
///     Derive from it, and give the derived class an <c>[Activity]</c> attribute with
///     <see cref="HandledChanges" />. Its settings start as a 3D game wants them.
/// </summary>
public abstract class SundexActivity : Activity
{
    /// <summary>The changes that would restart the activity, and the game with it, if it didn't declare them.</summary>
    protected const ConfigChanges HandledChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
                                                   ConfigChanges.ScreenLayout | ConfigChanges.Density | ConfigChanges.UiMode |
                                                   ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation |
                                                   ConfigChanges.FontScale | ConfigChanges.Locale | ConfigChanges.LayoutDirection;

    // What the emulator lacks: the game is known to run without them.
    private const string SaferFeatures =
        "push-descriptor,mesh-shader,task-shader,acceleration-structure,ray-query,opacity-micromap,shading-rate,async-compute,transfer-queue";

    private AndroidGame? _game;
    private CrashReport? _crashes;
    private View? _loading;
    private FrameLayout? _layout;
    private bool _isResumed;
    private Display.Mode? _firstMode;

    /// <summary>The app's name, for its log.</summary>
    protected abstract string Name { get; }

    /// <summary>The assemblies with the app's assets.</summary>
    protected abstract Assembly[] Assemblies { get; }

    /// <summary>Whether a start after a crash shows what is known about it before the app goes on.</summary>
    protected virtual bool ReportsCrashes => true;

    /// <summary>What the app needs of the graphics device.</summary>
    protected internal virtual DeviceRequirements Requirements => DeviceRequirements.Renderer3D;

    /// <summary>Whether the status and navigation bars stay, transparent, over the app. It draws under them either way.</summary>
    protected virtual bool ShowsSystemBars => false;

    /// <summary>Whether the screen stays on while the app is open.</summary>
    protected virtual bool KeepsScreenOn => true;

    /// <summary>
    ///     Whether the display runs at the mode the app started with. Otherwise Android picks one for the frames that it gets.
    /// </summary>
    protected virtual bool HoldsDisplayMode => true;

    /// <summary>What lies over the game until its first scene is on the screen. Without layout parameters it fills the screen.</summary>
    protected virtual View CreateLoadingView() => new ProgressBar(this)
    {
        LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center)
    };

    /// <summary>The first scene is on the screen. An override can take the loading view away in its own time.</summary>
    protected virtual void EndLoading(View loading) => loading.Visibility = ViewStates.Gone;

    /// <summary>Queues the first scene. It runs on the game's thread, once there is something to draw on.</summary>
    protected abstract void Start(GameRuntime runtime);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        RequestWindowFeature(WindowFeatures.NoTitle);
        // Mesa's driver for Adreno draws a pass in tiles, and does the vertex work of a pass again for them. The scenes here
        // have more of that than of anything else: sysmem. From Adreno 7xx on it also bins one pass while it draws another,
        // even without tiles. That deadlocks the firmware when the system interrupts the game to draw something over it: nocb.
        // On an Adreno 8xx parts of the picture sometimes turn into a mosaic, which looks like caches that weren't emptied in
        // time: flushall. Other drivers don't read this.
        Os.Setenv("TU_DEBUG", GraphicsDrivers.IsAdreno8() ? "nocb,sysmem,flushall" : "nocb,sysmem", overwrite: false);
        ReadVariables();
        PublishLaunchOptionsShortcut();
        Environment.CurrentDirectory = FilesDir!.AbsolutePath;
        if (KeepsScreenOn) Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            Window!.Attributes!.LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? LayoutInDisplayCutoutMode.Always
                : LayoutInDisplayCutoutMode.ShortEdges;
        }
        HoldDisplayMode(0);

        _layout = new FrameLayout(this);
        SetContentView(_layout);
        HideSystemBars();
        _crashes = new CrashReport(this);
        if (ReportsCrashes && _crashes.TakeLast() is { } report) ShowReport(report);
        else StartGame();
    }

    // Android otherwise changes the panel's refresh rate with the frame rate. When that varies, it does so several times
    // a second, and some panels go blank until they are reset.
    // A limited game gets the slowest one that shows each of its frames for as long as the next.
    internal void HoldDisplayMode(int frameRate)
    {
        if (!HoldsDisplayMode) return;
        var display = OperatingSystem.IsAndroidVersionAtLeast(30) ? Display : WindowManager!.DefaultDisplay;
        if (display?.GetMode() is not { } mode) return;
        _firstMode ??= mode;
        mode = frameRate == 0 ? _firstMode : (display.GetSupportedModes() ?? [])
            .Where(m => m.PhysicalWidth == mode.PhysicalWidth && m.PhysicalHeight == mode.PhysicalHeight)
            .Where(m => m.RefreshRate / frameRate is var frames && frames > 0.95f && MathF.Abs(frames - MathF.Round(frames)) < 0.05f)
            .MinBy(m => m.RefreshRate) ?? _firstMode;
        var attributes = Window!.Attributes!;
        attributes.PreferredDisplayModeId = mode.ModeId;
        Window.Attributes = attributes;
    }

    private void StartGame()
    {
        var logger = new LoggerConfiguration().MinimumLevelFromEnvironment().WriteTo.Sink(new LogcatSink(Name))
            .WriteTo.File(_crashes!.StartLog()).CreateLogger();
        _game = new AndroidGame(this, logger, Assemblies, Start);
        _layout!.AddView(_game.View);
        _layout.AddView(_loading = CreateLoadingView());
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(IOnBackInvokedDispatcher.PriorityDefault, new BackCallback(_game));
        _game.SetRunsInBackground(_runsInBackground);
        if (_isResumed) SetActive(true);
    }

    /// <summary>
    ///     Whether the game goes on while the app is off the screen: it updates without drawing. Android lets an app do so
    ///     for long only with a foreground service. Set it from any thread.
    /// </summary>
    public bool RunsInBackground
    {
        get => _runsInBackground;
        set
        {
            _runsInBackground = value;
            _game?.SetRunsInBackground(value);
        }
    }

    private volatile bool _runsInBackground;

    private void SetActive(bool isActive)
    {
        if (_game is null) return;
        _crashes!.MarkPlaying(isActive);
        _game.SetActive(isActive);
    }

    // A crash in native code, such as the graphics driver's, ends the app before it can say anything. The next start does.
    private void ShowReport(string report) => new AlertDialog.Builder(this).SetTitle($"{Name} crashed last time")!.SetMessage(report)!
        .SetCancelable(false)!
        .SetPositiveButton("Start", (_, _) => StartGame())!
        .SetNegativeButton("Start with fewer GPU features", (_, _) =>
        {
            Environment.SetEnvironmentVariable("SUNDEX_DISABLE_FEATURES", SaferFeatures);
            StartGame();
        })!
        .SetNeutralButton("Share", (_, _) =>
        {
            var send = new Intent(Intent.ActionSend).SetType("text/plain")!.PutExtra(Intent.ExtraText, report);
            StartActivity(Intent.CreateChooser(send, "Share the report"));
            ShowReport(report);
        })!.Show();

    // Newer versions of Android don't send the back gesture as a key.
    [SupportedOSPlatform("android33.0")]
    private sealed class BackCallback(AndroidGame game) : JavaObject, IOnBackInvokedCallback
    {
        public void OnBackInvoked() => game.OnBack();
    }

    /// <summary>Says why the game stopped, such as a graphics driver without a needed feature, and closes the app.</summary>
    internal void ShowError(Exception exception)
    {
        _loading?.Visibility = ViewStates.Gone;
        if (IsFinishing) return;
        new AlertDialog.Builder(this).SetTitle($"{Name} stopped")!.SetMessage(exception.Message)!.SetCancelable(false)!
            .SetPositiveButton("Close", (_, _) => FinishAndRemoveTask())!.Show();
    }

    internal void HideLoading()
    {
        if (_loading is { } loading) EndLoading(loading);
    }

    /// <summary>
    ///     Mounts the archives in a folder of the APK's assets as files in the same folder of the app's own, and returns
    ///     that folder. It needs the archives uncompressed, which Sundex.Engine.Android.props sees to.
    /// </summary>
    protected string MountArchives(string folder)
    {
        var target = Path.Combine(FilesDir!.AbsolutePath, folder);
        foreach (var name in Assets!.List(folder) ?? [])
        {
            using var file = Assets.OpenFd($"{folder}/{name}");
            SnxArchive.Mount(Path.Combine(target, name), PackageCodePath!, file.StartOffset);
        }
        return target;
    }

    // Lines of NAME=value in the file "environment" in the app's external folder, which adb can write and other apps can't.
    private void ReadVariables()
    {
        var file = LaunchOptionsActivity.EnvironmentFilePath(this);
        if (file is null || !File.Exists(file)) return;
        foreach (var line in File.ReadLines(file))
            if (line.Split('=', 2) is [var name, var value] && name.Trim().Length > 0)
            {
                Environment.SetEnvironmentVariable(name.Trim(), value.Trim());
                // .NET keeps its own copy, which native code such as a graphics driver doesn't see.
                Os.Setenv(name.Trim(), value.Trim(), true);
            }
        SundexEnvironment.Probe();
    }

    private void PublishLaunchOptionsShortcut()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(25)) return;
        if (GetSystemService(ShortcutService) is not ShortcutManager shortcuts) return;
        foreach (var existing in shortcuts.ManifestShortcuts)
            if (existing.Id == "launch_options") return;
        var intent = new Intent(this, typeof(LaunchOptionsActivity)).SetAction(Intent.ActionApplicationPreferences);
        var shortcut = new ShortcutInfo.Builder(this, "launch_options")
            .SetShortLabel("Launch options")
            .SetLongLabel("Launch options")
            .SetIcon(Icon.CreateWithResource(this, AndroidResource.Drawable.IcMenuPreferences))
            .SetIntent(intent)
            .Build();
        shortcuts.SetDynamicShortcuts([shortcut]);
    }

    protected override void OnResume()
    {
        base.OnResume();
        HideSystemBars();
        _isResumed = true;
        SetActive(true);
    }

    protected override void OnPause()
    {
        _isResumed = false;
        SetActive(false);
        base.OnPause();
    }

    public override void OnTrimMemory([GeneratedEnum] TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level >= TrimMemory.Background) GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
    }

    protected override void OnDestroy()
    {
        _game?.Stop();
        base.OnDestroy();
        // The engine's static state belongs to one run of the game.
        if (IsFinishing) Process.KillProcess(Process.MyPid());
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) HideSystemBars();
    }

    public override bool DispatchKeyEvent(KeyEvent? e) => (e is not null && _game?.OnKey(e) == true) || base.DispatchKeyEvent(e);

    public override bool DispatchGenericMotionEvent(MotionEvent? e) =>
        (e is not null && _game?.OnMotion(e) == true) || base.DispatchGenericMotionEvent(e);

#pragma warning disable CA1422 // The calls that newer versions ignore are for the older ones.
    private void HideSystemBars()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            Window!.SetDecorFitsSystemWindows(false);
            if (ShowsSystemBars)
            {
                Window.SetStatusBarColor(Color.Transparent);
                Window.SetNavigationBarColor(Color.Transparent);
                Window.StatusBarContrastEnforced = Window.NavigationBarContrastEnforced = false;
                return;
            }
            if (Window.InsetsController is not { } insets) return;
            insets.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            insets.Hide(WindowInsets.Type.SystemBars());
            return;
        }
        if (ShowsSystemBars)
        {
            Window!.DecorView.SystemUiFlags = SystemUiFlags.LayoutFullscreen | SystemUiFlags.LayoutHideNavigation | SystemUiFlags.LayoutStable;
            Window.SetStatusBarColor(Color.Transparent);
            Window.SetNavigationBarColor(Color.Transparent);
            return;
        }
        Window!.DecorView.SystemUiFlags = SystemUiFlags.ImmersiveSticky | SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation |
                                          SystemUiFlags.LayoutFullscreen | SystemUiFlags.LayoutHideNavigation | SystemUiFlags.LayoutStable;
    }
#pragma warning restore CA1422
}
