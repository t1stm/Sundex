using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>How a <see cref="LevelRuntime" /> builds its world.</summary>
public sealed class LevelRuntimeOptions
{
    public bool EnableGrass { get; init; } = true;
    public VistaFeatures VistaFeatures { get; init; } = VistaFeatures.All;

    /// <summary>Folders an import path is looked up in when it isn't inside the level folder, such as a game's shared assets.</summary>
    public IReadOnlyList<string> AssetSearchPaths { get; init; } = [];

    /// <summary>The first <see cref="LevelRuntime.StagingFolder" />.</summary>
    public string? StagingFolder { get; init; }

    /// <summary>Whether the runtime keeps a <see cref="LevelPhysics" /> of the level's ground, trees and colliders.</summary>
    public bool EnablePhysics { get; init; }

    /// <summary>Watches the level folder and imported library folders and reloads saved edits in-place.</summary>
    public bool EnableHotReload { get; init; }

    /// <summary>
    ///     When positive, streams <c>chunks.snx.bin</c> v2 chunks on demand within this radius (meters) around the
    ///     camera during <see cref="LevelRuntime.PrepareFrame" /> instead of loading every chunk upfront.
    /// </summary>
    public float StreamChunksRadius { get; init; }

    /// <summary>
    ///     Distance (meters) beyond which streamed chunks are unloaded. Defaults to <see cref="StreamChunksRadius" /> + 64 m
    ///     when not greater than the load radius.
    /// </summary>
    public float StreamChunksUnloadRadius { get; init; }
}

/// <summary>Issues detected for a <see cref="LevelSpawn" />.</summary>
[Flags]
public enum SpawnIssues : byte
{
    None = 0,
    OutsideVoidBounds = 1 << 0,
    OutOfHeightRange = 1 << 1,
    IntersectingMesh = 1 << 2
}

/// <summary>Validation report for a <see cref="LevelSpawn" />.</summary>
public readonly record struct SpawnValidation(SpawnIssues Issues, string Summary)
{
    public bool IsValid => Issues == SpawnIssues.None;
}

/// <summary>A placed object as a <see cref="LevelRuntime" /> draws it.</summary>
public sealed class LevelObjectRuntime
{
    internal LevelObjectRuntime(LevelObject data, LoadedMeshAsset? asset, string? loadError)
    {
        Data = data;
        Asset = asset;
        LoadError = loadError;
        WorldMatrix = data.BuildWorldMatrix();
    }

    public Guid Id => Data.Id;
    public LevelObject Data { get; internal set; }
    public Matrix4 WorldMatrix { get; internal set; }

    /// <summary>The object's mesh, or null when it failed to load (see <see cref="LoadError" />); such an object draws nothing.</summary>
    public LoadedMeshAsset? Asset { get; }

    public string? LoadError { get; }

    /// <summary>Whether the object is hidden from rendering and collision.</summary>
    public bool Hidden { get; internal set; }

    internal List<(bool Transparent, int InstanceIndex)> Handles { get; } = [];
}

