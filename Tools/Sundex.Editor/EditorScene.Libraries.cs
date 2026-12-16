using Sundex.Components.Panels;
using Sundex.Cook;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Shared asset libraries: promoting a level's asset to a library, and the level's library imports.
public sealed partial class EditorScene
{
    private void WireLibraryCallbacks()
    {
        _state.OnPromoteAssetToLibrary = PromoteSelectedAssetToLibrary;
        _state.OnManageLibraryImports = ShowLibraryImportsDialog;
    }

    private void PromoteSelectedAssetToLibrary()
    {
        var assetPath = _state.SelectedContentAsset.Peek;
        if (string.IsNullOrWhiteSpace(assetPath) || assetPath.StartsWith('$'))
        {
            _state.StatusMessage.Value = "Select a local asset to promote into a shared library";
            return;
        }

        EditorDialogs.ShowChoice(
            _ui,
            _overlay,
            "Promote to Shared Library",
            $"Promote '{Path.GetFileName(assetPath)}' into a packed .snx.lib archive or a shared folder?",
            "Pack into .snx.lib",
            () => PromoteToSnxLibArchive(assetPath),
            cancelLabel: "Copy to Folder",
            onCancel: () => PromoteToLibraryFolder(assetPath));
    }

    private void PromoteToSnxLibArchive(string assetPath)
    {
        var startDir = ActiveLevel.FolderPath is { } f ? Path.GetDirectoryName(f) : Environment.CurrentDirectory;
        EditorDialogs.ShowFileSave(_ui, _overlay, "shared" + SnxArchive.LibraryExtension,
            [SnxArchive.LibraryExtension], "Pack", startDir, "Select or create .snx.lib archive", targetArchive =>
        {
            var alias = SanitizeFolderName(Path.GetFileNameWithoutExtension(targetArchive).Split('.')[0]).ToLowerInvariant();
            try
            {
                var root = _objects.GetAssetsRoot(ActiveLevel);
                var srcFull = LevelFile.ResolveAssetPath(root, assetPath);
                var fileName = Path.GetFileName(srcFull);
                var entries = new SortedDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

                // Preserve existing entries if appending to an existing .snx.lib archive.
                if (File.Exists(targetArchive))
                {
                    using var existing = SnxArchive.Open(targetArchive);
                    foreach (var e in existing.Entries)
                    {
                        if (!string.Equals(e.Path, AssetLibraryManifest.FileName, StringComparison.OrdinalIgnoreCase))
                            entries[e.Path] = existing.ReadBytes(e.Path);
                    }
                }

                entries[fileName] = File.ReadAllBytes(srcFull);
                if (assetPath.EndsWith(CookedMesh.FileExtension, StringComparison.OrdinalIgnoreCase))
                {
                    var mesh = CookedMesh.Load(srcFull);
                    var srcDir = Path.GetDirectoryName(srcFull)!;
                    foreach (var mat in mesh.Materials)
                    {
                        foreach (var uri in (ReadOnlySpan<string?>)[mat.BaseColorTexture, mat.NormalTexture, mat.MetallicRoughnessTexture, mat.EmissiveTexture])
                        {
                            if (string.IsNullOrEmpty(uri)) continue;
                            var ktx = Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2");
                            var srcTex = Path.Combine(srcDir, ktx);
                            if (File.Exists(srcTex)) entries[ktx] = File.ReadAllBytes(srcTex);
                        }
                    }
                }

                var archiveEntries = new List<(string Path, byte[] Data, bool Compress)>(entries.Count);
                foreach (var (k, v) in entries)
                    archiveEntries.Add((k, v, Compress: true));
                SnxArchive.Create(targetArchive, SnxArchiveKind.Library, archiveEntries);

                CommitPromoteImportAndReplace(assetPath, targetArchive, alias, fileName);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                MessageDialog.Show(_ui, _overlay, "Promote failed", ex.Message);
            }
        });
    }

