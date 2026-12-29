using System.Collections.Concurrent;
using Sundex.Cook;
using Sundex.Editor.Session;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D;
using Sundex.Reactive;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

/// <summary>
///     The editor's side of placed objects: cooking imported models in the background, the staging folder that holds
///     the assets of a level not saved yet. <see cref="LevelRuntime" /> draws the objects.
/// </summary>
public sealed class ObjectManager : IDisposable
{
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    private string? _stagingFolder;

    /// <summary>Where unsaved levels keep their assets; outside the temp folder so a crash doesn't lose them.</summary>
    public static string UnsavedRoot => Path.Combine(EditorSession.DataFolder, "unsaved");

    /// <summary>The staging folder for a level that has no folder yet, made on first use.</summary>
    public string StagingFolder
    {
        get
        {
            if (_stagingFolder is null)
            {
                _stagingFolder = Path.Combine(UnsavedRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(_stagingFolder, LevelFile.AssetsDirName));
            }
            return _stagingFolder;
        }
    }

    /// <summary>Takes over a staging folder left by an earlier session, as recovering its autosave does.</summary>
    public void AdoptStagingFolder(string folder)
    {
        if (_stagingFolder is not null && !string.Equals(_stagingFolder, folder, StringComparison.Ordinal))
            TryDeleteFolder(_stagingFolder);
        _stagingFolder = folder;
    }

    /// <summary>Returns the level's folder if saved on disk, or the staging folder for unsaved levels.</summary>
    public string GetAssetsRoot(Level level) =>
        !string.IsNullOrWhiteSpace(level.FolderPath) ? level.FolderPath : StagingFolder;

    /// <summary>What agents built models from. It lies beside the assets, not among them, so that games don't get it.</summary>
    public const string ModelRecipesDirName = "agent-models";

    /// <summary>Copies <paramref name="fromRoot" />'s level-local assets and prefabs into <paramref name="destinationLevelFolder" />.</summary>
    public static void CopyAssets(string fromRoot, string destinationLevelFolder)
    {
        CopySubdir(fromRoot, destinationLevelFolder, LevelFile.AssetsDirName);
        CopySubdir(fromRoot, destinationLevelFolder, LevelPrefab.PrefabsDirName);
        CopySubdir(fromRoot, destinationLevelFolder, ModelRecipesDirName);
        CopySubdir(fromRoot, destinationLevelFolder, SessionFiles.LibrariesDirName);
    }

    private static void CopySubdir(string fromRoot, string destinationLevelFolder, string subdir)
    {
        var src = Path.Combine(fromRoot, subdir);
        var dstDir = Path.Combine(destinationLevelFolder, subdir);
        if (!Directory.Exists(src) || string.Equals(Path.GetFullPath(src), Path.GetFullPath(dstDir),
                StringComparison.Ordinal)) return;
        Directory.CreateDirectory(dstDir);
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var dst = Path.Combine(dstDir, Path.GetRelativePath(src, file));
            var (from, there) = (new FileInfo(file), new FileInfo(dst));
            if (there.Exists && there.Length == from.Length && there.LastWriteTimeUtc == from.LastWriteTimeUtc) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: true);
        }
    }

    /// <summary>Cooks a <c>.gltf</c> or <c>.glb</c> on a worker thread and notifies on the main thread once ready.</summary>
    public void ImportModelAsync(string sourcePath, Level level, Action<string> onReady, Action<Exception> onError)
    {
        var assetsRoot = GetAssetsRoot(level);
        var assetsDir = Path.Combine(assetsRoot, LevelFile.AssetsDirName);
        _ = Task.Run(() =>
        {
            try
            {
                var cooked = SceneCooker.CookModel(sourcePath, assetsDir);
                var relPath = Path.GetRelativePath(assetsRoot, cooked).Replace('\\', '/');
                _mainThreadQueue.Enqueue(() => onReady(relPath));
            }
            catch (Exception ex)
            {
                _mainThreadQueue.Enqueue(() => onError(ex));
            }
        });
    }

    /// <summary>Runs something on the main thread, soon.</summary>
    public void OnMainThread(Action action)
    {
        _mainThreadQueue.Enqueue(action);
        Frame.Wake?.Invoke();
    }

    public void DrainMainThreadQueue()
    {
        while (_mainThreadQueue.TryDequeue(out var action))
            action();
    }

    public List<string> DiscoverLevelMeshes(Level level)
    {
        var root = GetAssetsRoot(level);
        var assetsDir = Path.Combine(root, LevelFile.AssetsDirName);
        var meshes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(assetsDir))
        {
            foreach (var file in CookedSceneLoader.EnumerateCookedMeshes(assetsDir))
                meshes.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
        }
        foreach (var obj in level.Objects)
            if (!string.IsNullOrWhiteSpace(obj.Mesh))
                meshes.Add(obj.Mesh.Replace('\\', '/'));
        return [.. meshes];
    }

    public void Dispose()
    {
        if (_stagingFolder is not null) TryDeleteFolder(_stagingFolder);
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
            // Another process holds a file; the folder is only staging.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
