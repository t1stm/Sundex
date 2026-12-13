using System.Collections.Concurrent;
using OpenTK.Mathematics;
using Sundex.Cook;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D;

namespace Sundex.Editor;

/// <summary>
///     Manages live cooked 3D models in <see cref="Scene3DData" />: background glTF/GLB cooking, main-thread GPU
///     registration, multi-submesh instance tracking across swap-removes, ray-OBB picking, and RTGI cache invalidation.
/// </summary>
public sealed class ObjectManager : IDisposable
{
    public sealed class LiveObject(LevelObject data, LoadedMeshAsset asset, List<(bool Transparent, int InstanceIndex)> handles)
    {
        public LevelObject Data { get; set; } = data;
        public LoadedMeshAsset Asset { get; } = asset;
        public List<(bool Transparent, int InstanceIndex)> Handles { get; } = handles;
    }

    private readonly Dictionary<string, LoadedMeshAsset> _meshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Path, bool Srgb), GPUTexture?> _textureCache = [];
    private readonly List<LiveObject> _objects = [];
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    private string? _tempWorkspaceDir;

    public IReadOnlyList<LiveObject> Objects => _objects;

    /// <summary>Returns the level's folder if saved on disk, or a temporary staging folder for unsaved levels.</summary>
    public string GetAssetsRoot(Level level)
    {
        if (!string.IsNullOrWhiteSpace(level.FolderPath))
            return level.FolderPath;
        if (_tempWorkspaceDir is null)
        {
            _tempWorkspaceDir = Path.Combine(Path.GetTempPath(), "sundex-editor-unsaved-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_tempWorkspaceDir, LevelFile.AssetsDirName));
        }
        return _tempWorkspaceDir;
    }

    /// <summary>Copies any assets cooked into the unsaved staging folder into a newly saved level folder.</summary>
    public void CopyStagedAssetsTo(string destinationLevelFolder)
    {
        if (_tempWorkspaceDir is null) return;
        var srcAssets = Path.Combine(_tempWorkspaceDir, LevelFile.AssetsDirName);
        if (!Directory.Exists(srcAssets)) return;
        var dstAssets = Path.Combine(destinationLevelFolder, LevelFile.AssetsDirName);
        Directory.CreateDirectory(dstAssets);
        foreach (var file in Directory.EnumerateFiles(srcAssets, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(srcAssets, file);
            var dst = Path.Combine(dstAssets, rel);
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
                var cookedSxms = SceneCooker.CookModel(sourcePath, assetsDir);
                var relPath = Path.GetRelativePath(assetsRoot, cookedSxms).Replace('\\', '/');
                _mainThreadQueue.Enqueue(() => onReady(relPath));
            }
            catch (Exception ex)
            {
                _mainThreadQueue.Enqueue(() => onError(ex));
            }
        });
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
            foreach (var file in Directory.EnumerateFiles(assetsDir, "*.sxms", SearchOption.AllDirectories))
                meshes.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
        }
        foreach (var obj in level.Objects)
            if (!string.IsNullOrWhiteSpace(obj.Mesh))
                meshes.Add(obj.Mesh.Replace('\\', '/'));
        return [.. meshes];
    }

    public LoadedMeshAsset LoadOrReuseAsset(IGraphicsDevice device, Scene3DData scene, Level level, string relativeMeshPath)
    {
        var root = GetAssetsRoot(level);
        var fullPath = LevelFile.ResolveAssetPath(root, relativeMeshPath);
        if (_meshCache.TryGetValue(fullPath, out var cached))
            return cached;

        var asset = CookedSceneLoader.LoadMeshAsset(device, scene, fullPath, _textureCache);
        _meshCache[fullPath] = asset;
        return asset;
    }

    public int SpawnObject(IGraphicsDevice device, Scene3DData scene, ReferenceRenderer3D renderer, Level level, LevelObject obj, bool addToLevelList = true)
    {
        var asset = LoadOrReuseAsset(device, scene, level, obj.Mesh);
        var world = obj.BuildWorldMatrix();
        var handles = CookedSceneLoader.PlaceMeshAsset(scene, asset, in world);
        if (addToLevelList)
            level.Objects.Add(obj);
        _objects.Add(new LiveObject(obj, asset, handles));
        renderer.RtCache?.RequestClear();
        return _objects.Count - 1;
    }

    public void UpdateTransform(Scene3DData scene, ReferenceRenderer3D renderer, Level level, int index, LevelObject updated)
    {
        if ((uint)index >= (uint)_objects.Count) return;
        var live = _objects[index];
        live.Data = updated;
        level.Objects[index] = updated;
        var world = updated.BuildWorldMatrix();
        foreach (var (transparent, instIdx) in live.Handles)
        {
            var target = transparent ? scene.TransparentScene : scene.OpaqueScene;
            target.UpdateTransform(instIdx, in world);
        }
        renderer.RtCache?.RequestClear();
    }

    public LevelObject? RemoveObject(Scene3DData scene, ReferenceRenderer3D renderer, Level level, int index)
    {
        if ((uint)index >= (uint)_objects.Count) return null;
        var live = _objects[index];
        _objects.RemoveAt(index);
        level.Objects.RemoveAt(index);

        // Remove in reverse handle order and patch any swap-moved handles owned by remaining objects (or this object).
        for (var h = live.Handles.Count - 1; h >= 0; h--)
        {
            var (transparent, instIdx) = live.Handles[h];
            var target = transparent ? scene.TransparentScene : scene.OpaqueScene;
            var movedFrom = target.RemoveInstance(instIdx);
            if (movedFrom >= 0)
                PatchSwappedHandle(live, h, transparent, movedFrom, instIdx);
        }

        renderer.RtCache?.RequestClear();
        return live.Data;
    }

    public void ClearAll(Scene3DData scene, ReferenceRenderer3D renderer)
    {
        while (scene.OpaqueScene.InstanceCount > 0)
            scene.OpaqueScene.RemoveInstance(scene.OpaqueScene.InstanceCount - 1);
        while (scene.TransparentScene.InstanceCount > 0)
            scene.TransparentScene.RemoveInstance(scene.TransparentScene.InstanceCount - 1);
        _objects.Clear();
        renderer.RtCache?.RequestClear();
    }

    public void ReloadLevelObjects(IGraphicsDevice device, Scene3DData scene, ReferenceRenderer3D renderer, Level level)
    {
        ClearAll(scene, renderer);
        for (var i = 0; i < level.Objects.Count; i++)
        {
            var obj = level.Objects[i];
            try
            {
                SpawnObject(device, scene, renderer, level, obj, addToLevelList: false);
            }
            catch
            {
                // Keep loading remaining objects if one asset file is missing.
            }
        }
    }

    /// <summary>Ray-OBB picking against all placed objects using each asset's local AABB.</summary>
    public bool PickObject(Vector3 rayOrigin, Vector3 rayDir, out int hitIndex, out float hitDistance)
    {
        hitIndex = -1;
        hitDistance = float.MaxValue;

        for (var i = 0; i < _objects.Count; i++)
        {
            var live = _objects[i];
            var world = live.Data.BuildWorldMatrix();
            if (MathF.Abs(world.Determinant) < 1e-8f) continue;
            var inv = world.Inverted();

            var localOrigin = Vector3.TransformPosition(rayOrigin, inv);
            var localDir = Vector3.TransformNormal(rayDir, inv);
            if (!IntersectRayAabb(localOrigin, localDir, live.Asset.BoundsMin, live.Asset.BoundsMax, out var tLocal))
                continue;

            var hitWorld = Vector3.TransformPosition(localOrigin + localDir * tLocal, world);
            var dist = (hitWorld - rayOrigin).Length;
            if (dist < hitDistance)
            {
                hitDistance = dist;
                hitIndex = i;
            }
        }

        return hitIndex >= 0;
    }

    private void PatchSwappedHandle(LiveObject removing, int remainingLimit, bool transparent, int oldIdx, int newIdx)
    {
        // Check remaining un-removed handles on the object currently being deleted.
        for (var k = 0; k < remainingLimit; k++)
        {
            if (removing.Handles[k].Transparent == transparent && removing.Handles[k].InstanceIndex == oldIdx)
            {
                removing.Handles[k] = (transparent, newIdx);
                return;
            }
        }
        // Check all surviving live objects.
        for (var i = 0; i < _objects.Count; i++)
        {
            var handles = _objects[i].Handles;
            for (var k = 0; k < handles.Count; k++)
            {
                if (handles[k].Transparent == transparent && handles[k].InstanceIndex == oldIdx)
                {
                    handles[k] = (transparent, newIdx);
                    return;
                }
            }
        }
    }

    private static bool IntersectRayAabb(Vector3 origin, Vector3 dir, Vector3 min, Vector3 max, out float tHit)
    {
        var tMin = 0f;
        var tMax = float.MaxValue;

        for (var axis = 0; axis < 3; axis++)
        {
            var o = axis == 0 ? origin.X : axis == 1 ? origin.Y : origin.Z;
            var d = axis == 0 ? dir.X : axis == 1 ? dir.Y : dir.Z;
            var bMin = axis == 0 ? min.X : axis == 1 ? min.Y : min.Z;
            var bMax = axis == 0 ? max.X : axis == 1 ? max.Y : max.Z;

            if (MathF.Abs(d) < 1e-8f)
            {
                if (o < bMin || o > bMax)
                {
                    tHit = 0f;
                    return false;
                }
            }
            else
            {
                var invD = 1f / d;
                var t1 = (bMin - o) * invD;
                var t2 = (bMax - o) * invD;
                if (t1 > t2) (t1, t2) = (t2, t1);
                tMin = MathF.Max(tMin, t1);
                tMax = MathF.Min(tMax, t2);
                if (tMin > tMax)
                {
                    tHit = 0f;
                    return false;
                }
            }
        }

        tHit = tMin;
        return tMax >= 0f;
    }

    public void Dispose()
    {
        if (_tempWorkspaceDir is not null && Directory.Exists(_tempWorkspaceDir))
        {
            try { Directory.Delete(_tempWorkspaceDir, recursive: true); }
            catch { /* ignore temp cleanup */ }
        }
    }
}
