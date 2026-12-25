using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Sundex.ECS;

/// <summary>Snapshot of a loaded game component plugin assembly managed by <see cref="ComponentPluginHost" />.</summary>
public sealed record LoadedComponentPlugin(
    string SourcePath,
    string AssemblyName,
    int ComponentCount,
    int ReloadCount,
    DateTime LoadedUtc);

/// <summary>Notification raised after a watched game component DLL reloads live.</summary>
public sealed record PluginReloadEvent(
    string SourcePath,
    string AssemblyName,
    int ComponentCount,
    int ReloadCount,
    string? Error);

/// <summary>
///     Loads game component assemblies into shadow-copied, collectible <see cref="AssemblyLoadContext" /> instances
///     so <c>dotnet build</c> never hits file locks and updated DLLs hot-reload live into <see cref="ComponentRegistry" />
///     without leaking old load contexts.
/// </summary>
public sealed class ComponentPluginHost : IDisposable
{
    private const int DebounceMs = 150;

    private readonly ComponentRegistry _registry;
    private readonly string _shadowRoot;
    private readonly Dictionary<string, PluginSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _disposed;

    public ComponentPluginHost(ComponentRegistry? registry = null, bool registerBuiltIns = true)
    {
        _registry = registry ?? new ComponentRegistry();
        if (registerBuiltIns)
            _registry.RegisterBuiltIns();
        _shadowRoot = Path.Combine(Path.GetTempPath(), "sundex-ecs-plugins", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_shadowRoot);
    }

    public ComponentRegistry Registry => _registry;

    /// <summary>Raised on the caller's thread when a plugin loads or reloads via <see cref="ReloadAssembly" /> or <see cref="PollPendingReloads" />.</summary>
    public event Action<PluginReloadEvent>? OnPluginReloaded;

    /// <summary>
    ///     Raised as an assembly is loaded or reloaded, with a name for it that <see cref="AssemblyUnloading" /> repeats.
    ///     Sundex.Scripting takes a game's nodes from it.
    /// </summary>
    public event Action<Assembly, string>? AssemblyLoaded;

    /// <summary>Raised before an assembly is unloaded. Whoever holds something of it has to let go, or it stays in memory.</summary>
    public event Action<string>? AssemblyUnloading;

    public IReadOnlyList<LoadedComponentPlugin> GetLoadedPlugins()
    {
        lock (_gate)
        {
            var list = new List<LoadedComponentPlugin>(_slots.Count);
            foreach (var slot in _slots.Values)
                list.Add(new LoadedComponentPlugin(slot.SourcePath, slot.AssemblyName, slot.ComponentCount, slot.ReloadCount, slot.LoadedUtc));
            return list;
        }
    }

    /// <summary>
    ///     Shadow-copies and loads <paramref name="sourceDllPath" /> into a collectible <see cref="AssemblyLoadContext" />,
    ///     registers its generated <see cref="ISundexComponentProvider" /> types, and starts watching for rebuilds.
    /// </summary>
    public LoadedComponentPlugin LoadAssembly(string sourceDllPath, bool watchForChanges = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(sourceDllPath))
            throw new ArgumentException("Assembly path cannot be empty.", nameof(sourceDllPath));

        var fullPath = Path.GetFullPath(sourceDllPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Game component assembly not found: '{fullPath}'.", fullPath);

        lock (_gate)
        {
            if (_slots.ContainsKey(fullPath))
            {
                ReloadAssemblyInternal(fullPath);
                var existing = _slots[fullPath];
                return new LoadedComponentPlugin(existing.SourcePath, existing.AssemblyName, existing.ComponentCount, existing.ReloadCount, existing.LoadedUtc);
            }

            var slot = new PluginSlot(fullPath);
            LoadIntoSlot(slot);
            if (watchForChanges)
                StartWatcher(slot);
            _slots[fullPath] = slot;
            return new LoadedComponentPlugin(slot.SourcePath, slot.AssemblyName, slot.ComponentCount, slot.ReloadCount, slot.LoadedUtc);
        }
    }

