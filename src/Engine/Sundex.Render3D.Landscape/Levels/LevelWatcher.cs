using System.Diagnostics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     Watches a level folder (<c>level.snx.json</c>, <c>chunks.snx.bin</c>) and any imported library folders for atomic
///     saves, debouncing bursts so a running <see cref="LevelRuntime" /> reloads in-place once writes settle.
/// </summary>
public sealed class LevelWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly long _debounceTicks;
    private long _lastEventTick;
    private int _dirty;
    private bool _disposed;

    public LevelWatcher(string levelFolder, IEnumerable<string>? importedFolders = null, int debounceMs = 80)
    {
        LevelFolder = Path.GetFullPath(levelFolder);
        _debounceTicks = (long)(Stopwatch.Frequency * (Math.Max(10, debounceMs) / 1000.0));

        if (Directory.Exists(LevelFolder))
            AddWatcher(LevelFolder, includeSubdirs: false, filterFiles: true);
        var graphs = Path.Combine(LevelFolder, LevelFile.GraphsDirName);
        if (Directory.Exists(graphs)) AddWatcher(graphs, includeSubdirs: true, filterFiles: false);

        if (importedFolders is not null)
        {
            foreach (var dir in importedFolders)
                if (Directory.Exists(dir))
                    AddWatcher(Path.GetFullPath(dir), includeSubdirs: true, filterFiles: false);
        }
    }

    public string LevelFolder { get; }

    /// <summary>True once a change was observed and the debounce window has elapsed; resets the pending flag.</summary>
    public bool ConsumePendingReload()
    {
        if (Volatile.Read(ref _dirty) == 0) return false;
        var elapsed = Stopwatch.GetTimestamp() - Volatile.Read(ref _lastEventTick);
        if (elapsed < _debounceTicks) return false;
        if (Interlocked.Exchange(ref _dirty, 0) == 0) return false;
        return true;
    }

    private void AddWatcher(string dir, bool includeSubdirs, bool filterFiles)
    {
        var fsw = new FileSystemWatcher(dir)
        {
            IncludeSubdirectories = includeSubdirs,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };

        void OnChange(string? name)
        {
            if (string.IsNullOrEmpty(name)) return;
            var file = Path.GetFileName(name);
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return;
            if (filterFiles && !IsWatchedLevelFile(file)) return;
            Volatile.Write(ref _lastEventTick, Stopwatch.GetTimestamp());
            Volatile.Write(ref _dirty, 1);
        }

        fsw.Changed += (_, e) => OnChange(e.Name);
        fsw.Created += (_, e) => OnChange(e.Name);
        fsw.Renamed += (_, e) => OnChange(e.Name);
        fsw.EnableRaisingEvents = true;
        _watchers.Add(fsw);
    }

    private static bool IsWatchedLevelFile(string fileName) =>
        string.Equals(fileName, LevelFile.ManifestFileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, LevelFile.ChunksFileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, LevelFile.GroundFileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, LevelFile.PlotsFileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, LevelFile.ChunksOnTopFileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, LevelFile.LegacyManifestFileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, LevelFile.LegacyChunksFileName, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var w in _watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
        }
        _watchers.Clear();
    }
}
