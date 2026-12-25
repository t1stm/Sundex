using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Panels;
using Sundex.Cook;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Scripting;

namespace Sundex.Editor;

// Content Browser: asset rows, 3D thumbnails, dragging assets into the level with a ghost preview, and asset actions.
public sealed partial class EditorScene
{
    private const string AssetRowPrefix = "asset:";

    private readonly HashSet<string> _thumbnailQueued = new(StringComparer.OrdinalIgnoreCase);
    private int _thumbnailsDirty;
    private string? _draggingAssetPath;
    private Vector2 _assetPressPos;
    private bool _assetDragActive;
    private Vector3 _ghostBoundsMin = new(-0.5f, 0f, -0.5f);
    private Vector3 _ghostBoundsMax = new(0.5f, 1.5f, 0.5f);
    private (Vector3 A, Vector3 B)[] _ghostEdges = [];

    private void WireContentBrowserCallbacks()
    {
        _state.OnContentFilterChanged = RefreshContentBrowser;
        _state.OnSelectContentAsset = SelectContentAsset;
        _state.OnRecookSelectedAsset = RecookSelectedAsset;
        _state.OnReplaceAllWithSelectedAsset = ReplaceAllWithSelectedAsset;
        _state.OnShowSelectedAssetUsages = ShowSelectedAssetUsages;
        _state.OnDeleteUnusedSelectedAsset = DeleteUnusedSelectedAsset;
    }