    /// <summary>
    ///     Unloads the previous collectible <see cref="AssemblyLoadContext" /> for <paramref name="sourceDllPath" />,
    ///     shadow-copies the updated DLL, and refreshes <see cref="Registry" />. Returns a <see cref="WeakReference" />
    ///     to the unloaded load context so callers can verify GC reclamation.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public WeakReference? ReloadAssembly(string sourceDllPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var fullPath = Path.GetFullPath(sourceDllPath);
        PluginReloadEvent? evt = null;
        WeakReference? oldAlcRef;

        lock (_gate)
        {
            if (!_slots.ContainsKey(fullPath))
                throw new KeyNotFoundException($"Assembly '{fullPath}' is not loaded in this host.");

            oldAlcRef = ReloadAssemblyInternal(fullPath, out evt);
        }

        if (evt is not null)
            OnPluginReloaded?.Invoke(evt);

        return oldAlcRef;
    }

    /// <summary>Unloads <paramref name="sourceDllPath" />, unregisters its components, and returns a weak reference to the unloaded ALC.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public WeakReference? UnloadAssembly(string sourceDllPath)
    {
        var fullPath = Path.GetFullPath(sourceDllPath);
        lock (_gate)
        {
            if (!_slots.Remove(fullPath, out var slot))
                return null;

            slot.Watcher?.Dispose();
            slot.Watcher = null;
            return UnloadSlot(slot);
        }
    }

    /// <summary>
    ///     Reloads any watched plugin DLLs whose debounced change window has elapsed.
    ///     Call once per frame on the editor/main thread.
    /// </summary>
    public bool PollPendingReloads()
    {
        if (_disposed) return false;
        List<string>? ready = null;
        var now = DateTime.UtcNow;

        lock (_gate)
        {
            foreach (var slot in _slots.Values)
            {
                if (slot.PendingReload && (now - slot.LastChangeUtc).TotalMilliseconds >= DebounceMs)
                {
                    slot.PendingReload = false;
                    ready ??= [];
                    ready.Add(slot.SourcePath);
                }
            }
        }

        if (ready is null) return false;

        var reloadedAny = false;
        foreach (var path in ready)
        {
            PluginReloadEvent? evt = null;
            lock (_gate)
            {
                if (!_slots.TryGetValue(path, out var slot)) continue;
                try
                {
                    ReloadAssemblyInternal(path, out evt);
                    reloadedAny = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
                {
                    // File may still be mid-write by dotnet build; retry on next poll window.
                    slot.LastChangeUtc = DateTime.UtcNow;
                    slot.PendingReload = true;
                    evt = new PluginReloadEvent(path, slot.AssemblyName, slot.ComponentCount, slot.ReloadCount, ex.Message);
                }
            }

            if (evt is not null)
                OnPluginReloaded?.Invoke(evt);
        }

        return reloadedAny;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference? ReloadAssemblyInternal(string fullPath) =>
        ReloadAssemblyInternal(fullPath, out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference? ReloadAssemblyInternal(string fullPath, out PluginReloadEvent evt)
    {
        var slot = _slots[fullPath];
        var oldRef = UnloadSlot(slot);
        LoadIntoSlot(slot);
        slot.ReloadCount++;
        evt = new PluginReloadEvent(slot.SourcePath, slot.AssemblyName, slot.ComponentCount, slot.ReloadCount, Error: null);
        return oldRef;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LoadIntoSlot(PluginSlot slot)
    {
        var genDir = Path.Combine(_shadowRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(genDir);

        var fileName = Path.GetFileName(slot.SourcePath);
        var shadowDll = Path.Combine(genDir, fileName);
        CopyWithRetry(slot.SourcePath, shadowDll);

        var sourcePdb = Path.ChangeExtension(slot.SourcePath, ".pdb");
        if (File.Exists(sourcePdb))
        {
            try { CopyWithRetry(sourcePdb, Path.ChangeExtension(shadowDll, ".pdb")); }
            catch (IOException) { /* PDB copy is best-effort */ }
        }

        var sourceDeps = Path.ChangeExtension(slot.SourcePath, ".deps.json");
        if (File.Exists(sourceDeps))
        {
            try { CopyWithRetry(sourceDeps, Path.ChangeExtension(shadowDll, ".deps.json")); }
            catch (IOException) { }
        }

        var alc = new PluginAssemblyLoadContext(slot.SourcePath, genDir);
        var assembly = alc.LoadFromAssemblyPath(shadowDll);
        var count = _registry.RegisterAssembly(assembly, slot.SourceKey);

        slot.Context = alc;
        slot.ShadowDirectory = genDir;
        slot.AssemblyName = assembly.GetName().Name ?? Path.GetFileNameWithoutExtension(fileName);
        slot.ComponentCount = count;
        slot.LoadedUtc = DateTime.UtcNow;
        AssemblyLoaded?.Invoke(assembly, slot.SourceKey);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference? UnloadSlot(PluginSlot slot)
    {
        _registry.UnregisterSource(slot.SourceKey);
        AssemblyUnloading?.Invoke(slot.SourceKey);

        WeakReference? weakRef = null;
        if (slot.Context is { } ctx)
        {
            weakRef = new WeakReference(ctx, trackResurrection: true);
            slot.Context = null;
            ctx.Unload();
        }

        if (slot.ShadowDirectory is { } dir)
        {
            slot.ShadowDirectory = null;
            TryDeleteDirectory(dir);
        }

        return weakRef;
    }

    private void StartWatcher(PluginSlot slot)
    {
        var dir = Path.GetDirectoryName(slot.SourcePath);
        var file = Path.GetFileName(slot.SourcePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

        var watcher = new FileSystemWatcher(dir, file)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };

        void OnEvent(object _, FileSystemEventArgs __)
        {
            lock (_gate)
            {
                if (_disposed) return;
                slot.LastChangeUtc = DateTime.UtcNow;
                slot.PendingReload = true;
            }
        }

        watcher.Changed += OnEvent;
        watcher.Created += OnEvent;
        watcher.Renamed += (_, _) => OnEvent(watcher, null!);
        slot.Watcher = watcher;
    }

    private static void CopyWithRetry(string source, string destination)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
                src.CopyTo(dst);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            foreach (var slot in _slots.Values)
            {
                slot.Watcher?.Dispose();
                slot.Watcher = null;
                UnloadSlot(slot);
            }
            _slots.Clear();
        }
        TryDeleteDirectory(_shadowRoot);
    }

    private sealed class PluginSlot(string sourcePath)
    {
        public string SourcePath { get; } = sourcePath;
        public string SourceKey { get; } = "plugin:" + sourcePath;
        public PluginAssemblyLoadContext? Context { get; set; }
        public string? ShadowDirectory { get; set; }
        public FileSystemWatcher? Watcher { get; set; }
        public string AssemblyName { get; set; } = Path.GetFileNameWithoutExtension(sourcePath);
        public int ComponentCount { get; set; }
        public int ReloadCount { get; set; }
        public DateTime LoadedUtc { get; set; }
        public DateTime LastChangeUtc { get; set; }
        public bool PendingReload { get; set; }
    }

    private sealed class PluginAssemblyLoadContext : AssemblyLoadContext
    {
        private readonly string _sourceDir;
        private readonly string _shadowDir;

        public PluginAssemblyLoadContext(string sourceDllPath, string shadowDir)
            : base($"SundexPlugin:{Path.GetFileName(sourceDllPath)}", isCollectible: true)
        {
            _sourceDir = Path.GetDirectoryName(sourceDllPath) ?? "";
            _shadowDir = shadowDir;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var simpleName = assemblyName.Name;
            if (string.IsNullOrEmpty(simpleName)) return null;

            // Share host-loaded engine & framework assemblies (Sundex.*, Arch, OpenTK, System.*)
            // so generated ISundexComponentProvider and Arch.Core.World share exact type identity.
            foreach (var loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }

            // Try to resolve from host's default context first (e.g., Sundex assemblies not yet loaded).
            try
            {
                return Default.LoadFromAssemblyName(assemblyName);
            }
            catch (FileNotFoundException)
            {
            }
            catch (FileLoadException)
            {
            }

            // Fall back to shadow-copying private sibling dependency from the plugin's output folder.
            var candidate = Path.Combine(_sourceDir, simpleName + ".dll");
            if (!File.Exists(candidate)) return null;

            var shadowCopy = Path.Combine(_shadowDir, simpleName + ".dll");
            if (!File.Exists(shadowCopy))
                CopyWithRetry(candidate, shadowCopy);

            return LoadFromAssemblyPath(shadowCopy);
        }
    }
}
