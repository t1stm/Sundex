using Serilog;

namespace Sundex.Engine;

/// <summary>
///     Watches the markup, stylesheets and logic scripts in the source tree and raises a
///     <see cref="HotReload" /> request when one is saved. Such an edit produces no IL delta,
///     so the IDE's hot-reload button has nothing to apply and never reaches
///     <see cref="HotReload.UpdateApplication" /> for it.
///     <para>
///         Only ever constructed against <see cref="AssetManagement.AssetProvider.SourceRoots" />,
///         which is empty outside Debug - so in Release this watches nothing and starts no
///         threads.
///     </para>
/// </summary>
public sealed class SourceWatcher : IDisposable
{
    /// <summary>
    ///     How long to wait for the writes to stop before reloading. Editors save through a
    ///     temp file and a rename, so one Ctrl+S is several events; a save-all across a
    ///     handful of files should also be one reload rather than a handful of rebuilds.
    /// </summary>
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ILogger _logger;
    private readonly Lock _lock = new();

    private Timer? _timer;
    private Timer? _shaderTimer;
    private ReloadScope _pending = ReloadScope.Styles;

    public SourceWatcher(ILogger logger, string[] sourceRoots)
    {
        _logger = logger.ForContext<SourceWatcher>();

        foreach (var root in sourceRoots)
        {
            var watcher = new FileSystemWatcher(root)
            {
                Filter = "*.snx.*",
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };

            watcher.Changed += OnChanged;
            watcher.Created += OnChanged;
            watcher.Renamed += OnChanged;
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);

            var shaderWatcher = new FileSystemWatcher(root)
            {
                Filter = "*.slang",
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };

            shaderWatcher.Changed += OnShaderChanged;
            shaderWatcher.Created += OnShaderChanged;
            shaderWatcher.Renamed += OnShaderChanged;
            shaderWatcher.EnableRaisingEvents = true;
            _watchers.Add(shaderWatcher);
        }

        if (_watchers.Count > 0)
            _logger.Debug("[Hot Reload] Watching {Count} source root(s) for UI and shader changes", _watchers.Count / 2);
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }

        _watchers.Clear();

        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            _shaderTimer?.Dispose();
            _shaderTimer = null;
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs args)
    {
        // A stylesheet alone can be applied to the tree that is already up; markup and
        // logic cannot. When a batch mixes the two the wider scope wins, so saving a
        // layout and its sheet together still rebuilds once.
        // Other .snx.* files (levels, cooked meshes, shader sources) aren't UI, so saving them reloads nothing here.
        var name = args.Name;
        ReloadScope scope;
        if (name?.EndsWith(".snx.ss", StringComparison.OrdinalIgnoreCase) == true) scope = ReloadScope.Styles;
        else if (name?.EndsWith(".snx.xml", StringComparison.OrdinalIgnoreCase) == true ||
                 name?.EndsWith(".snx.csx", StringComparison.OrdinalIgnoreCase) == true) scope = ReloadScope.Full;
        else return;

        lock (_lock)
        {
            if (_timer is null) _pending = scope;
            else if (scope == ReloadScope.Full) _pending = ReloadScope.Full;

            _timer?.Dispose();
            _timer = new Timer(Fire, null, Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire(object? state)
    {
        ReloadScope scope;
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            scope = _pending;
        }

        _logger.Debug("[Hot Reload] Source changed, requesting a {Scope} reload", scope);
        HotReload.Request(scope);
    }

    private void OnShaderChanged(object sender, FileSystemEventArgs args)
    {
        lock (_lock)
        {
            _shaderTimer?.Dispose();
            _shaderTimer = new Timer(FireShaders, null, Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void FireShaders(object? state)
    {
        lock (_lock)
        {
            _shaderTimer?.Dispose();
            _shaderTimer = null;
        }

        _logger.Debug("[Hot Reload] Shader changed, requesting a {Scope} reload", ReloadScope.Shaders);
        HotReload.Request(ReloadScope.Shaders);
    }
}
