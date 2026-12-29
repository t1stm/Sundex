using System.Collections.Concurrent;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Telemetry snapshot for <see cref="WorldPartitionStreamer" />.</summary>
public readonly record struct WorldPartitionStats(
    int DiscoveredCells,
    int ActiveDetailedCells,
    int ActiveHlodCells,
    int LoadedUniqueMeshes,
    int LoadedUniqueTextures,
    int PendingJobs,
    int TotalCellsStreamedIn,
    int TotalCellsStreamedOut,
    int TotalChunksStreamedIn,
    int TotalChunksStreamedOut);

/// <summary>
///     Asynchronous background streamer for world-partitioned levels (<c>128×128 m</c> cells, HLOD proxies,
///     and <see cref="LevelChunkStore" /> terrain chunks).
///     Moves disk decompression, JSON parsing, and mesh/KTX2 decoding onto a background worker thread,
///     drains a budgeted upload queue on the main thread, and reference-counts <see cref="MeshPool" /> handles
///     and <see cref="GPUTexture" />s so streaming out distant villages reclaims VRAM immediately.
/// </summary>
public sealed class WorldPartitionStreamer : IDisposable
{
    private const float UnloadHysteresisMeters = 24f;

    private readonly IGraphicsDevice _device;
    private readonly Scene3DData _scene;
    private readonly Level _level;
    private readonly WorldPartitionConfig _config;
    private readonly string? _levelFolder;
    private readonly SnxArchive? _archive;
    private readonly bool _ownsArchive;
    private readonly LevelChunkStore? _chunkStore;
    private readonly Lock _archiveLock = new();

    // Known cells in folder / archive
    private readonly HashSet<Vector2i> _availableCells = [];

    // Active runtime state (main-thread owned)
    private readonly Dictionary<Vector2i, LoadedCellState> _cells = new();
    private readonly Dictionary<string, RefMesh> _refMeshes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RefTexture> _refTextures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, Action<int>> _instanceSlotUpdaters = new();
    private readonly HashSet<Vector2i> _requestedCells = [];
    private readonly HashSet<string> _requestedMeshes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _wantedMeshesThisFrame = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Vector2i> _requestedChunks = [];

    // Background IO / parse queues
    private readonly BlockingCollection<IoJob> _jobQueue = new();
    private readonly ConcurrentQueue<DecodedCell> _readyCells = new();
    private readonly ConcurrentQueue<DecodedMesh> _readyMeshes = new();
    private readonly ConcurrentQueue<LevelChunk> _readyChunks = new();
    private readonly Thread _worker;
    private volatile bool _disposed;

    private int _totalCellsIn;
    private int _totalCellsOut;
    private int _totalChunksIn;
    private int _totalChunksOut;

    /// <summary>Maximum spatial cells spawned on the main thread per frame.</summary>
    public int MaxCellUploadsPerFrame { get; set; } = 1;

    /// <summary>Maximum unique cooked meshes uploaded into <see cref="MeshPool" /> per frame.</summary>
    public int MaxMeshUploadsPerFrame { get; set; } = 2;

    /// <summary>Maximum decoded terrain chunks committed into <see cref="Level" /> per frame.</summary>
    public int MaxChunkUploadsPerFrame { get; set; } = 8;

    /// <summary>Optional terrain chunk streaming radius (meters); defaults to <see cref="WorldPartitionConfig.LoadRadius" />.</summary>
    public float ChunkLoadRadius { get; set; }

    /// <summary>Fired when a detailed cell adds or removes lights/decals so the host can resync tables.</summary>
    public event Action? OnSceneEntitiesChanged;

