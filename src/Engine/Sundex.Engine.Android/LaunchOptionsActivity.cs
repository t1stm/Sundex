using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using AndroidResource = Android.Resource;
using Bundle = Android.OS.Bundle;
using Button = Android.Widget.Button;
using EditText = Android.Widget.EditText;
using JavaObject = Java.Lang.Object;
using LinearLayout = Android.Widget.LinearLayout;
using Path = System.IO.Path;
using Process = Android.OS.Process;
using ScrollView = Android.Widget.ScrollView;
using Spinner = Android.Widget.Spinner;
using Switch = Android.Widget.Switch;
using TextView = Android.Widget.TextView;
using Toast = Android.Widget.Toast;
using ToastLength = Android.Widget.ToastLength;

namespace Sundex.Engine.Android;

/// <summary>
///     Edits the app's <c>environment</c> file before the game starts. Runs in its own process so opening it never starts
///     Vulkan or caches stale environment variables in the game's process.
/// </summary>
[Activity(
    Name = "sundex.engine.android.LaunchOptionsActivity",
    Label = "Launch options",
    Exported = true,
    Process = ":options",
    Theme = "@android:style/Theme.DeviceDefault",
    WindowSoftInputMode = SoftInput.AdjustResize | SoftInput.StateHidden)]
[IntentFilter([Intent.ActionApplicationPreferences], Categories = [Intent.CategoryDefault])]
[IntentFilter([Intent.ActionMain], Categories = [Notification.IntentCategoryNotificationPreferences])]
public sealed class LaunchOptionsActivity : Activity
{
    private static readonly (string Label, string Value)[] Pipelines =
    [
        ("Default (Visibility buffer)", ""),
        ("Visibility buffer (visbuf)", "visbuf"),
        ("Forward+ (forward)", "forward")
    ];

    private static readonly (string Label, string Value)[] LogLevels =
    [
        ("Default", ""),
        ("verbose", "verbose"),
        ("debug", "debug"),
        ("information", "information"),
        ("warning", "warning")
    ];

    private static readonly (string Label, string Value)[] RenderScales =
    [
        ("Default", ""),
        ("50%", "0.5"),
        ("60%", "0.6"),
        ("67%", "0.67"),
        ("75%", "0.75"),
        ("100%", "1.0")
    ];

    private EditText _editor = null!;
    private bool _syncing;
    private readonly List<Action> _syncFromText = [];

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetOnApplyWindowInsetsListener(new InsetsPaddingListener(Dp(16)));

        var title = new TextView(this) { Text = "Launch options", TextSize = 20f };
        title.SetTypeface(null, TypefaceStyle.Bold);
        title.SetPadding(0, 0, 0, Dp(4));
        root.AddView(title);

        var path = EnvironmentFilePath(this);
        var subtitle = new TextView(this)
        {
            Text = $"Edits {path ?? "environment"} (applied on next game start).",
            TextSize = 12f
        };
        subtitle.Alpha = 0.7f;
        subtitle.SetPadding(0, 0, 0, Dp(12));
        root.AddView(subtitle);