/// <summary>
///     A level as a game or the editor runs it: its <see cref="Landscape.World" />, the <see cref="Scene3DData" /> that
///     draws it, its placed objects, and its environment on a <see cref="Landscape.DayNight" /> clock. Every change to
///     the objects goes through here so the scene stays in step with <see cref="Level" />. Call it from the render
///     thread.
/// </summary>
public sealed class LevelRuntime : IDisposable
{
    private readonly IGraphicsDevice _device;
    private readonly ReferenceRenderer3D _renderer;
    private readonly LevelRuntimeOptions _options;
    private readonly MeshPoolMark _baseMeshes;
    private readonly int _baseMaterials;
    private readonly List<LevelObjectRuntime> _objects = [];
    private readonly Dictionary<Guid, LevelObjectRuntime> _byId = [];
    // Which object owns each scene instance, so a swap-remove can fix up the instance it moved.
    private readonly Dictionary<(bool Transparent, int InstanceIndex), (LevelObjectRuntime Owner, int Handle)> _owners = [];
    private readonly Dictionary<string, LoadedMeshAsset> _meshes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sharedLibraryKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Path, bool Srgb), GPUTexture?> _textures = [];
    private readonly List<LevelVolume> _activeCameraVolumes = [];
    private LevelAssetResolver? _resolver;
    private LevelWatcher? _watcher;
    private LevelChunkStore? _chunkStore;
    private Vector2 _lastStreamPos = new(float.NaN, float.NaN);
    private bool _lightsDirty = true;
    private float _lastLightEvalTime = float.NaN;
    private float _lastLightEvalSunAlt = float.NaN;
    private bool _hadPostExposureOverride;
    private float _savedExposure = 1f;

    public LevelRuntime(IGraphicsDevice device, ShaderPool shaders, ReferenceRenderer3D renderer, Level level,
        LevelRuntimeOptions? options = null)
    {
        _device = device;
        _renderer = renderer;
        _options = options ?? new LevelRuntimeOptions();
        StagingFolder = _options.StagingFolder;
        Level = level;
        World = new World(level, _options.VistaFeatures);
        Scene = World.CreateSceneData(device, shaders, _options.EnableGrass);
        if (World.GpuTerrain is { } gpuTerrain)
            gpuTerrain.LevelGpu.MaterialTextureResolver = ResolveMaterialTextures;
        _baseMeshes = Scene.MeshPool.Mark();
        _baseMaterials = Scene.Materials.Count;
        if (_options.EnablePhysics) Physics = new LevelPhysics(World, OpenAsset, ResolveAsset);
        SpawnLevelObjects();
        SyncVolumes();
        ApplyEnvironment();
        SetupChunkStreaming();
        SetupWatcher();
    }

    /// <summary>Loads the level folder or <c>.snx.lvl</c> archive at <paramref name="path" /> and builds it.</summary>
    public static LevelRuntime Open(IGraphicsDevice device, ShaderPool shaders, ReferenceRenderer3D renderer,
        string path, LevelRuntimeOptions? options = null) =>
        new(device, shaders, renderer, LevelFile.Load(path, loadChunks: !(options?.StreamChunksRadius > 0f)), options);

    /// <summary>An infinite Forest level of <paramref name="seed" /> with nothing placed, spawning where the generator does.</summary>
    public static LevelRuntime CreateProcedural(IGraphicsDevice device, ShaderPool shaders,
        ReferenceRenderer3D renderer, int seed, LevelRuntimeOptions? options = null) =>
        new(device, shaders, renderer, CreateProceduralLevel(seed), options);

    /// <summary>The level <see cref="CreateProcedural" /> builds.</summary>
    public static Level CreateProceduralLevel(int seed, string name = "Forest") => new()
    {
        Name = name,
        Generator = LevelGenerator.Forest,
        Seed = seed,
        Spawn = new LevelSpawn(new World(seed).SpawnPosition)
    };

    public Level Level { get; private set; }
    public World World { get; }
    public Scene3DData Scene { get; }
    public DayNight DayNight { get; } = new();
    public IReadOnlyList<LevelObjectRuntime> Objects => _objects;

    /// <summary>The level's collision, when <see cref="LevelRuntimeOptions.EnablePhysics" /> is set. Call its Update each frame.</summary>
    public LevelPhysics? Physics { get; }

    /// <summary>Where assets of a level that isn't saved yet are kept; ignored once the level has a folder.</summary>
    public string? StagingFolder { get; set; }

    /// <summary>The folder the level's own assets resolve in: its folder, else <see cref="StagingFolder" />.</summary>
    public string? AssetsRoot => Level.FolderPath ?? StagingFolder;

    /// <summary>Number of live hot-reloads applied since this runtime was opened.</summary>
    public int HotReloadCount { get; private set; }

    /// <summary>Total chunks in the backing v2 chunk store when streaming is active, or <see cref="Level.ChunkCount" /> otherwise.</summary>
    public int StreamedChunkTotal => _chunkStore?.TotalChunkCount ?? Level.ChunkCount;

    /// <summary>Raised on the render thread after <see cref="ReloadFromDiskInPlace" /> finishes applying edits.</summary>
    public event Action? OnHotReloaded;

    /// <summary>Drops the cached <see cref="LevelAssetResolver" /> after changing <see cref="Level.Imports" /> or folder paths.</summary>
    public void InvalidateAssetResolver()
    {
        _resolver?.Dispose();
        _resolver = null;
    }

    /// <summary>Bindless textures the level's meshes hold.</summary>
    public int TextureCount
    {
        get
        {
            var count = 0;
            foreach (var texture in _textures.Values)
                if (texture is not null) count++;
            return count;
        }
    }

    /// <summary>Replaces the level with <paramref name="level" />, reusing shared library GPU assets when possible and freeing local meshes and textures.</summary>
    public void SwitchLevel(Level level)
    {
        var keepShared = _meshes.Count > 0
            && _meshes.Count == _sharedLibraryKeys.Count
            && level.Imports.Count > 0
            && level.Objects.Any(o => o.Mesh.StartsWith('$'));
        ClearObjects(keepSharedLibraries: keepShared);
        InvalidateAssetResolver();
        _chunkStore?.Dispose();
        _chunkStore = null;
        _watcher?.Dispose();
        _watcher = null;
        Level = level;
        World.SetLevel(level);
        SpawnLevelObjects();
        SyncVolumes();
        _lightsDirty = true;
        ApplyEnvironment();
        SetupChunkStreaming();
        SetupWatcher();
        _renderer.ResetTemporalHistory();
    }

    /// <summary>Puts the world, sun, sky, wind, haze, clouds, and tonemapper at <see cref="Level" />'s environment.</summary>
    public void ApplyEnvironment()
    {
        var env = Level.Environment;
        World.Season = env.Season;
        World.Weather = env.Weather;
        DayNight.TimeOfDay = env.Time;
        DayNight.Year = env.Year;
        DayNight.DayLengthMinutes = env.DayLengthMinutes;
        DayNight.MoonAge = Ephemeris.MoonAgeOn(Ephemeris.Day(DayNight.Year, World.Season, DayNight.TimeOfDay));

        var windAngle = MathHelper.DegreesToRadians(env.WindDirectionDeg);
        var windStrength = Math.Clamp(env.WindStrength, 0f, 5f);
        if (World.WindField is { } wind)
        {
            wind.WindDirectionDegrees = env.WindDirectionDeg;
            wind.WindStrength = windStrength;
        }

        _renderer.Atmosphere.CloudWindVelocity = new Vector2(MathF.Cos(windAngle), MathF.Sin(windAngle)) * (25f * windStrength);
        _renderer.Atmosphere.HazeDensity = Math.Clamp(env.HazeDensity, 0f, 0.05f);
        _renderer.Atmosphere.HazeHeightFalloff = Math.Clamp(env.HazeHeightFalloff, 0.001f, 1f);
        _renderer.Atmosphere.CloudCoverage = Math.Clamp(env.CloudCoverage, 0f, 1f);
        _renderer.Tonemapper = env.Tonemapper;

        _lightsDirty = true;
        Update(0f);
    }

    /// <summary>Advances the day-night clock by <paramref name="dt" /> seconds, plus <paramref name="scrubHours" />, and polls hot reload.</summary>
    public void Update(float dt, float scrubHours = 0f)
    {
        if (_watcher is not null && _watcher.ConsumePendingReload() && Level.FolderPath is { } folder)
        {
            try
            {
                ReloadFromDiskInPlace(folder);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _renderer.Logger?.Warning("Hot-reload skipped for '{Folder}': {Error}", folder, ex.Message);
            }
        }
        DayNight.Update(dt, scrubHours, World, Scene.Lights, _renderer.Atmosphere);
        Scene.Lights.AmbientGround = Seasons.AmbientGroundColor(World.Season);
        SyncLightsIfNeeded();
    }

    /// <summary>
    ///     Reloads modified chunks, materials, environment, lights, volumes, splines, and object transforms from disk
    ///     in-place without tearing down unchanged GPU assets or losing player position.
    /// </summary>
    public void ReloadFromDiskInPlace(string folderOrArchivePath)
    {
        var streaming = _options.StreamChunksRadius > 0f;
        if (streaming)
        {
            _chunkStore?.Dispose();
            _chunkStore = null;
        }
        var updated = LevelFile.Load(folderOrArchivePath, loadChunks: !streaming);

        // 1. Structural / global metadata
        Level.Name = updated.Name;
        Level.Author = updated.Author;
        Level.Description = updated.Description;
        Level.HeightRange = updated.HeightRange;
        var structureChanged = Level.Bounds != updated.Bounds || Level.Outside != updated.Outside
                               || Level.Generator != updated.Generator || Level.Seed != updated.Seed;
        Level.Bounds = updated.Bounds;
        Level.Outside = updated.Outside;
        Level.Generator = updated.Generator;
        Level.Seed = updated.Seed;

        if (!Level.Imports.SequenceEqual(updated.Imports))
        {
            Level.Imports.Clear();
            Level.Imports.AddRange(updated.Imports);
            InvalidateAssetResolver();
        }

        // 2. Materials & TreeBark
        var matChanged = false;
        var vegChanged = false;
        var barkChanged = false;
        for (var i = 0; i < 3; i++)
        {
            if (Level.TreeBark[i] != updated.TreeBark[i])
            {
                Level.TreeBark[i] = updated.TreeBark[i];
                barkChanged = true;
            }
        }
        var updatedMatIds = new HashSet<byte>();
        foreach (var mat in updated.Materials.CustomMaterials)
        {
            updatedMatIds.Add(mat.Id);
            var existing = Level.Materials[mat.Id];
            if (existing != mat)
            {
                Level.Materials.Set(mat);
                matChanged = true;
                if (existing is null || existing.Variant != mat.Variant || existing.Grass != mat.Grass || existing.Trees != mat.Trees)
                    vegChanged = true;
            }
        }
        foreach (var existing in Level.Materials.CustomMaterials.ToArray())
        {
            if (!updatedMatIds.Contains(existing.Id))
            {
                Level.Materials.RemoveCustom(existing.Id);
                matChanged = true;
                vegChanged = true;
            }
        }
        if (matChanged || barkChanged)
            Level.NotifyMaterialChanged(vegChanged, barkChanged);

        // 3. Diff edited chunks (only changed/added/removed chunks touch the GPU!)
        if (streaming)
        {
            foreach (var oldChunk in Level.Chunks.ToArray())
                Level.TrySetChunk(oldChunk.Coord, null, heightChanged: true, surfaceChanged: true);
            var prevPos = _lastStreamPos;
            SetupChunkStreaming();
            if (float.IsFinite(prevPos.X))
                StreamChunksAround(prevPos, force: true);
        }
        else
        {
            var seenChunks = new HashSet<Vector2i>();
            foreach (var newChunk in updated.Chunks)
            {
                seenChunks.Add(newChunk.Coord);
                var oldChunk = Level.TryGetChunk(newChunk.Coord);
                if (oldChunk is null || !ChunksEqual(oldChunk, newChunk))
                    Level.TrySetChunk(newChunk.Coord, newChunk, heightChanged: true, surfaceChanged: true);
            }
            foreach (var oldChunk in Level.Chunks.ToArray())
            {
                if (!seenChunks.Contains(oldChunk.Coord))
                    Level.TrySetChunk(oldChunk.Coord, null, heightChanged: true, surfaceChanged: true);
            }
        }

        if (structureChanged)
            Level.NotifyStructureChanged();

        // 4. Spawns, Splines, Exclusions, PrefabInstances
        Level.Spawns.Clear();
        Level.Spawns.AddRange(updated.Spawns);
        Level.Splines.Clear();
        Level.Splines.AddRange(updated.Splines);
        Level.PrefabInstances.Clear();
        Level.PrefabInstances.AddRange(updated.PrefabInstances);
        Level.VegetationExclusions.Clear();
        Level.VegetationExclusions.AddRange(updated.VegetationExclusions);
        Level.NotifyExclusionsChanged();

        // 5. Diff Objects by ID (preserves existing GPU meshes/handles when only transform or metadata changed)
        var targetObjIds = new HashSet<Guid>(updated.Objects.Select(o => o.Id));
        foreach (var existing in _objects.ToArray())
        {
            if (!targetObjIds.Contains(existing.Id))
                RemoveObject(existing.Id, out _);
        }
        foreach (var obj in updated.Objects)
        {
            var existing = FindObject(obj.Id);
            if (existing is null) AddObject(obj);
            else if (existing.Data != obj) UpdateObject(obj);
        }

        // 6. Diff Lights
        Level.Lights.Clear();
        Level.Lights.AddRange(updated.Lights);
        _lightsDirty = true;
        SyncLights();

        // 7. Diff Volumes
        var targetVolIds = new HashSet<Guid>(updated.Volumes.Select(v => v.Id));
        foreach (var existing in Level.Volumes.ToArray())
        {
            if (!targetVolIds.Contains(existing.Id))
                RemoveVolume(existing.Id, out _);
        }
        foreach (var vol in updated.Volumes)
        {
            var existing = Level.FindVolume(vol.Id);
            if (existing is null) AddVolume(vol);
            else if (existing != vol) UpdateVolume(vol);
        }

        // 8. Environment
        Level.Environment = updated.Environment;
        ApplyEnvironment();

        HotReloadCount++;
        OnHotReloaded?.Invoke();
    }

    private static bool ChunksEqual(LevelChunk a, LevelChunk b) =>
        a.HeightDelta.SequenceEqual(b.HeightDelta) && a.Surface.SequenceEqual(b.Surface);

    private void SetupChunkStreaming()
    {
        _chunkStore?.Dispose();
        _chunkStore = null;
        _lastStreamPos = new Vector2(float.NaN, float.NaN);
        if (_options.StreamChunksRadius <= 0f) return;
        _chunkStore = LevelFile.OpenChunkStore(Level);
    }

    private void StreamChunksAround(Vector2 posXz, bool force = false)
    {
        if (_chunkStore is null || _options.StreamChunksRadius <= 0f) return;
        if (!force && float.IsFinite(_lastStreamPos.X) && (posXz - _lastStreamPos).LengthSquared < 16f * 16f)
            return;

        var loadR = _options.StreamChunksRadius;
        var unloadR = _options.StreamChunksUnloadRadius > loadR
            ? _options.StreamChunksUnloadRadius
            : loadR + 64f;
        _chunkStore.StreamInto(Level, posXz, loadR, unloadR);
        _lastStreamPos = posXz;
    }

    private void SetupWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
        if (!_options.EnableHotReload || Level.ArchivePath is not null || string.IsNullOrWhiteSpace(Level.FolderPath))
            return;

        var importDirs = new List<string>();
        foreach (var imp in Level.Imports)
        {
            if (imp.Path.EndsWith(LevelAssetResolver.PackedLibraryExtension, StringComparison.OrdinalIgnoreCase)) continue;
            var candidate = Path.GetFullPath(Path.Combine(Level.FolderPath, imp.Path));
            if (Directory.Exists(candidate)) importDirs.Add(candidate);
        }
        _watcher = new LevelWatcher(Level.FolderPath, importDirs);
    }

    /// <summary>Readies the world for drawing a frame from <paramref name="cameraPosition" />. Call it before rendering.</summary>
    public void PrepareFrame(Vector3 cameraPosition)
    {
        StreamChunksAround(cameraPosition.Xz);
        World.BeginVistaFrame(_options.VistaFeatures, cameraPosition);
        var baseAltitude = World.ValleyBaselineAt(cameraPosition.Xz);
        _renderer.Atmosphere.ValleyHaze = (World.FrameFeatures & VistaFeatures.ValleyHaze) != 0
            ? new Vector4(0.00052f, 1f / 28f, baseAltitude, 0.44f)
            : Vector4.Zero;

        // Apply localized Fog volume haze density when the camera sits inside one, restoring base density outside.
        var baseHaze = Math.Clamp(Level.Environment.HazeDensity, 0f, 0.05f);
        var extraHaze = 0f;
        _activeCameraVolumes.Clear();
        QueryVolumesContaining(cameraPosition, _activeCameraVolumes, LevelVolumeKind.Fog);
        foreach (var fog in _activeCameraVolumes)
            extraHaze += fog.TryGetFloat("density", out var d) ? MathF.Max(0f, d) : 0.004f;
        _renderer.Atmosphere.HazeDensity = Math.Clamp(baseHaze + extraHaze, 0f, 0.05f);

        // Apply localized PostProcess volume overrides (tonemapper / exposure) when camera enters one, restoring defaults outside.
        var targetTonemapper = Level.Environment.Tonemapper;
        float? targetExposure = null;
        _activeCameraVolumes.Clear();
        QueryVolumesContaining(cameraPosition, _activeCameraVolumes, LevelVolumeKind.PostProcess);
        foreach (var post in _activeCameraVolumes)
        {
            if (post.TryGetString("tonemapper", out var tmName) && Enum.TryParse<Tonemapper>(tmName, ignoreCase: true, out var tm))
                targetTonemapper = tm;
            if (post.TryGetFloat("exposure", out var exp) && float.IsFinite(exp))
                targetExposure = Math.Clamp(exp, -8f, 8f);
        }
        _renderer.Tonemapper = targetTonemapper;
        if (targetExposure is { } ev)
        {
            if (!_hadPostExposureOverride) _savedExposure = _renderer.Exposure;
            _renderer.Exposure = MathF.Pow(2f, ev);
        }
        else if (_hadPostExposureOverride)
        {
            _renderer.Exposure = _savedExposure;
        }
        _hadPostExposureOverride = targetExposure.HasValue;

        Scene.SunShadowHeight = Scene.Lights.SunIntensity > 0f
            ? World.GpuTerrain?.GetSunShadowHeight(cameraPosition.Xz, -Scene.Lights.SunDirection)
            : null;
    }

    /// <summary>Rebuilds <see cref="Scene3DData.Lights" /> from <see cref="Level.Lights" /> for the current sun/clock state.</summary>
    public void SyncLights()
    {
        var sunAlt = Ephemeris.Altitude(DayNight.Sky.TowardSun);
        var timeOfDay = DayNight.TimeOfDay;
        Scene.Lights.Clear();
        foreach (var light in Level.Lights)
        {
            var intensity = light.EvaluateIntensity(timeOfDay, sunAlt);
            if (intensity <= 1e-4f || light.Radius <= 1e-4f) continue;
            if (light.Type == LevelLightType.Spot)
            {
                Scene.Lights.AddSpotLight(light.Position, light.Direction, light.Radius, light.Color, intensity,
                    light.InnerConeDegrees, light.OuterConeDegrees);
            }
            else
            {
                Scene.Lights.AddPointLight(light.Position, light.Radius, light.Color, intensity);
            }
        }
        _lightsDirty = false;
        _lastLightEvalTime = timeOfDay;
        _lastLightEvalSunAlt = sunAlt;
    }

    private void SyncLightsIfNeeded()
    {
        if (!_lightsDirty)
        {
            var sunAlt = Ephemeris.Altitude(DayNight.Sky.TowardSun);
            var hasDynamic = false;
            foreach (var l in Level.Lights)
            {
                if (l.NightOnly || l.TimeCurve.HasValue)
                {
                    hasDynamic = true;
                    break;
                }
            }
            if (!hasDynamic) return;
            if (MathF.Abs(sunAlt - _lastLightEvalSunAlt) < 0.02f && MathF.Abs(DayNight.TimeOfDay - _lastLightEvalTime) < 0.005f)
                return;
        }
        SyncLights();
    }

    public void AddLight(LevelLight light, int index = -1)
    {
        if (Level.FindLight(light.Id) is not null)
            throw new InvalidOperationException($"The level already has a light with ID {light.Id}.");
        if (index < 0 || index > Level.Lights.Count) index = Level.Lights.Count;
        Level.Lights.Insert(index, light);
        _lightsDirty = true;
        SyncLights();
        _renderer.RtCache?.RequestClear();
    }

    public void UpdateLight(LevelLight updated)
    {
        var index = Level.Lights.FindIndex(l => l.Id == updated.Id);
        if (index < 0) throw new KeyNotFoundException($"No light with ID {updated.Id}.");
        Level.Lights[index] = updated;
        _lightsDirty = true;
        SyncLights();
        _renderer.RtCache?.RequestClear();
    }

    public LevelLight? RemoveLight(Guid id, out int index)
    {
        index = Level.Lights.FindIndex(l => l.Id == id);
        if (index < 0) return null;
        var removed = Level.Lights[index];
        Level.Lights.RemoveAt(index);
        _lightsDirty = true;
        SyncLights();
        _renderer.RtCache?.RequestClear();
        return removed;
    }

    public void AddVolume(LevelVolume volume, int index = -1)
    {
        if (Level.FindVolume(volume.Id) is not null)
            throw new InvalidOperationException($"The level already has a volume with ID {volume.Id}.");
        if (index < 0 || index > Level.Volumes.Count) index = Level.Volumes.Count;
        Level.Volumes.Insert(index, volume);
        Physics?.AddVolume(volume);
        SyncVolumeExclusions();
    }

    public void UpdateVolume(LevelVolume updated)
    {
        var index = Level.Volumes.FindIndex(v => v.Id == updated.Id);
        if (index < 0) throw new KeyNotFoundException($"No volume with ID {updated.Id}.");
        Level.Volumes[index] = updated;
        Physics?.UpdateVolume(updated);
        SyncVolumeExclusions();
    }

    public LevelVolume? RemoveVolume(Guid id, out int index)
    {
        index = Level.Volumes.FindIndex(v => v.Id == id);
        if (index < 0) return null;
        var removed = Level.Volumes[index];
        Level.Volumes.RemoveAt(index);
        Physics?.RemoveVolume(id);
        SyncVolumeExclusions();
        return removed;
    }

    /// <summary>Appends every <see cref="LevelVolume" /> containing <paramref name="worldPoint" /> to <paramref name="results" />.</summary>
    public void QueryVolumesContaining(Vector3 worldPoint, List<LevelVolume> results, LevelVolumeKind? kind = null)
    {
        foreach (var volume in Level.Volumes)
        {
            if (kind is { } k && volume.Kind != k) continue;
            if (volume.Contains(worldPoint))
                results.Add(volume);
        }
    }

    /// <summary>Checks whether <paramref name="spawn" /> is clear of void bounds, height limits, and placed meshes.</summary>
    public SpawnValidation ValidateSpawn(LevelSpawn spawn)
    {
        var issues = SpawnIssues.None;
        var reasons = new List<string>(3);

        if (Level.IsOutsideVoid(spawn.Position.X, spawn.Position.Y))
        {
            issues |= SpawnIssues.OutsideVoidBounds;
            reasons.Add("outside void bounds");
        }

        var ground = World.HeightAt(spawn.Position.X, spawn.Position.Y);
        if (!float.IsFinite(ground) || ground < Level.HeightRange.Min || ground > Level.HeightRange.Max)
        {
            issues |= SpawnIssues.OutOfHeightRange;
            reasons.Add("outside height range");
        }

        // Player capsule bounding box at spawn feet: radius 0.35 m, height 0.1..1.8 m.
        var capMin = new Vector3(spawn.Position.X - 0.35f, ground + 0.1f, spawn.Position.Y - 0.35f);
        var capMax = new Vector3(spawn.Position.X + 0.35f, ground + 1.8f, spawn.Position.Y + 0.35f);
        foreach (var live in _objects)
        {
            if (live.Hidden || live.Asset is not { } asset) continue;
            var objMin = new Vector3(float.MaxValue);
            var objMax = new Vector3(float.MinValue);
            for (var i = 0; i < 8; i++)
            {
                var c = new Vector3(
                    (i & 1) == 0 ? asset.BoundsMin.X : asset.BoundsMax.X,
                    (i & 2) == 0 ? asset.BoundsMin.Y : asset.BoundsMax.Y,
                    (i & 4) == 0 ? asset.BoundsMin.Z : asset.BoundsMax.Z);
                var w = Vector3.TransformPosition(c, live.WorldMatrix);
                objMin = Vector3.ComponentMin(objMin, w);
                objMax = Vector3.ComponentMax(objMax, w);
            }
            if (capMax.X >= objMin.X && capMin.X <= objMax.X
                && capMax.Y >= objMin.Y && capMin.Y <= objMax.Y
                && capMax.Z >= objMin.Z && capMin.Z <= objMax.Z)
            {
                issues |= SpawnIssues.IntersectingMesh;
                reasons.Add($"intersects '{live.Data.Name}'");
                break;
            }
        }

        return new SpawnValidation(issues, reasons.Count == 0 ? "Valid" : string.Join(", ", reasons));
    }

    /// <summary>Relative paths of <c>*.snx.prefab</c> files in the active level, archive, or imported libraries.</summary>
    public List<string> DiscoverPrefabs()
    {
        if (AssetsRoot is null) return [];
        return GetResolver().EnumerateAssets(LevelPrefab.FileExtension);
    }

    /// <summary>Lists all asset paths matching <paramref name="extensions" /> across the level and imported libraries.</summary>
    public List<string> EnumerateAssets(params string[] extensions)
    {
        if (AssetsRoot is null) return [];
        return GetResolver().EnumerateAssets(extensions);
    }

    public LevelPrefab LoadPrefab(string prefabPath)
    {
        using var stream = OpenAsset(prefabPath);
        return LevelPrefab.Read(stream, prefabPath);
    }

    /// <summary>Instantiates a saved <c>.snx.prefab</c> into the level and live runtime at the given transform.</summary>
    public PrefabInstantiation InstantiatePrefab(string prefabPath, Vector3 position, Vector3 rotation = default, Vector3? scale = null)
    {
        var prefab = LoadPrefab(prefabPath);
        var inst = prefab.Instantiate(prefabPath, position, rotation, scale);
        Level.PrefabInstances.Add(inst.Instance);
        foreach (var obj in inst.Objects) AddObject(obj);
        foreach (var light in inst.Lights) AddLight(light);
        foreach (var vol in inst.Volumes) AddVolume(vol);
        if (inst.Exclusions.Count > 0)
        {
            Level.VegetationExclusions.AddRange(inst.Exclusions);
            Level.NotifyExclusionsChanged();
        }
        return inst;
    }

    /// <summary>The ground at world (x, z).</summary>
    public SurfaceSample QuerySurface(float x, float z) => World.QuerySurface(x, z);

    /// <summary>Adds the trunks of the trees within <paramref name="radius" /> of <paramref name="center" /> to <paramref name="results" />.</summary>
    public void QueryTreesInRadius(Vector2 center, float radius, List<TreeTrunkInfo> results)
    {
        var start = results.Count;
        World.QueryTreeTrunks(center - new Vector2(radius), center + new Vector2(radius), results);
        var kept = start;
        for (var i = start; i < results.Count; i++)
            if ((results[i].Position.Xz - center).LengthSquared <= radius * radius)
                results[kept++] = results[i];
        results.RemoveRange(kept, results.Count - kept);
    }

    /// <summary>The first spawn tagged <paramref name="tag" />, or the level's first spawn.</summary>
    public LevelSpawn GetSpawn(string tag = "player") => Level.GetSpawn(tag);

    public LevelObjectRuntime? FindObject(Guid id) => _byId.GetValueOrDefault(id);

    public int IndexOf(Guid id)
    {
        for (var i = 0; i < _objects.Count; i++)
            if (_objects[i].Id == id)
                return i;
        return -1;
    }

    /// <summary>
    ///     Adds <paramref name="obj" /> to the level at <paramref name="index" /> (the end when negative) and draws it.
    ///     A mesh that fails to load leaves the object in the level, drawing nothing.
    /// </summary>
    public LevelObjectRuntime AddObject(LevelObject obj, int index = -1)
    {
        if (_byId.ContainsKey(obj.Id))
            throw new InvalidOperationException($"The level already has an object with ID {obj.Id}.");
        if (index < 0 || index > _objects.Count) index = _objects.Count;
        Level.Objects.Insert(index, obj);
        var live = Spawn(obj, index);
        SyncObjectExclusions();
        _renderer.RtCache?.RequestClear();
        return live;
    }

    /// <summary>Replaces the object with <paramref name="updated" />'s ID by it, moving or re-meshing what it draws.</summary>
    public void UpdateObject(LevelObject updated)
    {
        var index = IndexOf(updated.Id);
        if (index < 0) throw new KeyNotFoundException($"No object with ID {updated.Id}.");
        var live = _objects[index];
        Level.Objects[index] = updated;
        if (!string.Equals(live.Data.Mesh, updated.Mesh, StringComparison.Ordinal))
        {
            Despawn(live);
            _objects.RemoveAt(index);
            _byId.Remove(live.Id);
            SetHidden(Spawn(updated, index), live.Hidden);
        }
        else
        {
            live.Data = updated;
            live.WorldMatrix = updated.BuildWorldMatrix();
            foreach (var (transparent, instance) in live.Handles)
            {
                var target = transparent ? Scene.TransparentScene : Scene.OpaqueScene;
                target.UpdateTransform(instance, live.WorldMatrix);
                target.UpdateCastShadows(instance, updated.CastShadows);
            }
            if (live.Asset is not null) UpdateCollider(updated);
            else Physics?.RemoveObject(updated.Id);
        }
        SyncObjectExclusions();
        _renderer.RtCache?.RequestClear();
    }

    /// <summary>Stops drawing the object with <paramref name="id" />, or draws it again. It stays in the level.</summary>
    public void SetHidden(Guid id, bool hidden)
    {
        if (FindObject(id) is { } live) SetHidden(live, hidden);
    }

    /// <summary>Removes the object with <paramref name="id" />. Returns it and the index it had, or null when there is none.</summary>
    public LevelObject? RemoveObject(Guid id, out int index)
    {
        index = IndexOf(id);
        if (index < 0) return null;
        var live = _objects[index];
        Despawn(live);
        _objects.RemoveAt(index);
        _byId.Remove(id);
        Level.Objects.RemoveAt(index);
        SyncObjectExclusions();
        _renderer.RtCache?.RequestClear();
        return live.Data;
    }

    /// <summary>
    ///     The mesh at <paramref name="assetPath" />, resolved through the level's folder, <c>.snx.lvl</c> archive,
    ///     or imported <c>.snx.lib</c>/folder libraries, loading it on first use.
    /// </summary>
    public LoadedMeshAsset LoadMesh(string assetPath)
    {
        var resolver = GetResolver();
        var cacheKey = resolver.Resolve(assetPath);
        if (_meshes.TryGetValue(cacheKey, out var cached)) return cached;

        CookedMesh mesh;
        using (var stream = resolver.OpenRead(assetPath))
            mesh = CookedMesh.Read(stream);

        var asset = CookedSceneLoader.LoadMeshAsset(_device, Scene, mesh, uri =>
        {
            var ktxName = Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2");
            var siblingRef = resolver.ResolveRelativeTo(assetPath, ktxName);
            var texKey = resolver.Resolve(siblingRef);
            return resolver.Exists(siblingRef) ? (texKey, resolver.OpenRead(siblingRef)) : (texKey, (Stream?)null);
        }, _textures);

        _meshes[cacheKey] = asset;
        if (assetPath.StartsWith('$'))
            _sharedLibraryKeys.Add(cacheKey);
        return asset;
    }

    /// <summary>The full path or archive URI of the level asset <paramref name="assetPath" />.</summary>
    public string ResolveAsset(string assetPath) => GetResolver().Resolve(assetPath);

    /// <summary>Opens a read stream for <paramref name="assetPath" /> from disk or a packed <c>.snx.lib</c>/<c>.snx.lvl</c>.</summary>
    public Stream OpenAsset(string assetPath) => GetResolver().OpenRead(assetPath);

    /// <summary>True when <paramref name="assetPath" /> exists in the level or any declared import.</summary>
    public bool AssetExists(string assetPath) => AssetsRoot is not null && GetResolver().Exists(assetPath);

    private LevelAssetResolver GetResolver()
    {
        var root = AssetsRoot ?? throw new InvalidOperationException(
            "The level has no folder for its assets; save it or set a staging folder first.");
        if (_resolver is not null && string.Equals(_resolver.LevelFolder, Path.GetFullPath(root), StringComparison.Ordinal))
            return _resolver;

        _resolver?.Dispose();
        SnxArchive? archive = Level.ArchivePath is { } ap && File.Exists(ap) ? SnxArchive.Open(ap) : null;
        _resolver = new LevelAssetResolver(root, Level.Imports, _options.AssetSearchPaths, archive, ownsLevelArchive: archive is not null);
        return _resolver;
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
        _chunkStore?.Dispose();
        _chunkStore = null;
        InvalidateAssetResolver();
        ClearObjects();
        Physics?.Dispose();
        Scene.Dispose();
    }

    private void SpawnLevelObjects()
    {
        for (var i = 0; i < Level.Objects.Count; i++)
            Spawn(Level.Objects[i], i);
        SyncObjectExclusions();
        _renderer.RtCache?.RequestClear();
    }

    private (uint AlbedoTexIdx, uint NormalTexIdx, uint OrmTexIdx) ResolveMaterialTextures(SurfaceMaterial mat) => (
        LoadMaterialTexture(mat.AlbedoTexture, srgb: true),
        LoadMaterialTexture(mat.NormalTexture, srgb: false),
        LoadMaterialTexture(mat.OrmTexture, srgb: false));

    private uint LoadMaterialTexture(string assetPath, bool srgb)
    {
        if (string.IsNullOrWhiteSpace(assetPath) || AssetsRoot is null) return 0u;
        LevelAssetResolver resolver;
        string cacheKey;
        try
        {
            resolver = GetResolver();
            cacheKey = resolver.Resolve(assetPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            _renderer.Logger?.Warning("Material texture '{Path}' skipped: {Error}", assetPath, ex.Message);
            return 0u;
        }

        if (_textures.TryGetValue((cacheKey, srgb), out var cached))
            return MaterialRecord.Texture(cached);

        GPUTexture? texture = null;
        try
        {
            if (resolver.Exists(assetPath))
            {
                using var stream = resolver.OpenRead(assetPath);
                if (assetPath.EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase))
                {
                    var ktx = Ktx2Image.Read(stream);
                    texture = ktx.CreateTexture(format: ktx.ResolveColorSpace(srgb));
                }
                else
                {
                    using var img = Image.Load<Rgba32>(stream);
                    var pixels = new byte[img.Width * img.Height * 4];
                    img.CopyPixelDataTo(pixels);
                    texture = new GPUTexture
                    {
                        Width = img.Width,
                        Height = img.Height,
                        Format = srgb ? TextureFormat.Rgba8Srgb : TextureFormat.Rgba8Unorm,
                        Usage = TextureUsage.Sampled,
                        MipmapMode = MipmapMode.Enabled
                    };
                    texture.QueueUpload(0, 0, pixels);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnknownImageFormatException)
        {
            _renderer.Logger?.Warning("Failed to load material texture '{Path}': {Error}", assetPath, ex.Message);
            texture?.Dispose();
            texture = null;
        }

        if (texture is not null)
        {
            _device.RegisterBindless(texture);
            Scene.Textures.Add(texture);
        }
        _textures[(cacheKey, srgb)] = texture;
        return MaterialRecord.Texture(texture);
    }

    private void SyncVolumes()
    {
        if (Physics is not null)
            foreach (var vol in Level.Volumes)
                Physics.AddVolume(vol);
        SyncVolumeExclusions();
    }

    private void SyncVolumeExclusions()
    {
        List<VegetationExclusion>? exclusions = null;
        foreach (var vol in Level.Volumes)
        {
            if (vol.Kind != LevelVolumeKind.VegetationExclusion) continue;
            exclusions ??= [];
            exclusions.Add(vol.ToVegetationExclusion());
        }
        Level.SetVolumeExclusions(exclusions is null ? [] : exclusions);
    }

    private void SyncObjectExclusions()
    {
        List<VegetationExclusion>? exclusions = null;
        foreach (var live in _objects)
        {
            var pad = live.Data.ClearVegetationPadding;
            if (pad <= 0f) continue;
            exclusions ??= [];
            exclusions.Add(ComputeObjectExclusion(live, pad));
        }
        Level.SetObjectExclusions(exclusions is null ? [] : exclusions);
    }

    /// <summary>Computes an oriented 2D XZ exclusion rectangle around <paramref name="live" /> inflated by <paramref name="padding" />.</summary>
    public static VegetationExclusion ComputeObjectExclusion(LevelObjectRuntime live, float padding)
    {
        var obj = live.Data;
        var pad = MathF.Max(0f, padding);
        if (live.Asset is not { } asset)
            return VegetationExclusion.FromCenterHalfExtentsYaw(obj.Position.Xz, new Vector2(pad, pad),
                MathHelper.DegreesToRadians(obj.Rotation.Y));

        // Project all 8 transformed corners into the object's Y-yaw local frame so tilted/non-uniformly scaled meshes stay tightly enclosed.
        var yaw = MathHelper.DegreesToRadians(obj.Rotation.Y);
        var cos = MathF.Cos(yaw);
        var sin = MathF.Sin(yaw);
        float minLx = float.MaxValue, maxLx = float.MinValue;
        float minLz = float.MaxValue, maxLz = float.MinValue;
        var bMin = asset.BoundsMin;
        var bMax = asset.BoundsMax;
        for (var i = 0; i < 8; i++)
        {
            var c = new Vector3((i & 1) == 0 ? bMin.X : bMax.X, (i & 2) == 0 ? bMin.Y : bMax.Y, (i & 4) == 0 ? bMin.Z : bMax.Z);
            var w = Vector3.TransformPosition(c, live.WorldMatrix);
            var dx = w.X - obj.Position.X;
            var dz = w.Z - obj.Position.Z;
            var lx = dx * cos + dz * sin;
            var lz = -dx * sin + dz * cos;
            if (lx < minLx) minLx = lx;
            if (lx > maxLx) maxLx = lx;
            if (lz < minLz) minLz = lz;
            if (lz > maxLz) maxLz = lz;
        }
        var midLx = (minLx + maxLx) * 0.5f;
        var midLz = (minLz + maxLz) * 0.5f;
        var halfX = (maxLx - minLx) * 0.5f + pad;
        var halfZ = (maxLz - minLz) * 0.5f + pad;
        var centerX = obj.Position.X + midLx * cos - midLz * sin;
        var centerZ = obj.Position.Z + midLx * sin + midLz * cos;
        return new VegetationExclusion(centerX, centerZ, halfX, halfZ, cos, sin);
    }

    private LevelObjectRuntime Spawn(LevelObject obj, int index)
    {
        LoadedMeshAsset? asset = null;
        string? error = null;
        try
        {
            // An object without a mesh only groups its children.
            if (obj.Mesh.Length > 0) asset = LoadMesh(obj.Mesh);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            _renderer.Logger?.Warning("Level object {Name} draws nothing: {Error}", obj.Name, ex.Message);
        }

        var live = new LevelObjectRuntime(obj, asset, error);
        PlaceInstances(live);
        _objects.Insert(index, live);
        _byId[obj.Id] = live;
        if (asset is not null) AddCollider(obj);
        return live;
    }

    private void AddCollider(LevelObject obj)
    {
        if (Physics is null) return;
        try
        {
            Physics.AddObject(obj);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            _renderer.Logger?.Warning("Level object {Name} doesn't collide: {Error}", obj.Name, ex.Message);
        }
    }

    private void UpdateCollider(LevelObject obj)
    {
        if (Physics is null) return;
        try
        {
            Physics.UpdateObject(obj);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            _renderer.Logger?.Warning("Level object {Name} doesn't collide: {Error}", obj.Name, ex.Message);
        }
    }

    private void SetHidden(LevelObjectRuntime live, bool hidden)
    {
        if (live.Hidden == hidden) return;
        live.Hidden = hidden;
        if (hidden)
        {
            RemoveInstances(live);
            Physics?.RemoveObject(live.Id);
        }
        else
        {
            PlaceInstances(live);
            if (live.Asset is not null) AddCollider(live.Data);
        }
        _renderer.RtCache?.RequestClear();
    }

    private void PlaceInstances(LevelObjectRuntime live)
    {
        if (live.Asset is not { } asset || live.Hidden) return;
        foreach (var (transparent, instance) in CookedSceneLoader.PlaceMeshAsset(Scene, asset, live.WorldMatrix, live.Data.CastShadows))
        {
            _owners[(transparent, instance)] = (live, live.Handles.Count);
            live.Handles.Add((transparent, instance));
        }
    }

    private void Despawn(LevelObjectRuntime live)
    {
        RemoveInstances(live);
        Physics?.RemoveObject(live.Id);
    }

    private void RemoveInstances(LevelObjectRuntime live)
    {
        // Highest instance first, so a swap-remove never moves one of this object's own remaining instances.
        live.Handles.Sort((a, b) => b.InstanceIndex.CompareTo(a.InstanceIndex));
        foreach (var handle in live.Handles)
        {
            _owners.Remove(handle);
            var scene = handle.Transparent ? Scene.TransparentScene : Scene.OpaqueScene;
            var movedFrom = scene.RemoveInstance(handle.InstanceIndex);
            if (movedFrom < 0 || !_owners.Remove((handle.Transparent, movedFrom), out var moved)) continue;
            moved.Owner.Handles[moved.Handle] = handle;
            _owners[handle] = moved;
        }
        live.Handles.Clear();
    }

    // Removes every object, then frees meshes, materials and textures (unless keeping pure shared-library GPU caches).
    private void ClearObjects(bool keepSharedLibraries = false)
    {
        foreach (var live in _objects)
            Despawn(live);
        _objects.Clear();
        _byId.Clear();
        _owners.Clear();
        Physics?.Clear();

        if (keepSharedLibraries)
        {
            _renderer.RtCache?.RequestClear();
            return;
        }

        _meshes.Clear();
        _sharedLibraryKeys.Clear();
        Scene.Lods.RemoveFrom(_baseMeshes.MeshCount);
        Scene.MeshPool.Rewind(_baseMeshes);
        Scene.Materials.Truncate(Math.Min(_baseMaterials, Scene.Materials.Count));
        foreach (var texture in _textures.Values)
        {
            if (texture is null) continue;
            Scene.Textures.Remove(texture);
            texture.Dispose();
        }
        _textures.Clear();
        _renderer.RtCache?.RequestClear();
    }
}