    public WorldPartitionStreamer(
        IGraphicsDevice device,
        Scene3DData scene,
        Level level,
        string? levelFolder = null,
        SnxArchive? archive = null,
        LevelChunkStore? chunkStore = null,
        bool ownsArchive = false)
    {
        _device = device;
        _scene = scene;
        _level = level;
        _config = level.WorldPartition ?? new WorldPartitionConfig();
        _levelFolder = levelFolder ?? level.FolderPath;
        _archive = archive;
        _ownsArchive = ownsArchive;
        _chunkStore = chunkStore;
        ChunkLoadRadius = _config.LoadRadius;

        DiscoverAvailableCells();

        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "Sundex.WorldPartition.IO"
        };
        _worker.Start();
    }

    public WorldPartitionStats GetStats()
    {
        var detailed = 0;
        var hlod = 0;
        foreach (var state in _cells.Values)
        {
            if (state.DetailedSpawned) detailed++;
            if (state.HlodSpawned) hlod++;
        }
        return new WorldPartitionStats(
            _availableCells.Count,
            detailed,
            hlod,
            _refMeshes.Count,
            _refTextures.Count,
            _jobQueue.Count + _readyCells.Count + _readyMeshes.Count + _readyChunks.Count,
            _totalCellsIn,
            _totalCellsOut,
            _totalChunksIn,
            _totalChunksOut);
    }

    private void DiscoverAvailableCells()
    {
        if (_archive is not null)
        {
            foreach (var entry in _archive.Entries)
            {
                if (entry.Path.StartsWith(LevelCellFile.CellsDirName + "/", StringComparison.OrdinalIgnoreCase) &&
                    LevelCellFile.TryParseCellPath(entry.Path, out var coord))
                    _availableCells.Add(coord);
            }
        }
        else if (_levelFolder is not null)
        {
            var dir = Path.Combine(_levelFolder, LevelCellFile.CellsDirName);
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*" + LevelCellFile.CellExtension, SearchOption.TopDirectoryOnly))
                {
                    if (LevelCellFile.TryParseCellPath(file, out var coord))
                        _availableCells.Add(coord);
                }
            }
        }
    }

    /// <summary>
    ///     Main-thread per-frame streaming tick: requests needed cells/chunks from the background worker,
    ///     drains budgeted uploads into <see cref="Scene3DData" />, updates 20 m HLOD dither cross-fades,
    ///     and unloads out-of-range cells/HLODs/chunks reclaiming <see cref="MeshPool" /> &amp; texture VRAM.
    /// </summary>
    public void Update(Vector3 cameraPosition)
    {
        if (_disposed) return;
        var camXZ = cameraPosition.Xz;

        // 1. Drain decoded chunks (offloaded LevelChunkStore decompression) within per-frame budget.
        DrainDecodedChunks();

        // 2. Drain decoded cell descriptors (lightweight metadata).
        DrainDecodedCells();

        // 3. Determine which cells/meshes are wanted at the current camera position before uploading decoded meshes.
        RebuildWantedMeshes(camXZ);

        // 4. Drain decoded meshes (upload to MeshPool + Textures within MaxMeshUploadsPerFrame, skipping stale ones).
        DrainDecodedMeshes();

        // 5. Schedule terrain chunk loads and unload distant chunks.
        UpdateChunkStreaming(camXZ);

        // 6. Spawn cells within MaxCellUploadsPerFrame, cross-fade HLODs, and unload distant cells.
        UpdateCellStreaming(camXZ);
    }

    /// <summary>Waits until background IO queues settle and drains uploads for deterministic test/teleport setup.</summary>
    public void WaitAndDrainAll(Vector3 cameraPosition, int maxFrames = 64)
    {
        for (var i = 0; i < maxFrames; i++)
        {
            Update(cameraPosition);
            if (_jobQueue.Count == 0 && _readyCells.IsEmpty && _readyMeshes.IsEmpty && _readyChunks.IsEmpty)
            {
                // Run one extra pass to spawn cells whose meshes just finished uploading.
                Update(cameraPosition);
                if (_requestedCells.Count == 0 && _requestedMeshes.Count == 0 && _requestedChunks.Count == 0)
                    break;
            }
            Thread.Sleep(2);
        }
    }

    private void DrainDecodedChunks()
    {
        if (_readyChunks.IsEmpty) return;
        var count = 0;
        while (count < MaxChunkUploadsPerFrame && _readyChunks.TryDequeue(out var chunk))
        {
            _requestedChunks.Remove(chunk.Coord);
            if (_level.TrySetChunkUnder(chunk.Coord, chunk))
                _totalChunksIn++;
            count++;
        }
    }

    private void DrainDecodedCells()
    {
        while (_readyCells.TryDequeue(out var decoded))
        {
            _requestedCells.Remove(decoded.Coord);
            if (decoded.Cell is null) continue;
            if (!_cells.TryGetValue(decoded.Coord, out var state))
            {
                state = new LoadedCellState(decoded.Coord);
                _cells[decoded.Coord] = state;
            }
            state.Cell = decoded.Cell;
        }
    }

    private void DrainDecodedMeshes()
    {
        var uploaded = 0;
        while (uploaded < MaxMeshUploadsPerFrame && _readyMeshes.TryDequeue(out var decoded))
        {
            _requestedMeshes.Remove(decoded.AssetPath);
            if (decoded.Mesh is null || _refMeshes.ContainsKey(decoded.AssetPath)) continue;
            // Discard stale async decodes if the camera already moved past every cell referencing this mesh.
            if (!_wantedMeshesThisFrame.Contains(decoded.AssetPath))
                continue;

            var mesh = decoded.Mesh;
            var isHlod = decoded.IsHlod;

            // Upload/acquire ref-counted textures decoded on the worker thread.
            var texKeys = new List<string>();
            var matIndices = new uint[Math.Max(1, mesh.Materials.Length)];

            if (mesh.Materials.Length == 0)
            {
                matIndices[0] = _scene.Materials.Add(new MaterialRecord
                {
                    BaseColorFactor = Vector4.One,
                    EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.7f),
                    AlphaCutoff = 0.5f,
                    AlphaMode = isHlod ? MaterialAlphaMode.Mask : MaterialAlphaMode.Opaque
                });
            }
            else
            {
                for (var m = 0; m < mesh.Materials.Length; m++)
                {
                    var cm = mesh.Materials[m];
                    var baseTex = AcquireDecodedTexture(decoded.Textures, cm.BaseColorTexture, srgb: true, texKeys);
                    var normTex = AcquireDecodedTexture(decoded.Textures, cm.NormalTexture, srgb: false, texKeys);
                    var mrTex = AcquireDecodedTexture(decoded.Textures, cm.MetallicRoughnessTexture, srgb: false, texKeys);
                    var heightTex = isHlod ? null : AcquireDecodedTexture(decoded.Textures, cm.HeightTexture, srgb: false, texKeys);

                    var mode = isHlod
                        ? MaterialAlphaMode.Mask
                        : cm.AlphaMode switch
                        {
                            CookedAlphaMode.Mask => MaterialAlphaMode.Mask,
                            CookedAlphaMode.Blend => MaterialAlphaMode.Blend,
                            _ => MaterialAlphaMode.Opaque
                        };

                    matIndices[m] = _scene.Materials.Add(new MaterialRecord
                    {
                        BaseColorFactor = cm.BaseColorFactor,
                        EmissiveAndRoughness = new Vector4(cm.EmissiveFactor, cm.RoughnessFactor),
                        BaseColorTex = MaterialRecord.Texture(baseTex),
                        NormalTex = MaterialRecord.Texture(normTex),
                        MrTex = MaterialRecord.Texture(mrTex),
                        MetallicFactor = cm.MetallicFactor,
                        AlphaCutoff = cm.AlphaCutoff > 0f ? cm.AlphaCutoff : 0.5f,
                        AlphaMode = mode,
                        HeightTex = MaterialRecord.Texture(heightTex),
                        HeightDepth = heightTex is not null ? cm.HeightDepth : 0f
                    });
                }
            }

            // Upload geometry into MeshPool (reusing freed slabs via MeshPool's free-list allocator!).
            MeshHandle[] handles;
            int[] subMatMap;
            if (mesh.Submeshes.Length > 0)
            {
                var (lod0, extraLods) = _scene.MeshPool.AddSubmeshesWithLods(mesh);
                var allHandles = new List<MeshHandle>(lod0.Length + extraLods.Sum(e => e.Submeshes.Length));
                subMatMap = new int[lod0.Length];
                for (var s = 0; s < lod0.Length; s++)
                {
                    allHandles.Add(lod0[s].Mesh);
                    subMatMap[s] = lod0[s].Material;
                    if (!isHlod && lod0[s].Material < mesh.Materials.Length
                                && mesh.Materials[lod0[s].Material] is { AlphaMode: CookedAlphaMode.Opaque, HeightTexture: { } height } material)
                        _scene.Reliefs.Add(lod0[s].Mesh, mesh, s, MaterialRecord.Texture(AcquireDecodedTexture(decoded.Textures, height, srgb: false, texKeys)), material.HeightDepth);
                }
                var lodSize = float.MaxValue;
                for (var l = 0; l < extraLods.Length; l++)
                {
                    lodSize = MeshLods.ScreenSize(extraLods[l].ScreenError, l, lodSize);
                    for (var s = 0; s < extraLods[l].Submeshes.Length; s++)
                    {
                        allHandles.Add(extraLods[l].Submeshes[s]);
                        if (s < lod0.Length)
                        {
                            var prev = l == 0 ? lod0[s].Mesh : extraLods[l - 1].Submeshes[s];
                            _scene.Lods.Link(prev, extraLods[l].Submeshes[s], lodSize);
                        }
                    }
                }
                handles = allHandles.ToArray();
            }
            else
            {
                var h = _scene.MeshPool.Add(mesh);
                handles = [h];
                subMatMap = [0];
            }

            _refMeshes[decoded.AssetPath] = new RefMesh(
                decoded.AssetPath,
                handles,
                subMatMap,
                matIndices,
                texKeys.ToArray(),
                isHlod);
            uploaded++;
        }
    }

    private GPUTexture? AcquireDecodedTexture(
        Dictionary<string, Ktx2Image> decodedTextures,
        string? rawUri,
        bool srgb,
        List<string> trackedKeys)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return null;
        if (!decodedTextures.TryGetValue(rawUri, out var ktx)) return null;

        var key = $"{rawUri}|{(srgb ? "srgb" : "lin")}";
        trackedKeys.Add(key);
        if (_refTextures.TryGetValue(key, out var existing))
        {
            existing.RefCount++;
            return existing.Texture;
        }

        var tex = ktx.CreateTexture(format: ktx.ResolveColorSpace(srgb));
        _device.RegisterBindless(tex);
        _scene.Textures.Add(tex);
        _refTextures[key] = new RefTexture(key, tex) { RefCount = 1 };
        return tex;
    }

    private void ReleaseRefMesh(string assetPath)
    {
        if (!_refMeshes.TryGetValue(assetPath, out var rm)) return;
        rm.RefCount--;
        if (rm.RefCount > 0) return;

        _refMeshes.Remove(assetPath);
        _scene.MeshPool.Free(rm.AllHandles);
        _scene.Reliefs.Remove(rm.AllHandles);
        foreach (var texKey in rm.TextureKeys)
        {
            if (_refTextures.TryGetValue(texKey, out var rt))
            {
                rt.RefCount--;
                if (rt.RefCount <= 0)
                {
                    _refTextures.Remove(texKey);
                    _scene.Textures.Remove(rt.Texture);
                    rt.Texture.Dispose();
                }
            }
        }
    }

    private void UpdateChunkStreaming(Vector2 camXZ)
    {
        if (_chunkStore is null || ChunkLoadRadius <= 0f) return;

        var loadR = ChunkLoadRadius;
        var unloadR = loadR + 64f;
        var loadSq = loadR * loadR;
        var unloadSq = unloadR * unloadR;

        // Unload distant terrain chunks.
        var toUnload = new List<Vector2i>();
        foreach (var chunk in _level.Chunks)
        {
            var center = new Vector2((chunk.Coord.X + 0.5f) * LevelChunk.Side, (chunk.Coord.Y + 0.5f) * LevelChunk.Side);
            if ((center - camXZ).LengthSquared > unloadSq)
                toUnload.Add(chunk.Coord);
        }
        if (toUnload.Count > 0)
        {
            foreach (var coord in toUnload)
                _level.TrySetChunkUnder(coord, null);
            _totalChunksOut += toUnload.Count;
        }

        // Request needed terrain chunks asynchronously on the background worker.
        foreach (var coord in _chunkStore.Coords)
        {
            if (_level.TryGetChunkUnder(coord) is not null || _requestedChunks.Contains(coord)) continue;
            var center = new Vector2((coord.X + 0.5f) * LevelChunk.Side, (coord.Y + 0.5f) * LevelChunk.Side);
            if ((center - camXZ).LengthSquared > loadSq) continue;
            _requestedChunks.Add(coord);
            EnqueueJob(IoJob.ForChunk(coord));
        }
    }

    private void RebuildWantedMeshes(Vector2 camXZ)
    {
        _wantedMeshesThisFrame.Clear();
        var loadR = _config.LoadRadius;
        var hlodR = MathF.Max(_config.HlodRadius, loadR + _config.CrossFadeWidth);
        var fadeW = Math.Clamp(_config.CrossFadeWidth, 1f, loadR * 0.5f);
        var innerDetailEnd = loadR - fadeW;

        foreach (var (coord, state) in _cells)
        {
            if (state.Cell is null) continue;
            var dist = (_config.CellCenterXZ(coord) - camXZ).Length;
            if (dist <= loadR)
            {
                foreach (var obj in state.Cell.Objects)
                    if (!string.IsNullOrWhiteSpace(obj.Mesh))
                        _wantedMeshesThisFrame.Add(obj.Mesh);
            }
            if (!string.IsNullOrWhiteSpace(state.Cell.HlodMesh) && dist > innerDetailEnd && dist <= hlodR)
                _wantedMeshesThisFrame.Add(state.Cell.HlodMesh);
        }
    }

    private void UpdateCellStreaming(Vector2 camXZ)
    {
        var loadR = _config.LoadRadius;
        var hlodR = MathF.Max(_config.HlodRadius, loadR + _config.CrossFadeWidth);
        var fadeW = Math.Clamp(_config.CrossFadeWidth, 1f, loadR * 0.5f);
        var innerDetailEnd = loadR - fadeW;
        var entitiesDirty = false;

        // 1. Request cell descriptors for any available cell within hlodRadius.
        foreach (var coord in _availableCells)
        {
            var dist = (_config.CellCenterXZ(coord) - camXZ).Length;
            if (dist > hlodR) continue;

            if (!_cells.ContainsKey(coord) && !_requestedCells.Contains(coord))
            {
                _requestedCells.Add(coord);
                EnqueueJob(IoJob.ForCell(coord));
            }
        }

        // 2. Process all known cells: spawn (within budget), cross-fade HLODs, and unload out-of-range cells.
        var cellUploads = 0;
        var toRemove = new List<Vector2i>();

        foreach (var (coord, state) in _cells)
        {
            if (state.Cell is null) continue;
            var dist = (_config.CellCenterXZ(coord) - camXZ).Length;

            var wantDetailed = dist <= loadR;
            var unloadDetailed = dist > loadR + UnloadHysteresisMeters;
            var wantHlod = !string.IsNullOrWhiteSpace(state.Cell.HlodMesh) && dist > innerDetailEnd && dist <= hlodR;
            var unloadHlod = dist > hlodR + UnloadHysteresisMeters || (state.DetailedSpawned && dist <= innerDetailEnd);

            // Unload detailed cell if moved outside loadRadius + hysteresis.
            if (state.DetailedSpawned && unloadDetailed)
            {
                UnloadDetailedCell(state);
                entitiesDirty = true;
                _totalCellsOut++;
            }

            // Unload HLOD proxy if outside hlodRadius + hysteresis OR fully inside detailed zone.
            if (state.HlodSpawned && unloadHlod)
            {
                UnloadHlodProxy(state);
            }

            // Spawn detailed cell if desired and meshes are ready (within MaxCellUploadsPerFrame).
            if (wantDetailed && !state.DetailedSpawned)
            {
                if (EnsureCellMeshesReady(state.Cell))
                {
                    if (cellUploads < MaxCellUploadsPerFrame)
                    {
                        SpawnDetailedCell(state);
                        cellUploads++;
                        entitiesDirty = true;
                        _totalCellsIn++;
                    }
                }
            }

            // Spawn HLOD proxy if desired and HLOD mesh is ready (within MaxCellUploadsPerFrame).
            if (wantHlod && !state.HlodSpawned && state.Cell.HlodMesh is { Length: > 0 } hlodPath)
            {
                if (EnsureMeshRequested(hlodPath, isHlod: true))
                {
                    if (cellUploads < MaxCellUploadsPerFrame)
                    {
                        SpawnHlodProxy(state, hlodPath);
                        cellUploads++;
                    }
                }
            }

            // Smooth 20 m dithered cross-fade on the HLOD proxy across [loadRadius - fadeW .. loadRadius].
            if (state.HlodSpawned && state.HlodMaterialIndices.Length > 0)
            {
                float ditherFade;
                if (!state.DetailedSpawned || dist >= loadR)
                    ditherFade = 0f; // fully visible HLOD
                else if (dist <= innerDetailEnd)
                    ditherFade = 1f; // fully faded out
                else
                    ditherFade = 1f - Math.Clamp((dist - innerDetailEnd) / fadeW, 0f, 1f);

                foreach (var matIdx in state.HlodMaterialIndices)
                    _scene.Materials.SetDitherFade(matIdx, ditherFade);
            }

            // Drop cell state entry completely when far outside HLOD range.
            if (!state.DetailedSpawned && !state.HlodSpawned && dist > hlodR + UnloadHysteresisMeters * 2f)
                toRemove.Add(coord);
        }

        foreach (var coord in toRemove)
            _cells.Remove(coord);

        // Evict any unreferenced cached meshes (e.g. uploaded just before the camera left range) so VRAM stays leak-free.
        List<string>? orphanMeshes = null;
        foreach (var (path, rm) in _refMeshes)
        {
            if (rm.RefCount <= 0 && !_wantedMeshesThisFrame.Contains(path))
                (orphanMeshes ??= []).Add(path);
        }
        if (orphanMeshes is not null)
        {
            foreach (var path in orphanMeshes)
                EvictRefMesh(path);
        }

        if (entitiesDirty)
            OnSceneEntitiesChanged?.Invoke();
    }

    private void EvictRefMesh(string assetPath)
    {
        if (!_refMeshes.Remove(assetPath, out var rm)) return;
        _scene.MeshPool.Free(rm.AllHandles);
        _scene.Reliefs.Remove(rm.AllHandles);
        foreach (var texKey in rm.TextureKeys)
        {
            if (_refTextures.TryGetValue(texKey, out var rt))
            {
                rt.RefCount--;
                if (rt.RefCount <= 0)
                {
                    _refTextures.Remove(texKey);
                    _scene.Textures.Remove(rt.Texture);
                    rt.Texture.Dispose();
                }
            }
        }
    }

    private bool EnsureCellMeshesReady(LevelCell cell)
    {
        var allReady = true;
        foreach (var obj in cell.Objects)
        {
            if (string.IsNullOrWhiteSpace(obj.Mesh)) continue;
            if (!EnsureMeshRequested(obj.Mesh, isHlod: false))
                allReady = false;
        }
        return allReady;
    }

    private bool EnsureMeshRequested(string assetPath, bool isHlod)
    {
        _wantedMeshesThisFrame.Add(assetPath);
        if (_refMeshes.ContainsKey(assetPath)) return true;
        if (_requestedMeshes.Add(assetPath))
            EnqueueJob(IoJob.ForMesh(assetPath, isHlod));
        return false;
    }

    private void SpawnDetailedCell(LoadedCellState state)
    {
        var cell = state.Cell!;
        foreach (var obj in cell.Objects)
        {
            if (string.IsNullOrWhiteSpace(obj.Mesh)) continue;
            if (!_refMeshes.TryGetValue(obj.Mesh, out var rm)) continue;

            rm.RefCount++;
            state.HeldMeshPaths.Add(obj.Mesh);
            var worldMat = obj.BuildWorldMatrix();
            var subCount = rm.Lod0SubmeshMaterials.Length;
            for (var s = 0; s < subCount; s++)
            {
                var handle = rm.AllHandles[s];
                var matIdx = rm.Lod0SubmeshMaterials[s] < rm.MaterialIndices.Length
                    ? rm.MaterialIndices[rm.Lod0SubmeshMaterials[s]]
                    : rm.MaterialIndices[0];
                var instSlot = _scene.OpaqueScene.AddInstance(in worldMat, in handle, matIdx, castShadows: obj.CastShadows);
                var tracked = new TrackedInstance(instSlot);
                state.DetailedInstances.Add(tracked);
                _instanceSlotUpdaters[instSlot] = newSlot => tracked.Slot = newSlot;
            }
        }

        foreach (var light in cell.Lights)
        {
            if (_level.FindLight(light.Id) is null)
            {
                _level.Lights.Add(light);
                state.SpawnedLightIds.Add(light.Id);
            }
        }
        foreach (var decal in cell.Decals)
        {
            if (_level.FindDecal(decal.Id) is null)
            {
                _level.Decals.Add(decal);
                state.SpawnedDecalIds.Add(decal.Id);
            }
        }
        state.DetailedSpawned = true;
    }

    private void UnloadDetailedCell(LoadedCellState state)
    {
        foreach (var tracked in state.DetailedInstances)
            RemoveOpaqueInstance(tracked.Slot);
        state.DetailedInstances.Clear();

        foreach (var path in state.HeldMeshPaths)
            ReleaseRefMesh(path);
        state.HeldMeshPaths.Clear();

        foreach (var id in state.SpawnedLightIds)
        {
            var idx = _level.Lights.FindIndex(l => l.Id == id);
            if (idx >= 0) _level.Lights.RemoveAt(idx);
        }
        state.SpawnedLightIds.Clear();

        foreach (var id in state.SpawnedDecalIds)
        {
            var idx = _level.Decals.FindIndex(d => d.Id == id);
            if (idx >= 0) _level.Decals.RemoveAt(idx);
        }
        state.SpawnedDecalIds.Clear();

        state.DetailedSpawned = false;
    }

    private void SpawnHlodProxy(LoadedCellState state, string hlodPath)
    {
        if (!_refMeshes.TryGetValue(hlodPath, out var rm)) return;
        rm.RefCount++;
        state.HlodMeshPath = hlodPath;
        state.HlodMaterialIndices = rm.MaterialIndices;

        var center = _config.CellCenterXZ(state.Coord);
        var worldMat = Matrix4.CreateTranslation(center.X, 0f, center.Y);
        var subCount = rm.Lod0SubmeshMaterials.Length;
        for (var s = 0; s < subCount; s++)
        {
            var handle = rm.AllHandles[s];
            var matIdx = rm.Lod0SubmeshMaterials[s] < rm.MaterialIndices.Length
                ? rm.MaterialIndices[rm.Lod0SubmeshMaterials[s]]
                : rm.MaterialIndices[0];
            var instSlot = _scene.OpaqueScene.AddInstance(in worldMat, in handle, matIdx, castShadows: false);
            var tracked = new TrackedInstance(instSlot);
            state.HlodInstances.Add(tracked);
            _instanceSlotUpdaters[instSlot] = newSlot => tracked.Slot = newSlot;
        }
        state.HlodSpawned = true;
    }

    private void UnloadHlodProxy(LoadedCellState state)
    {
        foreach (var tracked in state.HlodInstances)
            RemoveOpaqueInstance(tracked.Slot);
        state.HlodInstances.Clear();

        if (state.HlodMeshPath is not null)
        {
            ReleaseRefMesh(state.HlodMeshPath);
            state.HlodMeshPath = null;
        }
        state.HlodMaterialIndices = [];
        state.HlodSpawned = false;
    }

    private void RemoveOpaqueInstance(int slot)
    {
        if (slot < 0 || slot >= _scene.OpaqueScene.InstanceCount) return;
        _instanceSlotUpdaters.Remove(slot);
        var movedFrom = _scene.OpaqueScene.RemoveInstance(slot);
        if (movedFrom >= 0 && _instanceSlotUpdaters.Remove(movedFrom, out var updater))
        {
            updater(slot);
            _instanceSlotUpdaters[slot] = updater;
        }
    }

    private void EnqueueJob(IoJob job)
    {
        if (!_disposed && !_jobQueue.IsAddingCompleted)
            _jobQueue.Add(job);
    }

    private void WorkerLoop()
    {
        try
        {
            foreach (var job in _jobQueue.GetConsumingEnumerable())
            {
                if (_disposed) break;
                try
                {
                    switch (job.Kind)
                    {
                        case IoJobKind.Chunk:
                        {
                            var chunk = _chunkStore?.TryReadChunk(job.Coord, _level);
                            if (chunk is not null)
                                _readyChunks.Enqueue(chunk);
                            break;
                        }
                        case IoJobKind.Cell:
                        {
                            var rel = LevelCellFile.CellRelativePath(job.Coord);
                            var bytes = ReadAssetBytes(rel);
                            var cell = bytes is not null ? LevelCellFile.Deserialize(bytes) : null;
                            _readyCells.Enqueue(new DecodedCell(job.Coord, cell));
                            break;
                        }
                        case IoJobKind.Mesh:
                        {
                            var bytes = ReadAssetBytes(job.AssetPath!);
                            if (bytes is null)
                            {
                                _readyMeshes.Enqueue(new DecodedMesh(job.AssetPath!, null, new(), job.IsHlod));
                                break;
                            }
                            using var ms = new MemoryStream(bytes, writable: false);
                            var mesh = CookedMesh.Read(ms);
                            var textures = new Dictionary<string, Ktx2Image>(StringComparer.OrdinalIgnoreCase);
                            var dir = Path.GetDirectoryName(job.AssetPath!)?.Replace('\\', '/') ?? "";
                            foreach (var mat in mesh.Materials)
                            {
                                foreach (var uri in (ReadOnlySpan<string?>)[mat.BaseColorTexture, mat.NormalTexture, mat.MetallicRoughnessTexture, mat.HeightTexture])
                                {
                                    if (string.IsNullOrWhiteSpace(uri) || textures.ContainsKey(uri)) continue;
                                    var ktxName = Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2");
                                    var relTex = string.IsNullOrEmpty(dir) ? ktxName : $"{dir}/{ktxName}";
                                    var texBytes = ReadAssetBytes(relTex) ?? ReadAssetBytes(uri);
                                    if (texBytes is null) continue;
                                    using var tms = new MemoryStream(texBytes, writable: false);
                                    textures[uri] = Ktx2Image.Read(tms);
                                }
                            }
                            _readyMeshes.Enqueue(new DecodedMesh(job.AssetPath!, mesh, textures, job.IsHlod));
                            break;
                        }
                    }
                }
                catch
                {
                    if (job.Kind == IoJobKind.Cell) _readyCells.Enqueue(new DecodedCell(job.Coord, null));
                    else if (job.Kind == IoJobKind.Mesh) _readyMeshes.Enqueue(new DecodedMesh(job.AssetPath!, null, new(), job.IsHlod));
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private byte[]? ReadAssetBytes(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        if (_archive is not null)
        {
            lock (_archiveLock)
                return _archive.Contains(normalized) ? _archive.ReadBytes(normalized) : null;
        }
        if (_levelFolder is not null)
        {
            var full = Path.Combine(_levelFolder, normalized);
            return File.Exists(full) ? File.ReadAllBytes(full) : null;
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _jobQueue.CompleteAdding();
        if (_worker.IsAlive) _worker.Join(TimeSpan.FromSeconds(2));
        _jobQueue.Dispose();

        // Cleanly release all currently streamed cells and proxies.
        foreach (var state in _cells.Values)
        {
            if (state.DetailedSpawned) UnloadDetailedCell(state);
            if (state.HlodSpawned) UnloadHlodProxy(state);
        }
        _cells.Clear();
        if (_ownsArchive) _archive?.Dispose();
    }

    private enum IoJobKind { Chunk, Cell, Mesh }

    private readonly record struct IoJob(IoJobKind Kind, Vector2i Coord, string? AssetPath, bool IsHlod)
    {
        public static IoJob ForChunk(Vector2i c) => new(IoJobKind.Chunk, c, null, false);
        public static IoJob ForCell(Vector2i c) => new(IoJobKind.Cell, c, null, false);
        public static IoJob ForMesh(string path, bool isHlod) => new(IoJobKind.Mesh, default, path, isHlod);
    }

    private readonly record struct DecodedCell(Vector2i Coord, LevelCell? Cell);
    private readonly record struct DecodedMesh(string AssetPath, CookedMesh? Mesh, Dictionary<string, Ktx2Image> Textures, bool IsHlod);

    private sealed class TrackedInstance(int slot)
    {
        public int Slot = slot;
    }

    private sealed class LoadedCellState(Vector2i coord)
    {
        public Vector2i Coord { get; } = coord;
        public LevelCell? Cell;
        public bool DetailedSpawned;
        public bool HlodSpawned;
        public string? HlodMeshPath;
        public uint[] HlodMaterialIndices = [];
        public List<TrackedInstance> DetailedInstances { get; } = [];
        public List<TrackedInstance> HlodInstances { get; } = [];
        public List<string> HeldMeshPaths { get; } = [];
        public List<Guid> SpawnedLightIds { get; } = [];
        public List<Guid> SpawnedDecalIds { get; } = [];
    }

    private sealed class RefMesh(
        string path,
        MeshHandle[] allHandles,
        int[] lod0SubmeshMaterials,
        uint[] materialIndices,
        string[] textureKeys,
        bool isHlod)
    {
        public string Path { get; } = path;
        public MeshHandle[] AllHandles { get; } = allHandles;
        public int[] Lod0SubmeshMaterials { get; } = lod0SubmeshMaterials;
        public uint[] MaterialIndices { get; } = materialIndices;
        public string[] TextureKeys { get; } = textureKeys;
        public bool IsHlod { get; } = isHlod;
        public int RefCount;
    }

    private sealed class RefTexture(string key, GPUTexture texture)
    {
        public string Key { get; } = key;
        public GPUTexture Texture { get; } = texture;
        public int RefCount;
    }
}