        var scroll = new ScrollView(this);
        var content = new LinearLayout(this) { Orientation = Orientation.Vertical };
        scroll.AddView(content, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        AddSpinner(content, "Opaque pipeline (SUNDEX_OPAQUE_PIPELINE)", "SUNDEX_OPAQUE_PIPELINE", Pipelines);

        var drivers = ListDrivers();
        if (drivers.Length > 1)
            AddSpinner(content, "Graphics driver (SUNDEX_GRAPHICS_DRIVER)", "SUNDEX_GRAPHICS_DRIVER", drivers);

        AddSpinner(content, "Log level (SUNDEX_LOG_LEVEL)", "SUNDEX_LOG_LEVEL", LogLevels);
        AddSpinner(content, "Render scale (SUNDEX_RENDER_SCALE)", "SUNDEX_RENDER_SCALE", RenderScales);

        AddFeatureSwitch(content, "Disable async compute", ["async-compute"]);
        AddFeatureSwitch(content, "Disable mesh & task shaders", ["mesh-shader", "task-shader"]);
        AddFeatureSwitch(content, "Disable ray query", ["ray-query"]);
        AddValueSwitch(content, "Disable audio (SUNDEX_AUDIO=off)", "SUNDEX_AUDIO", "off");
        AddValueSwitch(content, "Vulkan sync validation (SUNDEX_VULKAN_VALIDATION=sync)", "SUNDEX_VULKAN_VALIDATION", "sync");
        AddValueSwitch(content, "GPU step logging (SUNDEX_GPU_STEPS=1000)", "SUNDEX_GPU_STEPS", "1000");
        AddValueSwitch(content, "GPU pass marks (SUNDEX_GPU_MARKS=1)", "SUNDEX_GPU_MARKS", "1");

        var rawLabel = new TextView(this) { Text = "Environment variables (NAME=value, one per line)", TextSize = 13f };
        rawLabel.SetPadding(0, Dp(14), 0, Dp(4));
        content.AddView(rawLabel);

        _editor = new EditText(this)
        {
            Hint = "SUNDEX_OPAQUE_PIPELINE=visbuf\nFOREST_PROFILE=1\nFOREST_QUALITY=High",
            InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagNoSuggestions,
            Gravity = GravityFlags.Top | GravityFlags.Start,
            TextSize = 13f
        };
        _editor.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        _editor.SetMinLines(6);
        _editor.SetHorizontallyScrolling(false);
        content.AddView(_editor, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        var buttons = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        buttons.SetPadding(0, Dp(10), 0, 0);

        var clear = new Button(this) { Text = "Clear" };
        clear.Click += (_, _) =>
        {
            _editor.Text = "";
            SyncControlsFromEditor();
        };
        buttons.AddView(clear, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        var save = new Button(this) { Text = "Save" };
        save.Click += (_, _) =>
        {
            if (!SaveFile()) return;
            StopGameProcess();
            Toast.MakeText(this, "Launch options saved", ToastLength.Short)?.Show();
            Finish();
        };
        buttons.AddView(save, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        var launch = new Button(this) { Text = "Save & Launch" };
        launch.Click += (_, _) =>
        {
            if (!SaveFile()) return;
            StopGameProcess();
            if (PackageManager?.GetLaunchIntentForPackage(PackageName!) is { } intent)
            {
                intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTask);
                StartActivity(intent);
            }
            Finish();
        };
        buttons.AddView(launch, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.3f));

        root.AddView(buttons, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        SetContentView(root);

        if (path is not null && File.Exists(path))
            _editor.Text = File.ReadAllText(path);
        SyncControlsFromEditor();
    }

    internal static string? EnvironmentFilePath(Context context) =>
        context.GetExternalFilesDir(null) is { } folder ? Path.Combine(folder.AbsolutePath, "environment") : null;

    private (string Label, string Value)[] ListDrivers()
    {
        var drivers = new GraphicsDrivers(this).Names;
        if (drivers.Count == 0) return [];
        var list = new (string Label, string Value)[drivers.Count + 1];
        list[0] = ("Default", "");
        for (var i = 0; i < drivers.Count; i++) list[i + 1] = (drivers[i], drivers[i]);
        return list;
    }

    private void AddSpinner(LinearLayout parent, string title, string key, (string Label, string Value)[] options)
    {
        var label = new TextView(this) { Text = title, TextSize = 13f };
        label.SetPadding(0, Dp(8), 0, Dp(2));
        parent.AddView(label);

        var spinner = new Spinner(this);
        var adapter = new ArrayAdapter<string>(this, AndroidResource.Layout.SimpleSpinnerItem,
            options.Select(o => o.Label).ToArray());
        adapter.SetDropDownViewResource(AndroidResource.Layout.SimpleSpinnerDropDownItem);
        spinner.Adapter = adapter;
        spinner.ItemSelected += (_, args) =>
        {
            if (_syncing) return;
            SetVariable(key, options[args.Position].Value);
        };
        parent.AddView(spinner, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _syncFromText.Add(() =>
        {
            var current = GetVariable(key) ?? "";
            var index = Array.FindIndex(options, o => string.Equals(o.Value, current, StringComparison.OrdinalIgnoreCase));
            spinner.SetSelection(index >= 0 ? index : 0, false);
        });
    }

    private void AddValueSwitch(LinearLayout parent, string title, string key, string onValue)
    {
        var toggle = new Switch(this) { Text = title };
        toggle.SetPadding(0, Dp(6), 0, Dp(6));
        toggle.CheckedChange += (_, args) =>
        {
            if (_syncing) return;
            SetVariable(key, args.IsChecked ? onValue : "");
        };
        parent.AddView(toggle, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _syncFromText.Add(() =>
        {
            var current = GetVariable(key);
            toggle.Checked = !string.IsNullOrEmpty(current) && !string.Equals(current, "0", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(current, "false", StringComparison.OrdinalIgnoreCase);
        });
    }

    private void AddFeatureSwitch(LinearLayout parent, string title, string[] tokens)
    {
        var toggle = new Switch(this) { Text = title };
        toggle.SetPadding(0, Dp(6), 0, Dp(6));
        toggle.CheckedChange += (_, args) =>
        {
            if (_syncing) return;
            var set = ParseTokens(GetVariable("SUNDEX_DISABLE_FEATURES"));
            foreach (var token in tokens)
            {
                if (args.IsChecked) set.Add(token);
                else set.Remove(token);
            }
            SetVariable("SUNDEX_DISABLE_FEATURES", string.Join(",", set));
        };
        parent.AddView(toggle, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _syncFromText.Add(() =>
        {
            var set = ParseTokens(GetVariable("SUNDEX_DISABLE_FEATURES"));
            toggle.Checked = tokens.All(set.Contains);
        });
    }

    private void SyncControlsFromEditor()
    {
        _syncing = true;
        foreach (var sync in _syncFromText) sync();
        _syncing = false;
    }

    private static List<string> ReadLines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').ToList();

    private string? GetVariable(string key)
    {
        string? found = null;
        foreach (var line in ReadLines(_editor.Text ?? ""))
            if (line.Split('=', 2) is [var name, var value] && string.Equals(name.Trim(), key, StringComparison.Ordinal))
                found = value.Trim();
        return found;
    }

    private void SetVariable(string key, string value)
    {
        var lines = ReadLines(_editor.Text ?? "");
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        var updated = false;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (lines[i].Split('=', 2) is not [var name, _] || !string.Equals(name.Trim(), key, StringComparison.Ordinal))
                continue;
            if (string.IsNullOrEmpty(value) || updated)
            {
                lines.RemoveAt(i);
            }
            else
            {
                lines[i] = $"{key}={value}";
                updated = true;
            }
        }
        if (!updated && !string.IsNullOrEmpty(value))
            lines.Add($"{key}={value}");

        _editor.Text = string.Join("\n", lines);
    }

    private static HashSet<string> ParseTokens(string? raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return set;
        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            set.Add(token);
        return set;
    }

    private bool SaveFile()
    {
        var path = EnvironmentFilePath(this);
        if (path is null)
        {
            Toast.MakeText(this, "External files folder unavailable", ToastLength.Long)?.Show();
            return false;
        }
        var text = (_editor.Text ?? "").Replace("\r\n", "\n").Trim();
        if (text.Length == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text + "\n");
        return true;
    }

    // The game process caches environment variables and Vulkan state at startup, so end it before applying new flags.
    private void StopGameProcess()
    {
        if (GetSystemService(ActivityService) is not ActivityManager manager) return;
        foreach (var process in manager.RunningAppProcesses ?? [])
        {
            if (process.Pid != Process.MyPid() && string.Equals(process.ProcessName, PackageName, StringComparison.Ordinal))
                Process.KillProcess(process.Pid);
        }
    }

    private int Dp(int dp) => (int)(dp * (Resources?.DisplayMetrics?.Density ?? 1f));

    private sealed class InsetsPaddingListener(int margin) : JavaObject, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View? view, WindowInsets? insets)
        {
            if (view is null || insets is null) return insets!;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
                view.SetPadding(bars.Left + margin, bars.Top + margin, bars.Right + margin, bars.Bottom + margin);
            }
            else
            {
#pragma warning disable CA1422
                view.SetPadding(insets.SystemWindowInsetLeft + margin, insets.SystemWindowInsetTop + margin,
                    insets.SystemWindowInsetRight + margin, insets.SystemWindowInsetBottom + margin);
#pragma warning restore CA1422
            }
            return insets;
        }
    }
}