    private void RefreshContentBrowser()
    {
        var filter = _state.ContentSourceFilter.Peek;
        var search = _state.ContentSearch.Peek.Trim();
        var selected = _state.SelectedContentAsset.Peek;

        var allMeshes = _runtime.EnumerateAssets(CookedMesh.FileExtension, CookedMesh.LegacyFileExtension);
        var allPrefabs = _runtime.DiscoverPrefabs();
        var cacheRoot = _objects.GetAssetsRoot(ActiveLevel);

        var rows = new List<ContentAssetRow>();
        foreach (var path in allMeshes)
        {
            var isLocal = !path.StartsWith('$');
            if (filter == "local" && !isLocal) continue;
            if (filter == "imports" && isLocal) continue;
            if (filter is "prefabs" or "graphs") continue;
            var display = Path.GetFileNameWithoutExtension(path).Split('.')[0];
            if (search.Length > 0 && !display.Contains(search, StringComparison.OrdinalIgnoreCase)
                && !path.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            var source = isLocal ? "Local" : path.Split('/')[0];
            var thumbPath = ThumbnailRenderer.GetThumbnailPath(cacheRoot, path);
            var hasThumb = File.Exists(thumbPath);
            rows.Add(new ContentAssetRow(path, display, source, "mesh", path == selected, isLocal, hasThumb ? thumbPath : ""));
            if (!hasThumb) QueueThumbnail(path);
        }

        if (filter is "all" or "prefabs" or "local" or "imports")
        {
            foreach (var path in allPrefabs)
            {
                var isLocal = !path.StartsWith('$');
                if (filter == "local" && !isLocal) continue;
                if (filter == "imports" && isLocal) continue;
                var display = Path.GetFileNameWithoutExtension(path).Split('.')[0];
                if (search.Length > 0 && !display.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
                var source = isLocal ? "Prefab" : path.Split('/')[0];
                var thumbPath = ThumbnailRenderer.GetThumbnailPath(cacheRoot, path);
                var hasThumb = File.Exists(thumbPath);
                rows.Add(new ContentAssetRow(path, display, source, "prefab", path == selected, isLocal, hasThumb ? thumbPath : ""));
                if (!hasThumb) QueuePrefabThumbnail(path);
            }
        }

        if (filter is "all" or "local" or "graphs")
            foreach (var path in ActiveLevel.Graphs.Keys)
                if (path.Contains(search, StringComparison.OrdinalIgnoreCase))
                    rows.Add(new ContentAssetRow(path, GraphName(path), "Graph", "graph", path == selected, true));

        _state.ContentAssets.Value = rows;
    }

    private void QueueThumbnail(string assetPath)
    {
        var root = _objects.GetAssetsRoot(ActiveLevel);
        var key = $"{root}|{assetPath}";
        if (!_thumbnailQueued.Add(key)) return;
        byte[]? meshBytes = null;
        var texBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (_runtime.AssetExists(assetPath))
            {
                using var s = _runtime.OpenAsset(assetPath);
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                meshBytes = ms.ToArray();

                using var probeMs = new MemoryStream(meshBytes, writable: false);
                var mesh = CookedMesh.Read(probeMs);
                foreach (var mat in mesh.Materials)
                {
                    if (string.IsNullOrEmpty(mat.BaseColorTexture)) continue;
                    var unesc = Uri.UnescapeDataString(mat.BaseColorTexture);
                    var ktx = Path.ChangeExtension(unesc, ".ktx2");
                    foreach (var cand in (ReadOnlySpan<string>)[ktx, unesc])
                    {
                        if (texBytes.ContainsKey(cand)) break;
                        var resolved = ResolveSiblingAsset(assetPath, cand);
                        if (_runtime.AssetExists(resolved))
                        {
                            using var ts = _runtime.OpenAsset(resolved);
                            using var tms = new MemoryStream();
                            ts.CopyTo(tms);
                            texBytes[cand] = tms.ToArray();
                            break;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            return;
        }
        if (meshBytes is null) return;

        var bytesCopy = meshBytes;
        _ = Task.Run(() =>
        {
            try
            {
                ThumbnailRenderer.EnsureThumbnail(
                    root,
                    assetPath,
                    () => new MemoryStream(bytesCopy, writable: false),
                    rel => texBytes.TryGetValue(rel, out var b) ? new MemoryStream(b, writable: false) : null);
                Interlocked.Exchange(ref _thumbnailsDirty, 1);
            }
            catch
            {
                // Thumbnail generation is best-effort background caching.
            }
        });
    }

    private void QueuePrefabThumbnail(string prefabPath)
    {
        var root = _objects.GetAssetsRoot(ActiveLevel);
        var key = $"{root}|{prefabPath}";
        if (!_thumbnailQueued.Add(key)) return;

        var memberData = new List<(byte[] MeshBytes, Matrix4 LocalTransform, Dictionary<string, byte[]> Textures)>();
        try
        {
            var prefab = _runtime.LoadPrefab(prefabPath);
            foreach (var obj in prefab.Objects)
            {
                if (string.IsNullOrWhiteSpace(obj.Mesh) || !_runtime.AssetExists(obj.Mesh)) continue;
                using var s = _runtime.OpenAsset(obj.Mesh);
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                var meshBytes = ms.ToArray();
                var texBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                using var probe = new MemoryStream(meshBytes, writable: false);
                var m = CookedMesh.Read(probe);
                foreach (var mat in m.Materials)
                {
                    if (string.IsNullOrEmpty(mat.BaseColorTexture)) continue;
                    var unesc = Uri.UnescapeDataString(mat.BaseColorTexture);
                    var ktx = Path.ChangeExtension(unesc, ".ktx2");
                    var resolved = ResolveSiblingAsset(obj.Mesh, ktx);
                    if (_runtime.AssetExists(resolved))
                    {
                        using var ts = _runtime.OpenAsset(resolved);
                        using var tms = new MemoryStream();
                        ts.CopyTo(tms);
                        texBytes[ktx] = tms.ToArray();
                    }
                }
                var xform = Matrix4.CreateScale(obj.Scale)
                          * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(obj.Rotation.Z))
                          * Matrix4.CreateRotationX(MathHelper.DegreesToRadians(obj.Rotation.X))
                          * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(obj.Rotation.Y))
                          * Matrix4.CreateTranslation(obj.Position);
                memberData.Add((meshBytes, xform, texBytes));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            return;
        }
        if (memberData.Count == 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                var members = new List<(CookedMesh, Matrix4, Func<string, Stream?>?)>(memberData.Count);
                foreach (var (mb, xf, tb) in memberData)
                {
                    using var ms = new MemoryStream(mb, writable: false);
                    var mesh = CookedMesh.Read(ms);
                    var dict = tb;
                    members.Add((mesh, xf, rel => dict.TryGetValue(rel, out var b) ? new MemoryStream(b, writable: false) : null));
                }
                ThumbnailRenderer.EnsurePrefabThumbnail(root, prefabPath, members);
                Interlocked.Exchange(ref _thumbnailsDirty, 1);
            }
            catch
            {
                // Best-effort background thumbnail.
            }
        });
    }

    private static string ResolveSiblingAsset(string ownerAssetPath, string fileName)
    {
        var slash = ownerAssetPath.LastIndexOf('/');
        return slash >= 0 ? ownerAssetPath[..(slash + 1)] + fileName : fileName;
    }

    private void DrainPendingThumbnails()
    {
        if (Interlocked.Exchange(ref _thumbnailsDirty, 0) != 0)
            RefreshContentBrowser();
    }

    private void SelectContentAsset(string assetPath)
    {
        _state.SelectedContentAsset.Value = assetPath;
        var isPrefab = assetPath.EndsWith(LevelPrefab.FileExtension, StringComparison.OrdinalIgnoreCase);
        _state.SelectedContentIsLocal.Value = !assetPath.StartsWith('$');
        if (IsGraph(assetPath))
        {
            _state.SelectedContentKind.Value = "graph";
            OpenGraph(assetPath);
            RefreshContentBrowser();
            return;
        }
        _state.SelectedContentKind.Value = isPrefab ? "prefab" : "mesh";

        if (isPrefab)
        {
            _state.ActivePlacePrefab.Value = assetPath;
            _state.ActivePlaceMesh.Value = "";
        }
        else
        {
            _state.ActivePlaceMesh.Value = assetPath;
            _state.ActivePlacePrefab.Value = "";
        }
        _state.Tool.Value = EditorTool.Place;
        RefreshContentBrowser();
    }

    private static bool IsGraph(string assetPath) => assetPath.EndsWith(ScriptGraph.FileExtension, StringComparison.OrdinalIgnoreCase);

    private void ShowContentAssetContextMenu(Vector2 pointer, string assetPath)
    {
        if (IsGraph(assetPath))
        {
            ContextMenu.ShowAt(_ui, _overlay, pointer.X, pointer.Y, GraphMenu(assetPath));
            return;
        }
        var isLocal = !assetPath.StartsWith('$');
        var isPrefab = assetPath.EndsWith(LevelPrefab.FileExtension, StringComparison.OrdinalIgnoreCase);
        var items = new List<MenuItemSpec>
        {
            new("Show Usages in Scene", ShowSelectedAssetUsages),
            new("Replace Mesh on Selection's Asset", ReplaceAllWithSelectedAsset, Enabled: !isPrefab),
            MenuItemSpec.Separator,
            new("Re-cook from Source glTF/GLB", RecookSelectedAsset, Enabled: isLocal && !isPrefab),
            new("Promote to Shared Library...", PromoteSelectedAssetToLibrary, Enabled: isLocal),
            MenuItemSpec.Separator,
            new("Delete Unused Asset", DeleteUnusedSelectedAsset, Enabled: isLocal)
        };
        ContextMenu.ShowAt(_ui, _overlay, pointer.X, pointer.Y, items);
    }

    // Tracks mouse drags and right-click context menus on Content Browser items.
    private void TrackContentBrowserDrag(PointerInput mouseState, Vector2 pointer, bool overUi)
    {
        if (mouseState.IsButtonPressed(MouseButton.Right) && !HasOpenModal())
        {
            var key = RowAt(pointer);
            if (key is not null && key.StartsWith(AssetRowPrefix, StringComparison.Ordinal))
            {
                var assetPath = key[AssetRowPrefix.Length..];
                SelectContentAsset(assetPath);
                ShowContentAssetContextMenu(pointer, assetPath);
                return;
            }
        }

        if (mouseState.IsButtonPressed(MouseButton.Left))
        {
            var key = RowAt(pointer);
            if (key is not null && key.StartsWith(AssetRowPrefix, StringComparison.Ordinal))
            {
                _draggingAssetPath = key[AssetRowPrefix.Length..];
                _assetPressPos = pointer;
                _assetDragActive = false;
                LoadGhostBounds(_draggingAssetPath);
            }
            else
            {
                _draggingAssetPath = null;
                _assetDragActive = false;
            }
        }

        if (_draggingAssetPath is not null && mouseState.IsButtonDown(MouseButton.Left))
        {
            if (!_assetDragActive && (pointer - _assetPressPos).Length > ClickSlopPixels * 2f && !overUi)
                _assetDragActive = true;
        }

        if (_draggingAssetPath is not null && (!mouseState.IsButtonDown(MouseButton.Left) || mouseState.IsButtonReleased(MouseButton.Left)))
        {
            var dropped = _draggingAssetPath;
            var wasDragging = _assetDragActive;
            _draggingAssetPath = null;
            _assetDragActive = false;

            if (wasDragging && !overUi)
            {
                if (IsGraph(dropped)) DropGraph(dropped, pointer);
                else if (_hasCursorHit)
                {
                    var pos = SnapGhostPosition(_cursorHit);
                    if (dropped.EndsWith(LevelPrefab.FileExtension, StringComparison.OrdinalIgnoreCase))
                        PlacePrefabAt(dropped, pos);
                    else
                    {
                        _state.ActivePlaceMesh.Value = dropped;
                        _state.ActivePlacePrefab.Value = "";
                        PlaceActiveMeshAt(pos);
                    }
                }
            }
        }
    }

    private void LoadGhostBounds(string assetPath)
    {
        _ghostBoundsMin = new Vector3(-0.75f, 0f, -0.75f);
        _ghostBoundsMax = new Vector3(0.75f, 2f, 0.75f);
        _ghostEdges = [];
        if (assetPath.EndsWith(LevelPrefab.FileExtension, StringComparison.OrdinalIgnoreCase) || IsGraph(assetPath)) return;
        try
        {
            var asset = _runtime.LoadMesh(assetPath);
            _ghostBoundsMin = asset.BoundsMin;
            _ghostBoundsMax = asset.BoundsMax;

            // Sample up to 1,500 mesh edges for a crisp wireframe mesh preview during drag-and-drop.
            if (_runtime.AssetExists(assetPath))
            {
                using var s = _runtime.OpenAsset(assetPath);
                var mesh = CookedMesh.Read(s);
                var (subOff, subCnt) = mesh.Lods.Length > 0
                    ? ((int)mesh.Lods[0].SubmeshOffset, (int)mesh.Lods[0].SubmeshCount)
                    : (0, mesh.Submeshes.Length);
                var totalTris = 0;
                for (var si = subOff; si < subOff + subCnt; si++)
                    totalTris += (int)mesh.Submeshes[si].IndexCount / 3;
                var step = Math.Max(1, totalTris / 500);
                var edges = new List<(Vector3, Vector3)>(Math.Min(1500, totalTris * 3));
                var triIdx = 0;
                for (var si = subOff; si < subOff + subCnt && edges.Count < 1500; si++)
                {
                    var sub = mesh.Submeshes[si];
                    var start = (int)sub.IndexOffset;
                    var end = start + (int)sub.IndexCount;
                    for (var i = start; i + 2 < end && edges.Count < 1500; i += 3, triIdx++)
                    {
                        if (triIdx % step != 0) continue;
                        var p0 = mesh.DequantizePosition((int)mesh.Indices[i]);
                        var p1 = mesh.DequantizePosition((int)mesh.Indices[i + 1]);
                        var p2 = mesh.DequantizePosition((int)mesh.Indices[i + 2]);
                        edges.Add((p0, p1));
                        edges.Add((p1, p2));
                        edges.Add((p2, p0));
                    }
                }
                _ghostEdges = [.. edges];
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) { }
    }

    private Vector3 SnapGhostPosition(Vector3 hit)
    {
        if (!IsControlDown(_modifiers)) return hit;
        var gx = MathF.Round(hit.X / SnapSteps.Move) * SnapSteps.Move;
        var gz = MathF.Round(hit.Z / SnapSteps.Move) * SnapSteps.Move;
        return new Vector3(gx, _runtime.World.HeightAt(gx, gz, hit.Y + 0.5f), gz);
    }

    private void DrawDragDropGhost()
    {
        if (!_assetDragActive || !_hasCursorHit || _draggingAssetPath is null || IsGraph(_draggingAssetPath)) return;
        var pos = SnapGhostPosition(_cursorHit);
        var ghostWire = new Vector4(0.35f, 0.90f, 1.0f, 0.90f);
        var ghostFill = new Vector4(0.35f, 0.90f, 1.0f, 0.12f);
        var world = Matrix4.CreateTranslation(pos);
        if (_ghostEdges.Length > 0)
        {
            foreach (var (a, b) in _ghostEdges)
                _debug.Line(pos + a, pos + b, ghostWire, DebugDepth.Tested, 1.25f);
            _debug.WireBox(world, _ghostBoundsMin, _ghostBoundsMax, new Vector4(0.35f, 0.90f, 1.0f, 0.35f), DebugDepth.OnTop, 1.0f);
        }
        else
        {
            _debug.WireBox(world, _ghostBoundsMin, _ghostBoundsMax, ghostWire, DebugDepth.OnTop, 2.0f);
        }
        _debug.SolidBox(world, _ghostBoundsMin, _ghostBoundsMax, ghostFill, DebugDepth.Tested);
        _debug.Circle(pos + Vector3.UnitY * 0.05f, Vector3.UnitY, MathF.Max(0.6f, (_ghostBoundsMax - _ghostBoundsMin).Xz.Length * 0.5f),
            ghostWire, DebugDepth.OnTop, 1.5f);
    }

    private void RecookSelectedAsset()
    {
        var assetPath = _state.SelectedContentAsset.Peek;
        if (string.IsNullOrWhiteSpace(assetPath) || assetPath.StartsWith('$'))
        {
            _state.StatusMessage.Value = "Select a local cooked mesh to re-cook";
            return;
        }
        var root = _objects.GetAssetsRoot(ActiveLevel);
        var assetsDir = Path.Combine(root, LevelFile.AssetsDirName);
        var meshFile = Path.GetFileName(assetPath);
        var manifest = SceneCooker.ReadManifest(assetsDir);
        var entry = manifest.FirstOrDefault(m => string.Equals(m.Mesh, meshFile, StringComparison.OrdinalIgnoreCase));
        if (entry is null || !File.Exists(entry.Source))
        {
            _state.StatusMessage.Value = "Original glTF/GLB source not found in manifest";
            return;
        }

        ImportModelFile(entry.Source, newRelPath =>
        {
            if (!string.Equals(newRelPath, assetPath, StringComparison.OrdinalIgnoreCase))
                ReplaceMeshAcrossLevel(assetPath, newRelPath, "Re-cook mesh");
            RefreshContentBrowser();
        });
    }

    private void ReplaceAllWithSelectedAsset()
    {
        var newMesh = _state.SelectedContentAsset.Peek;
        if (string.IsNullOrWhiteSpace(newMesh) || newMesh.EndsWith(LevelPrefab.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            _state.StatusMessage.Value = "Select a mesh in the Content Browser to replace with";
            return;
        }
        if (ActiveObject is not { Mesh.Length: > 0 } active)
        {
            _state.StatusMessage.Value = "Select an object in the scene whose mesh you want to replace everywhere";
            return;
        }
        ReplaceMeshAcrossLevel(active.Mesh, newMesh, "Replace mesh across level");
    }

    private void ReplaceMeshAcrossLevel(string oldMesh, string newMesh, string description)
    {
        var changes = new List<ObjectChange>();
        foreach (var obj in ActiveLevel.Objects.ToArray())
        {
            if (!string.Equals(obj.Mesh, oldMesh, StringComparison.OrdinalIgnoreCase)) continue;
            var updated = obj with { Mesh = newMesh };
            _runtime.UpdateObject(updated);
            changes.Add(new ObjectChange(obj.Id, obj, updated, _runtime.IndexOf(obj.Id)));
        }
        if (changes.Count == 0)
        {
            _state.StatusMessage.Value = "No instances matched that mesh";
            return;
        }
        PushObjectChanges(description, changes);
        SyncSelectionUi();
        _state.StatusMessage.Value = $"Replaced mesh on {changes.Count} instance(s)";
    }

    private void ShowSelectedAssetUsages()
    {
        var assetPath = _state.SelectedContentAsset.Peek;
        if (string.IsNullOrWhiteSpace(assetPath)) return;
        var ids = ActiveLevel.Objects
            .Where(o => string.Equals(o.Mesh, assetPath, StringComparison.OrdinalIgnoreCase) || o.Graphs.Any(g => g.Graph == assetPath))
            .Select(o => o.Id)
            .ToList();
        if (ids.Count == 0)
        {
            _state.StatusMessage.Value = $"0 usages of '{Path.GetFileName(assetPath)}' in scene";
            return;
        }
        SetSelection(ids);
        FrameSelection();
        _state.StatusMessage.Value = $"Selected {ids.Count} usage(s) of '{Path.GetFileName(assetPath)}'";
    }

    private void DeleteUnusedSelectedAsset()
    {
        if (IsGraph(_state.SelectedContentAsset.Peek))
        {
            AskToDeleteGraph(_state.SelectedContentAsset.Peek);
            return;
        }
        _state.StatusMessage.Value = DeleteUnusedAsset(_state.SelectedContentAsset.Peek, out var isDeleted);
        if (isDeleted) _state.SelectedContentAsset.Value = "";
    }

    // Gives what to tell the user about it.
    private string DeleteUnusedAsset(string assetPath, out bool isDeleted)
    {
        isDeleted = false;
        if (string.IsNullOrWhiteSpace(assetPath) || assetPath.StartsWith('$')) return "Only level-local assets can be deleted";
        var usedByObj = ActiveLevel.Objects.Any(o => string.Equals(o.Mesh, assetPath, StringComparison.OrdinalIgnoreCase));
        var usedBySpline = ActiveLevel.Splines.Any(s => string.Equals(s.ScatterMesh, assetPath, StringComparison.OrdinalIgnoreCase));
        var usedByPrefab = ActiveLevel.PrefabInstances.Any(p => string.Equals(p.PrefabPath, assetPath, StringComparison.OrdinalIgnoreCase));
        var usedByEmitter = ActiveLevel.AudioEmitters.Any(e => string.Equals(e.Clip, assetPath, StringComparison.OrdinalIgnoreCase));
        var localAssets = Path.Combine(_objects.GetAssetsRoot(ActiveLevel), LevelFile.AssetsDirName);
        var usedAsTexture = assetPath.EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase) && Directory.Exists(localAssets)
            && CollectReferencedLocalTextures(localAssets, ActiveLevel).Contains(Path.GetFileName(assetPath));
        if (usedByObj || usedBySpline || usedByPrefab || usedByEmitter || usedAsTexture || IsInPrefab(assetPath)) return "Cannot delete: asset is still referenced in the level";

        var root = _objects.GetAssetsRoot(ActiveLevel);
        var full = LevelFile.ResolveAssetPath(root, assetPath);
        var candidateTextures = new List<string>();
        if (File.Exists(full) && (assetPath.EndsWith(CookedMesh.FileExtension, StringComparison.OrdinalIgnoreCase)
            || assetPath.EndsWith(CookedMesh.LegacyFileExtension, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var mesh = CookedMesh.Load(full);
                foreach (var mat in mesh.Materials)
                {
                    foreach (var uri in mat.Textures)
                    {
                        if (string.IsNullOrEmpty(uri)) continue;
                        candidateTextures.Add(Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2"));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { }
        }

        if (File.Exists(full))
            File.Delete(full);

        // Clean manifest entry and delete sibling KTX2 textures no longer referenced by any remaining mesh or material.
        var assetsDir = Path.Combine(root, LevelFile.AssetsDirName);
        var fileName = Path.GetFileName(assetPath);
        SceneCooker.RemoveFromManifest(assetsDir, fileName);

        var prunedTextures = 0;
        if (candidateTextures.Count > 0 && Directory.Exists(assetsDir))
        {
            var stillUsed = CollectReferencedLocalTextures(assetsDir, ActiveLevel);
            foreach (var texName in candidateTextures.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (stillUsed.Contains(texName)) continue;
                var texFull = Path.Combine(assetsDir, texName);
                if (File.Exists(texFull))
                {
                    File.Delete(texFull);
                    prunedTextures++;
                }
            }
        }

        isDeleted = true;
        RefreshLevelMeshesUi();
        RefreshContentBrowser();
        return prunedTextures > 0
            ? $"Deleted '{fileName}' and {prunedTextures} unused texture(s)"
            : $"Deleted unused asset '{fileName}'";
    }

    private bool IsInPrefab(string assetPath)
    {
        var folder = Path.Combine(_objects.GetAssetsRoot(ActiveLevel), LevelPrefab.PrefabsDirName);
        return Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any(file => File.ReadAllText(file).Contains($"\"{assetPath}\"", StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> CollectReferencedLocalTextures(string assetsDir, Level level)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mat in level.Materials.All)
        {
            if (mat.AlbedoTexture.Length > 0) used.Add(Path.GetFileName(mat.AlbedoTexture));
            if (mat.NormalTexture.Length > 0) used.Add(Path.GetFileName(mat.NormalTexture));
            if (mat.OrmTexture.Length > 0) used.Add(Path.GetFileName(mat.OrmTexture));
            if (mat.HeightTexture.Length > 0) used.Add(Path.GetFileName(mat.HeightTexture));
        }
        foreach (var texture in level.Decals.SelectMany(d => (string[])[d.AlbedoTexture, d.NormalTexture, d.OrmTexture]))
            if (texture.Length > 0) used.Add(Path.GetFileName(texture));
        foreach (var meshFile in Directory.EnumerateFiles(assetsDir, "*" + CookedMesh.FileExtension)
            .Concat(Directory.EnumerateFiles(assetsDir, "*" + CookedMesh.LegacyFileExtension)))
        {
            try
            {
                var mesh = CookedMesh.Load(meshFile);
                foreach (var mat in mesh.Materials)
                {
                    foreach (var uri in mat.Textures)
                    {
                        if (!string.IsNullOrEmpty(uri))
                            used.Add(Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2"));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { }
        }
        return used;
    }
}
