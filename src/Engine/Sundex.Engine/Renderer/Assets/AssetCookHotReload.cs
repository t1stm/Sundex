using Serilog;

namespace Sundex.Engine.Renderer.Assets;

public sealed class AssetCookHotReload<T> : IDisposable where T : class
{
    private readonly string _sourcePath;
    private readonly Func<string, T> _cookAndLoad;
    private readonly ILogger? _logger;
    private readonly FileSystemWatcher _watcher;
    private readonly Lock _lock = new();
    private volatile T _current;
    private bool _disposed;

    public T Current => _current;
    public int ReloadCount { get; private set; }
    public event Action<T>? Reloaded;

    public AssetCookHotReload(string sourcePath, Func<string, T> cookAndLoad, ILogger? logger = null)
    {
        _sourcePath = Path.GetFullPath(sourcePath);
        _cookAndLoad = cookAndLoad;
        _logger = logger;
        _current = cookAndLoad(_sourcePath);

        var dir = Path.GetDirectoryName(_sourcePath) ?? ".";
        var file = Path.GetFileName(_sourcePath);
        _watcher = new FileSystemWatcher(dir, file)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            EnableRaisingEvents = true
        };
        _watcher.Changed += OnChanged;
        _watcher.Created += OnChanged;
        _watcher.Renamed += (_, e) =>
        {
            if (string.Equals(Path.GetFullPath(e.FullPath), _sourcePath, StringComparison.Ordinal))
                TryReload();
        };
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (string.Equals(Path.GetFullPath(e.FullPath), _sourcePath, StringComparison.Ordinal))
            TryReload();
    }

    public bool TryReload()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            try
            {
                var next = _cookAndLoad(_sourcePath);
                _current = next;
                ReloadCount++;
                Reloaded?.Invoke(next);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.Error(ex, "Hot-reload cook failed for {Path}; keeping previous asset", _sourcePath);
                return false;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher.Dispose();
    }
}