    private void PromoteToLibraryFolder(string assetPath)
    {
        EditorDialogs.ShowFolderOpen(_ui, _overlay, ActiveLevel.FolderPath, targetDir =>
        {
            var alias = SanitizeFolderName(Path.GetFileName(Path.TrimEndingDirectorySeparator(targetDir))).ToLowerInvariant();
            try
            {
                var root = _objects.GetAssetsRoot(ActiveLevel);
                var srcFull = LevelFile.ResolveAssetPath(root, assetPath);
                var fileName = Path.GetFileName(srcFull);
                var dstMesh = Path.Combine(targetDir, fileName);
                Directory.CreateDirectory(targetDir);
                File.Copy(srcFull, dstMesh, overwrite: true);

                if (assetPath.EndsWith(CookedMesh.FileExtension, StringComparison.OrdinalIgnoreCase))
                {
                    var mesh = CookedMesh.Load(srcFull);
                    var srcDir = Path.GetDirectoryName(srcFull)!;
                    foreach (var mat in mesh.Materials)
                    {
                        foreach (var uri in (ReadOnlySpan<string?>)[mat.BaseColorTexture, mat.NormalTexture, mat.MetallicRoughnessTexture, mat.EmissiveTexture])
                        {
                            if (string.IsNullOrEmpty(uri)) continue;
                            var ktx = Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2");
                            var srcTex = Path.Combine(srcDir, ktx);
                            if (File.Exists(srcTex)) File.Copy(srcTex, Path.Combine(targetDir, ktx), overwrite: true);
                        }
                    }
                }

                CommitPromoteImportAndReplace(assetPath, targetDir, alias, fileName);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                MessageDialog.Show(_ui, _overlay, "Promote failed", ex.Message);
            }
        });
    }

    private void CommitPromoteImportAndReplace(string assetPath, string targetPath, string alias, string fileName)
    {
        var beforeImports = ActiveLevel.Imports.ToArray();
        var addedImport = false;
        if (!ActiveLevel.Imports.Any(i => string.Equals(i.Alias, alias, StringComparison.Ordinal)))
        {
            var relImport = ActiveLevel.FolderPath is { } lf
                ? Path.GetRelativePath(lf, targetPath).Replace('\\', '/')
                : targetPath;
            ActiveLevel.Imports.Add(new LevelImport(relImport, alias));
            _runtime.InvalidateAssetResolver();
            addedImport = true;
        }

        var newRef = $"${alias}/{fileName}";
        var objChanges = new List<ObjectChange>();
        foreach (var obj in ActiveLevel.Objects.ToArray())
        {
            if (!string.Equals(obj.Mesh, assetPath, StringComparison.OrdinalIgnoreCase)) continue;
            var updated = obj with { Mesh = newRef };
            _runtime.UpdateObject(updated);
            objChanges.Add(new ObjectChange(obj.Id, obj, updated, _runtime.IndexOf(obj.Id)));
        }

        var undoOps = new List<IUndoCommand>();
        if (addedImport)
            undoOps.Add(new ImportsEditCommand(_runtime, $"Import library ${alias}", beforeImports, ActiveLevel.Imports.ToArray(), OnImportsApplied));
        if (objChanges.Count > 0)
            undoOps.Add(new ObjectsEditCommand(_runtime, $"Promote to ${alias}", objChanges));
        if (undoOps.Count == 1) _undo.Push(undoOps[0]);
        else if (undoOps.Count > 1) _undo.Push(new CompositeUndoCommand($"Promote '{fileName}' to ${alias}", undoOps));

        OnImportsApplied();
        SyncSelectionUi();
        _state.StatusMessage.Value = $"Promoted '{fileName}' to ${alias}";
    }

    private void ShowLibraryImportsDialog()
    {
        var lastSnapshot = ActiveLevel.Imports.ToArray();
        EditorDialogs.ShowLibraryImportsDialog(_ui, _overlay, ActiveLevel, ActiveLevel.FolderPath, () =>
        {
            var current = ActiveLevel.Imports.ToArray();
            _undo.Push(new ImportsEditCommand(_runtime, "Edit library imports", lastSnapshot, current, OnImportsApplied));
            lastSnapshot = current;
            _runtime.InvalidateAssetResolver();
            OnImportsApplied();
            _state.StatusMessage.Value = $"Library imports updated ({ActiveLevel.Imports.Count})";
        });
    }

    private void OnImportsApplied()
    {
        RefreshContentBrowser();
        SyncMarkersUi();
        SyncUndoAndChunksUi();
    }
}
