using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenTK.Mathematics;
using Sundex.Audio;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Lightweight header metadata read by in-game map pickers without loading chunks or assets.</summary>
public sealed record LevelMetadata(Guid Id, string Name, string Author, string Description, IReadOnlyList<string> Tags);

/// <summary>
///     Atomic save and strictly validated load for Sundex level folders (<c>level.snx.json</c> + <c>chunks.snx.bin</c>, and
///     <c>ground.snx.bin</c> for measured ground) and packed <c>.snx.lvl</c> shipping archives. Loading also reads version 1 folders (<c>level.json</c> + <c>chunks.bin</c>);
///     saving always writes version 2.
/// </summary>
public static class LevelFile
{
    public const string ManifestFileName = "level.snx.json";
    public const string ChunksFileName = "chunks.snx.bin";
    public const string GroundFileName = "ground.snx.bin";
    public const string PlotsFileName = "plots.snx.bin";
    public const string ChunksOnTopFileName = "chunks-on-top.snx.bin";
    public const string LegacyManifestFileName = "level.json";
    public const string LegacyChunksFileName = "chunks.bin";
    public const string AssetsDirName = "Assets";
    public const string GraphsDirName = "Graphs";
    public const string GraphExtension = ".snx.graph";
    public const string BundleExtension = SnxArchive.LevelExtension;

    /// <summary>The editor's recovery snapshots inside a level folder, left out of exports.</summary>
    public const string AutosaveDirName = ".autosave";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Atomically writes <c>level.snx.json</c> and <c>chunks.snx.bin</c> into <paramref name="folderPath" />.</summary>
    public static void Save(Level level, string folderPath)
    {
        Capture(level).WriteTo(folderPath);
        level.FolderPath = Path.GetFullPath(folderPath);
    }

    /// <summary>
    ///     Copies what <see cref="Save" /> writes out of <paramref name="level" />, validating it. Call it on the thread
    ///     that edits the level; the snapshot can then be written from any thread.
    /// </summary>
    public static LevelSnapshot Capture(Level level)
    {
        ArgumentNullException.ThrowIfNull(level);
        ValidateBeforeSave(level);
        var chunks = new List<LevelChunk>(level.ChunkCount);
        chunks.AddRange(level.Chunks);
        chunks.Sort((a, b) => a.Coord.Y != b.Coord.Y ? a.Coord.Y.CompareTo(b.Coord.Y) : a.Coord.X.CompareTo(b.Coord.X));
        var removed = level.SavedGraphs.Where(path => !level.Graphs.ContainsKey(path)).ToArray();
        level.SavedGraphs.UnionWith(level.Graphs.Keys);
        return new LevelSnapshot(ToDto(level), chunks, [.. level.ChunksOnTop], level.Ground, level.Plots, [.. level.Graphs], removed);
    }

    /// <summary>A level's saved state, taken by <see cref="Capture" />.</summary>
    public sealed class LevelSnapshot
    {
        private readonly LevelDto _dto;
        private readonly List<LevelChunk> _chunks;
        private readonly List<LevelChunk> _onTop;

        private readonly RealGround? _ground;
        private readonly LevelPlots? _plots;

        private readonly KeyValuePair<string, string>[] _graphs;
        private readonly string[] _removedGraphs;

        internal LevelSnapshot(LevelDto dto, List<LevelChunk> chunks, List<LevelChunk> onTop, RealGround? ground, LevelPlots? plots,
            KeyValuePair<string, string>[] graphs, string[] removedGraphs)
        {
            _graphs = graphs;
            _removedGraphs = removedGraphs;
            _dto = dto;
            _ground = ground;
            _plots = plots;
            _chunks = chunks;
            _onTop = onTop;
        }

        /// <summary>Changes the paths of the level's libraries in what is written.</summary>
        public void ChangeImportPaths(Func<LevelImport, string> pathOf)
        {
            foreach (var import in _dto.Imports ?? []) import.Path = pathOf(new LevelImport(import.Path ?? "", import.Alias));
        }

        /// <summary>Serializes the level manifest JSON bytes.</summary>
        public byte[] SerializeManifestBytes() => JsonSerializer.SerializeToUtf8Bytes(_dto, JsonOptions);

        /// <summary>Serializes the chunks in v2 random-access indexed format.</summary>
        public byte[] SerializeChunksV2Bytes()
        {
            using var ms = new MemoryStream();
            LevelChunkStore.WriteV2(ms, _chunks);
            return ms.ToArray();
        }

        /// <summary>Serializes what was edited on top of the splines like the chunks, or gives null when nothing was.</summary>
        public byte[]? SerializeChunksOnTopBytes()
        {
            if (_onTop.Count == 0) return null;
            using var ms = new MemoryStream();
            LevelChunkStore.WriteV2(ms, _onTop);
            return ms.ToArray();
        }

        /// <summary>
        ///     Atomically writes the level into <paramref name="folderPath" />, then removes the version 1 files the
        ///     new ones replace.
        /// </summary>
        public void WriteTo(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
                throw new ArgumentException("Folder path cannot be empty.", nameof(folderPath));

            var fullFolder = Path.GetFullPath(folderPath);
            Directory.CreateDirectory(fullFolder);

            // Before the manifest, which says which there are.
            var groundPath = Path.Combine(fullFolder, GroundFileName);
            var plotsPath = Path.Combine(fullFolder, PlotsFileName);
            if (_ground is not null) WriteAtomic(groundPath, _ground.Encode());
            if (_plots is not null) WriteAtomic(plotsPath, _plots.Encode());
            foreach (var (path, json) in _graphs)
            {
                var graphPath = ResolveAssetPath(fullFolder, path);
                Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);
                WriteAtomic(graphPath, Encoding.UTF8.GetBytes(json));
            }
            WriteAtomic(Path.Combine(fullFolder, ManifestFileName), SerializeManifestBytes());
            if (_ground is null) TryDelete(groundPath);
            if (_plots is null) TryDelete(plotsPath);
            foreach (var path in _removedGraphs) TryDelete(ResolveAssetPath(fullFolder, path));

            var onTopPath = Path.Combine(fullFolder, ChunksOnTopFileName);
            if (SerializeChunksOnTopBytes() is { } onTop) WriteAtomic(onTopPath, onTop);
            else TryDelete(onTopPath);

            var chunksPath = Path.Combine(fullFolder, ChunksFileName);
            var chunksTmp = chunksPath + ".tmp";
            try
            {
                using (var fs = new FileStream(chunksTmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    LevelChunkStore.WriteV2(fs, _chunks);
                }
                File.Move(chunksTmp, chunksPath, overwrite: true);
            }
            catch
            {
                TryDelete(chunksTmp);
                throw;
            }

            TryDelete(Path.Combine(fullFolder, LegacyManifestFileName));
            TryDelete(Path.Combine(fullFolder, LegacyChunksFileName));
        }
    }

    /// <summary>True when <paramref name="path" /> is a level folder or a packed <c>.snx.lvl</c> bundle.</summary>
    public static bool IsLevelFolder(string path) =>
        (File.Exists(path) && path.EndsWith(BundleExtension, StringComparison.OrdinalIgnoreCase))
        || File.Exists(Path.Combine(path, ManifestFileName))
        || File.Exists(Path.Combine(path, LegacyManifestFileName));

    /// <summary>Reads only the metadata header of a level folder or <c>.snx.lvl</c> archive.</summary>
    public static LevelMetadata ReadMetadata(string path)
    {
        var full = Path.GetFullPath(path);
        byte[] json;
        if (File.Exists(full) && full.EndsWith(BundleExtension, StringComparison.OrdinalIgnoreCase))
        {
            using var archive = SnxArchive.Open(full);
            json = archive.ReadBytes(ManifestFileName);
        }
        else
        {
            var dir = File.Exists(full) ? Path.GetDirectoryName(full)! : full;
            var manifest = Path.Combine(dir, ManifestFileName);
            if (!File.Exists(manifest)) manifest = Path.Combine(dir, LegacyManifestFileName);
            json = File.ReadAllBytes(manifest);
        }
        var dto = JsonSerializer.Deserialize<LevelDto>(json, JsonOptions)
                  ?? throw new InvalidDataException("Manifest deserialized to null.");
        var name = (dto.Version == 1 ? dto.Name : dto.Metadata?.Name) is { Length: > 0 } n ? n : "Untitled";
        return new LevelMetadata(
            dto.Metadata?.Id ?? StableGuid("sundex-v1-level:" + name),
            name,
            dto.Metadata?.Author ?? "",
            dto.Metadata?.Description ?? "",
            dto.Metadata?.Tags is { } t ? ReadTags(t, "metadata.tags") : []);
    }

    /// <summary>Reads <c>preview.png</c> bytes from a level folder or <c>.snx.lvl</c> archive, or null if absent.</summary>
    public static byte[]? ReadPreviewPng(string path)
    {
        var full = Path.GetFullPath(path);
        if (File.Exists(full) && full.EndsWith(BundleExtension, StringComparison.OrdinalIgnoreCase))
        {
            using var archive = SnxArchive.Open(full);
            return archive.Contains(LevelExporter.PreviewFileName) ? archive.ReadBytes(LevelExporter.PreviewFileName) : null;
        }
        var dir = File.Exists(full) ? Path.GetDirectoryName(full)! : full;
        var previewPath = Path.Combine(dir, LevelExporter.PreviewFileName);
        return File.Exists(previewPath) ? File.ReadAllBytes(previewPath) : null;
    }

    /// <summary>
    ///     Loads and validates a level folder (or its manifest file) or a packed <c>.snx.lvl</c> archive,
    ///     rejecting corrupt or out-of-bounds files with <see cref="InvalidDataException" />.
    ///     Pass <paramref name="loadChunks" /> = <c>false</c> to load only the manifest for radius-based streaming.
    /// </summary>
    public static Level Load(string path, bool loadChunks = true)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Level path cannot be empty.", nameof(path));

        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath) && fullPath.EndsWith(BundleExtension, StringComparison.OrdinalIgnoreCase))
            return LoadFromArchive(fullPath, loadChunks);

        var fullFolder = File.Exists(fullPath) ? Path.GetDirectoryName(fullPath)! : fullPath;
        var manifestPath = Path.Combine(fullFolder, ManifestFileName);
        if (!File.Exists(manifestPath))
            manifestPath = Path.Combine(fullFolder, LegacyManifestFileName);
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"Level manifest not found in {fullFolder}", Path.Combine(fullFolder, ManifestFileName));

        var manifestName = Path.GetFileName(manifestPath);
        LevelDto? dto;
        try
        {
            var json = File.ReadAllBytes(manifestPath);
            dto = JsonSerializer.Deserialize<LevelDto>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid {manifestName}: {ex.Message}", ex);
        }
        if (dto is null)
            throw new InvalidDataException($"{manifestName} deserialized to null.");

        var level = FromDto(dto, out var stamps);
        level.FolderPath = fullFolder;
        if (dto.Base?.Ground == true)
        {
            var groundPath = Path.Combine(fullFolder, GroundFileName);
            if (!File.Exists(groundPath)) throw new InvalidDataException($"{GroundFileName} is missing in {fullFolder}.");
            level.Ground = RealGround.Decode(File.ReadAllBytes(groundPath));
        }
        if (dto.Base?.Plots == true)
        {
            var plotsPath = Path.Combine(fullFolder, PlotsFileName);
            if (!File.Exists(plotsPath)) throw new InvalidDataException($"{PlotsFileName} is missing in {fullFolder}.");
            level.Plots = LevelPlots.Decode(File.ReadAllBytes(plotsPath));
        }
        var graphsDir = Path.Combine(fullFolder, GraphsDirName);
        if (Directory.Exists(graphsDir))
            foreach (var file in Directory.EnumerateFiles(graphsDir, "*" + GraphExtension, SearchOption.AllDirectories))
                level.Graphs[Path.GetRelativePath(fullFolder, file).Replace('\\', '/')] = File.ReadAllText(file);
        level.SavedGraphs.UnionWith(level.Graphs.Keys);

        var onTopPath = Path.Combine(fullFolder, ChunksOnTopFileName);
        var onTop = File.Exists(onTopPath) ? File.ReadAllBytes(onTopPath) : null;
        List<LevelChunk> chunks = [];
        if (loadChunks)
        {
            var chunksPath = Path.Combine(fullFolder, ChunksFileName);
            if (!File.Exists(chunksPath))
                chunksPath = Path.Combine(fullFolder, LegacyChunksFileName);
            if (File.Exists(chunksPath))
            {
                using var fs = new FileStream(chunksPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                chunks = LevelChunkStore.ReadAllFromStream(fs, level, Path.GetFileName(chunksPath));
            }
        }
        LoadGround(level, chunks, onTop, stamps, loadChunks);
        return level;
    }

    private static void LoadGround(Level level, List<LevelChunk> chunks, byte[]? onTop, Dictionary<Guid, SampledStamp> stamps, bool all)
    {
        using var stream = onTop is null ? null : new MemoryStream(onTop, writable: false);
        level.LoadChunks(chunks, stream is null ? null : LevelChunkStore.ReadAllFromStream(stream, level, ChunksOnTopFileName));
        // Without its chunks, a level from before the splines were kept out of them just draws those as they are.
        if (stamps.Count > 0 && all) SampledStamp.Upgrade(level, stamps);
        level.SyncSplines();
    }

    /// <summary>
    ///     Opens the v2 random-access <see cref="LevelChunkStore" /> backing <paramref name="level" /> (from its
    ///     <c>.snx.lvl</c> archive or folder), or returns null if the level has no v2 chunk store on disk.
    /// </summary>
    public static LevelChunkStore? OpenChunkStore(Level level)
    {
        ArgumentNullException.ThrowIfNull(level);
        if (level.ArchivePath is { Length: > 0 } archivePath && File.Exists(archivePath))
        {
            var archive = SnxArchive.Open(archivePath);
            if (!archive.Contains(ChunksFileName))
            {
                archive.Dispose();
                return null;
            }
            var stream = archive.OpenEntryStream(ChunksFileName, ownsArchive: true);
            var store = LevelChunkStore.TryOpenV2(stream, ownsStream: true);
            if (store is null) stream.Dispose();
            return store;
        }
        if (level.FolderPath is { Length: > 0 } folder)
        {
            var chunksPath = Path.Combine(folder, ChunksFileName);
            if (File.Exists(chunksPath))
                return LevelChunkStore.TryOpenV2(chunksPath);
        }
        return null;
    }

    private static Level LoadFromArchive(string archivePath, bool loadChunks)
    {
        using var archive = SnxArchive.Open(archivePath);
        if (!archive.Contains(ManifestFileName))
            throw new InvalidDataException($"Level archive '{archivePath}' is missing {ManifestFileName}.");

        LevelDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<LevelDto>(archive.ReadBytes(ManifestFileName), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid {ManifestFileName} in '{archivePath}': {ex.Message}", ex);
        }
        if (dto is null)
            throw new InvalidDataException($"{ManifestFileName} deserialized to null.");

        var level = FromDto(dto, out var stamps);
        level.FolderPath = Path.GetDirectoryName(archivePath);
        level.ArchivePath = archivePath;
        if (dto.Base?.Ground == true)
        {
            if (!archive.Contains(GroundFileName)) throw new InvalidDataException($"Level archive '{archivePath}' is missing {GroundFileName}.");
            level.Ground = RealGround.Decode(archive.ReadBytes(GroundFileName));
        }
        if (dto.Base?.Plots == true)
        {
            if (!archive.Contains(PlotsFileName)) throw new InvalidDataException($"Level archive '{archivePath}' is missing {PlotsFileName}.");
            level.Plots = LevelPlots.Decode(archive.ReadBytes(PlotsFileName));
        }
        foreach (var entry in archive.Entries)
            if (entry.Path.StartsWith(GraphsDirName + "/", StringComparison.Ordinal) && entry.Path.EndsWith(GraphExtension, StringComparison.OrdinalIgnoreCase))
                level.Graphs[entry.Path] = Encoding.UTF8.GetString(archive.ReadBytes(entry.Path));

        List<LevelChunk> chunks = [];
        if (loadChunks && archive.Contains(ChunksFileName))
        {
            using var chunksStream = archive.OpenRead(ChunksFileName);
            chunks = LevelChunkStore.ReadAllFromStream(chunksStream, level, ChunksFileName);
        }
        LoadGround(level, chunks, archive.Contains(ChunksOnTopFileName) ? archive.ReadBytes(ChunksOnTopFileName) : null, stamps, loadChunks);

        return level;
    }

    /// <summary>Validates that a relative asset path stays strictly inside the level folder.</summary>
    public static string ResolveAssetPath(string levelFolder, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new InvalidDataException("Asset path cannot be empty.");
        if (Path.IsPathRooted(relativePath))
            throw new InvalidDataException($"Asset path must be relative to the level folder: '{relativePath}'.");

        var normalized = relativePath.Replace('\\', '/');
        if (normalized.Contains('\0'))
            throw new InvalidDataException("Asset path contains null character.");

        var rootFull = Path.GetFullPath(levelFolder);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;

        var combined = Path.GetFullPath(Path.Combine(rootFull, normalized));
        if (!combined.StartsWith(rootFull, StringComparison.Ordinal))
            throw new InvalidDataException($"Asset path escapes level folder: '{relativePath}'.");

        return combined;
    }

    private static void ValidateBeforeSave(Level level)
    {
        if (level.ChunkCount > Level.MaxChunks)
            throw new InvalidOperationException($"Level has {level.ChunkCount} chunks, exceeding limit {Level.MaxChunks}.");

        LevelAssetResolver.Validate(level.Imports);
        foreach (var mat in level.Materials.CustomMaterials)
        {
            if (mat.AlbedoTexture.Length > 0) LevelAssetResolver.ValidateReference(mat.AlbedoTexture, level.Imports);
            if (mat.NormalTexture.Length > 0) LevelAssetResolver.ValidateReference(mat.NormalTexture, level.Imports);
            if (mat.OrmTexture.Length > 0) LevelAssetResolver.ValidateReference(mat.OrmTexture, level.Imports);
            if (mat.HeightTexture.Length > 0) LevelAssetResolver.ValidateReference(mat.HeightTexture, level.Imports);
        }
        foreach (var obj in level.Objects)
        {
            if (!string.IsNullOrEmpty(obj.Mesh))
                LevelAssetResolver.ValidateReference(obj.Mesh, level.Imports);
            if (!IsFinite(obj.Position) || !IsFinite(obj.Rotation) || !IsFinite(obj.Scale))
                throw new InvalidDataException($"Object '{obj.Name}' has non-finite transform values.");
            if (!float.IsFinite(obj.ClearVegetationPadding) || obj.ClearVegetationPadding < 0f)
                throw new InvalidDataException($"Object '{obj.Name}' has invalid clearVegetationPadding.");
            if (obj.Components.Count > 0)
            {
                var seenTypes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var comp in obj.Components)
                {
                    if (string.IsNullOrWhiteSpace(comp.Type))
                        throw new InvalidDataException($"Object '{obj.Name}' has a component with an empty type ID.");
                    if (!seenTypes.Add(comp.Type))
                        throw new InvalidDataException($"Object '{obj.Name}' has duplicate component type '{comp.Type}'.");
                }
            }
        }
        foreach (var spline in level.Splines)
        {
            if (spline.ScatterMesh.Length > 0) LevelAssetResolver.ValidateReference(spline.ScatterMesh, level.Imports);
            foreach (var pt in spline.Points)
                if (!IsFinite(pt.Position) || !IsFinite(pt.TangentIn) || !IsFinite(pt.TangentOut))
                    throw new InvalidDataException($"Spline '{spline.Name}' has non-finite point coordinates.");
        }
        foreach (var light in level.Lights)
        {
            if (!IsFinite(light.Position) || !IsFinite(light.Rotation) || !IsFinite(light.Color)
                || !float.IsFinite(light.Intensity) || light.Intensity < 0f
                || !float.IsFinite(light.Radius) || light.Radius <= 0f)
                throw new InvalidDataException($"Light '{light.Name}' has invalid parameters.");
        }
        foreach (var vol in level.Volumes)
        {
            if (!IsFinite(vol.Position) || !IsFinite(vol.Rotation) || !IsFinite(vol.Extents)
                || vol.Extents.X <= 0f || vol.Extents.Y <= 0f || vol.Extents.Z <= 0f)
                throw new InvalidDataException($"Volume '{vol.Name}' has invalid geometry.");
            if (vol.Kind == LevelVolumeKind.Audio && vol.TryGetString("ambientClip", out var ambClip) && !string.IsNullOrWhiteSpace(ambClip))
                LevelAssetResolver.ValidateReference(ambClip, level.Imports);
        }
        foreach (var em in level.AudioEmitters)
        {
            if (!string.IsNullOrWhiteSpace(em.Clip))
                LevelAssetResolver.ValidateReference(em.Clip, level.Imports);
            if (!IsFinite(em.Position)
                || !float.IsFinite(em.Volume) || em.Volume < 0f
                || !float.IsFinite(em.Pitch) || em.Pitch <= 0f
                || !float.IsFinite(em.MinDistance) || em.MinDistance <= 0f
                || !float.IsFinite(em.MaxDistance) || em.MaxDistance < em.MinDistance
                || !float.IsFinite(em.Rolloff) || em.Rolloff < 0f)
                throw new InvalidDataException($"Audio emitter '{em.Name}' has invalid parameters.");
        }
        foreach (var wb in level.WaterBodies)
        {
            if (!float.IsFinite(wb.Elevation)
                || !float.IsFinite(wb.Center.X) || !float.IsFinite(wb.Center.Y)
                || !float.IsFinite(wb.HalfExtents.X) || !float.IsFinite(wb.HalfExtents.Y)
                || !float.IsFinite(wb.WaveScale) || wb.WaveScale < 0f
                || !float.IsFinite(wb.Clarity) || wb.Clarity <= 0f
                || !IsFinite(wb.ShallowColor) || !IsFinite(wb.DeepColor)
                || !float.IsFinite(wb.FoamThreshold) || wb.FoamThreshold < 0f
                || !float.IsFinite(wb.FlowSpeed)
                || !float.IsFinite(wb.RefractionStrength) || wb.RefractionStrength < 0f
                || !float.IsFinite(wb.Roughness) || wb.Roughness < 0f || wb.Roughness > 1f)
                throw new InvalidDataException($"Water body '{wb.Name}' has invalid parameters.");
            if (wb.Kind == WaterBodyKind.Lake && wb.Polygon.Count < 3 && (wb.HalfExtents.X <= 0f || wb.HalfExtents.Y <= 0f))
                throw new InvalidDataException($"Lake '{wb.Name}' requires positive halfExtents or at least 3 polygon vertices.");
            foreach (var pt in wb.Polygon)
                if (!float.IsFinite(pt.X) || !float.IsFinite(pt.Y))
                    throw new InvalidDataException($"Water body '{wb.Name}' has non-finite polygon vertex.");
        }
        foreach (var inst in level.PrefabInstances)
        {
            if (string.IsNullOrWhiteSpace(inst.PrefabPath))
                throw new InvalidDataException($"Prefab instance '{inst.Name}' has empty prefab path.");
            LevelAssetResolver.ValidateReference(inst.PrefabPath, level.Imports);
            if (!IsFinite(inst.Position) || !IsFinite(inst.Rotation) || !IsFinite(inst.Scale))
                throw new InvalidDataException($"Prefab instance '{inst.Name}' has non-finite transform.");
        }
    }

    private static void WriteAtomic(string destinationPath, byte[] bytes)
    {
        var tmpPath = destinationPath + ".tmp";
        try
        {
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, destinationPath, overwrite: true);
        }
        catch
        {
            TryDelete(tmpPath);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* ignore cleanup failure */ }
    }

    internal static LevelDto ToDto(Level level)
    {
        var materials = new List<MaterialDto>();
        foreach (var mat in level.Materials.CustomMaterials)
        {
            materials.Add(new MaterialDto
            {
                Id = mat.Id,
                Name = mat.Name,
                Variant = SurfaceMaterial.VariantToJson(mat.Variant),
                Low = [mat.Low.X, mat.Low.Y, mat.Low.Z],
                High = [mat.High.X, mat.High.Y, mat.High.Z],
                Accent = [mat.Accent.X, mat.Accent.Y, mat.Accent.Z],
                Secondary = [mat.Secondary.X, mat.Secondary.Y, mat.Secondary.Z],
                Roughness = mat.Roughness,
                RoughnessHigh = mat.RoughnessHigh,
                Grass = mat.Grass,
                Trees = mat.Trees,
                GrassHeight = mat.GrassHeight != 1f ? mat.GrassHeight : null,
                Snow = mat.Snow,
                Scale = mat.Settings.Scale,
                WarpStrength = mat.Settings.WarpStrength,
                DisplacementHeight = mat.Settings.DisplacementHeight,
                NormalIntensity = mat.Settings.NormalIntensity,
                NoiseOctaves = (int)mat.Settings.NoiseOctaves,
                UnderstoryWeight = mat.UnderstoryWeight,
                Extra0 = mat.Extra0,
                FootstepTag = mat.FootstepTag.Length > 0 ? mat.FootstepTag : null,
                AlbedoTexture = mat.AlbedoTexture.Length > 0 ? mat.AlbedoTexture.Replace('\\', '/') : null,
                NormalTexture = mat.NormalTexture.Length > 0 ? mat.NormalTexture.Replace('\\', '/') : null,
                OrmTexture = mat.OrmTexture.Length > 0 ? mat.OrmTexture.Replace('\\', '/') : null,
                HeightTexture = mat.HeightTexture.Length > 0 ? mat.HeightTexture.Replace('\\', '/') : null,
                TileMeters = mat.Variant == SurfaceMaterialVariant.Textured ? mat.TileMeters : null
            });
        }

        var objects = new List<ObjectDto>(level.Objects.Count);
        foreach (var o in level.Objects)
        {
            objects.Add(new ObjectDto
            {
                Id = o.Id,
                ParentId = o.ParentId,
                PrefabInstanceId = o.PrefabInstanceId,
                PrefabMemberId = o.PrefabMemberId,
                Spline = ToSplineLinkDto(o.SplineLink),
                Name = o.Name,
                Mesh = o.Mesh,
                Position = [o.Position.X, o.Position.Y, o.Position.Z],
                Rotation = [o.Rotation.X, o.Rotation.Y, o.Rotation.Z],
                Scale = JsonSerializer.SerializeToElement(new[] { o.Scale.X, o.Scale.Y, o.Scale.Z }),
                Layer = o.Layer.Length > 0 ? o.Layer : null,
                Tags = o.Tags.Count > 0 ? [.. o.Tags] : null,
                Static = o.Static ? null : false,
                CastShadows = o.CastShadows,
                AlwaysLoaded = o.AlwaysLoaded ? true : null,
                Collider = ColliderToJson(o.Collider),
                ClearVegetationPadding = o.ClearVegetationPadding > 0f ? o.ClearVegetationPadding : null,
                Properties = o.Properties.Count > 0 ? new Dictionary<string, JsonElement>(o.Properties) : null,
                Components = o.Components.Count > 0 ? ToComponentDtos(o.Components) : null,
                Graphs = LevelGraphRef.ToDtos(o.Graphs)
            });
        }

        List<LightDto>? lights = null;
        if (level.Lights.Count > 0)
        {
            lights = new List<LightDto>(level.Lights.Count);
            foreach (var l in level.Lights)
            {
                lights.Add(new LightDto
                {
                    Id = l.Id,
                    ParentId = l.ParentId,
                    PrefabInstanceId = l.PrefabInstanceId,
                    PrefabMemberId = l.PrefabMemberId,
                    Name = l.Name,
                    Type = l.Type == LevelLightType.Spot ? "spot" : "point",
                    Position = [l.Position.X, l.Position.Y, l.Position.Z],
                    Rotation = l.Rotation != Vector3.Zero ? [l.Rotation.X, l.Rotation.Y, l.Rotation.Z] : null,
                    Color = [l.Color.X, l.Color.Y, l.Color.Z],
                    Intensity = l.Intensity,
                    Radius = l.Radius,
                    InnerConeDegrees = l.Type == LevelLightType.Spot ? l.InnerConeDegrees : null,
                    OuterConeDegrees = l.Type == LevelLightType.Spot ? l.OuterConeDegrees : null,
                    NightOnly = l.NightOnly ? true : null,
                    TimeCurve = l.TimeCurve is { } tc ? new LightTimeCurveDto { StartHour = tc.StartHour, EndHour = tc.EndHour, FadeHours = tc.FadeHours } : null,
                    Enabled = l.Enabled ? null : false,
                    Tags = l.Tags.Count > 0 ? [.. l.Tags] : null,
                    Properties = l.Properties.Count > 0 ? new Dictionary<string, JsonElement>(l.Properties) : null
                });
            }
        }

        List<VolumeDto>? volumes = null;
        if (level.Volumes.Count > 0)
        {
            volumes = new List<VolumeDto>(level.Volumes.Count);
            foreach (var v in level.Volumes)
            {
                volumes.Add(new VolumeDto
                {
                    Id = v.Id,
                    ParentId = v.ParentId,
                    PrefabInstanceId = v.PrefabInstanceId,
                    PrefabMemberId = v.PrefabMemberId,
                    Name = v.Name,
                    Kind = VolumeKindToJson(v.Kind),
                    Shape = VolumeShapeToJson(v.Shape),
                    Position = [v.Position.X, v.Position.Y, v.Position.Z],
                    Rotation = v.Rotation != Vector3.Zero ? [v.Rotation.X, v.Rotation.Y, v.Rotation.Z] : null,
                    Extents = [v.Extents.X, v.Extents.Y, v.Extents.Z],
                    Polygon = v.Polygon.Count > 0 ? v.Polygon.Select(p => new[] { p.X, p.Y }).ToList() : null,
                    Tags = v.Tags.Count > 0 ? [.. v.Tags] : null,
                    Properties = v.Properties.Count > 0 ? new Dictionary<string, JsonElement>(v.Properties) : null
                });
            }
        }

        List<AudioEmitterDto>? audioEmitters = null;
        if (level.AudioEmitters.Count > 0)
        {
            audioEmitters = new List<AudioEmitterDto>(level.AudioEmitters.Count);
            foreach (var e in level.AudioEmitters)
            {
                audioEmitters.Add(new AudioEmitterDto
                {
                    Id = e.Id,
                    ParentId = e.ParentId,
                    PrefabInstanceId = e.PrefabInstanceId,
                    PrefabMemberId = e.PrefabMemberId,
                    Name = e.Name,
                    Clip = e.Clip.Replace('\\', '/'),
                    Position = [e.Position.X, e.Position.Y, e.Position.Z],
                    Volume = e.Volume,
                    Pitch = e.Pitch,
                    MinDistance = e.MinDistance,
                    MaxDistance = e.MaxDistance,
                    Rolloff = e.Rolloff,
                    Attenuation = AttenuationToJson(e.Attenuation),
                    Looping = e.Looping,
                    Occlude = e.Occlude,
                    NightOnly = e.NightOnly ? true : null,
                    Enabled = e.Enabled ? null : false,
                    Tags = e.Tags.Count > 0 ? [.. e.Tags] : null,
                    Properties = e.Properties.Count > 0 ? new Dictionary<string, JsonElement>(e.Properties) : null
                });
            }
        }

        List<WaterBodyDto>? waterBodies = null;
        if (level.WaterBodies.Count > 0)
        {
            waterBodies = new List<WaterBodyDto>(level.WaterBodies.Count);
            foreach (var w in level.WaterBodies)
            {
                waterBodies.Add(new WaterBodyDto
                {
                    Id = w.Id,
                    Name = w.Name,
                    Kind = WaterKindToJson(w.Kind),
                    Elevation = w.Elevation,
                    Center = [w.Center.X, w.Center.Y],
                    HalfExtents = [w.HalfExtents.X, w.HalfExtents.Y],
                    Polygon = w.Polygon.Count > 0 ? w.Polygon.Select(p => new[] { p.X, p.Y }).ToList() : null,
                    SplineId = w.SplineId,
                    WaveScale = w.WaveScale,
                    Clarity = w.Clarity,
                    ShallowColor = [w.ShallowColor.X, w.ShallowColor.Y, w.ShallowColor.Z],
                    DeepColor = [w.DeepColor.X, w.DeepColor.Y, w.DeepColor.Z],
                    FoamThreshold = w.FoamThreshold,
                    FlowSpeed = w.FlowSpeed,
                    RefractionStrength = w.RefractionStrength,
                    Roughness = w.Roughness,
                    Tags = w.Tags.Count > 0 ? [.. w.Tags] : null,
                    Enabled = w.Enabled ? null : false
                });
            }
        }

        List<DecalDto>? decals = null;
        if (level.Decals.Count > 0)
        {
            decals = new List<DecalDto>(level.Decals.Count);
            foreach (var d in level.Decals)
            {
                decals.Add(new DecalDto
                {
                    Id = d.Id,
                    Name = d.Name,
                    Position = [d.Position.X, d.Position.Y, d.Position.Z],
                    Rotation = [d.Rotation.X, d.Rotation.Y, d.Rotation.Z],
                    Scale = [d.Scale.X, d.Scale.Y, d.Scale.Z],
                    AlbedoTexture = string.IsNullOrEmpty(d.AlbedoTexture) ? null : d.AlbedoTexture,
                    NormalTexture = string.IsNullOrEmpty(d.NormalTexture) ? null : d.NormalTexture,
                    OrmTexture = string.IsNullOrEmpty(d.OrmTexture) ? null : d.OrmTexture,
                    TintAndOpacity = [d.TintAndOpacity.X, d.TintAndOpacity.Y, d.TintAndOpacity.Z, d.TintAndOpacity.W],
                    Priority = d.Priority,
                    FadeAngleCos = d.FadeAngleCos,
                    Channels = (uint)d.Channels,
                    Enabled = d.Enabled ? null : false
                });
            }
        }

        List<ProbeDto>? probes = null;
        if (level.Probes.Count > 0)
        {
            probes = new List<ProbeDto>(level.Probes.Count);
            foreach (var p in level.Probes)
            {
                probes.Add(new ProbeDto
                {
                    Id = p.Id,
                    Name = p.Name,
                    Position = [p.Position.X, p.Position.Y, p.Position.Z],
                    Rotation = [p.Rotation.X, p.Rotation.Y, p.Rotation.Z],
                    HalfExtents = [p.HalfExtents.X, p.HalfExtents.Y, p.HalfExtents.Z],
                    BlendDistance = p.BlendDistance,
                    Priority = p.Priority,
                    Intensity = p.Intensity,
                    IsSphere = p.IsSphere ? true : null,
                    Enabled = p.Enabled ? null : false,
                    CubemapPath = string.IsNullOrEmpty(p.CubemapPath) ? null : p.CubemapPath,
                    ShCoefficients = p.ShCoefficients is { Length: 27 } ? [.. p.ShCoefficients] : null
                });
            }
        }

        List<OffMeshLinkDto>? offMeshLinks = null;
        if (level.OffMeshLinks.Count > 0)
        {
            offMeshLinks = new List<OffMeshLinkDto>(level.OffMeshLinks.Count);
            foreach (var link in level.OffMeshLinks)
            {
                offMeshLinks.Add(new OffMeshLinkDto
                {
                    Id = link.Id,
                    Name = link.Name,
                    Start = [link.Start.X, link.Start.Y, link.Start.Z],
                    End = [link.End.X, link.End.Y, link.End.Z],
                    Radius = link.Radius,
                    Bidirectional = link.Bidirectional,
                    Area = link.Area,
                    Flags = link.Flags
                });
            }
        }

        List<PrefabInstanceDto>? prefabInstances = null;
        if (level.PrefabInstances.Count > 0)
        {
            prefabInstances = new List<PrefabInstanceDto>(level.PrefabInstances.Count);
            foreach (var inst in level.PrefabInstances)
            {
                Dictionary<string, PrefabMemberOverrideDto>? overrides = null;
                if (inst.Overrides.Count > 0)
                {
                    overrides = new Dictionary<string, PrefabMemberOverrideDto>(StringComparer.Ordinal);
                    foreach (var (key, ov) in inst.Overrides)
                        if (!ov.IsEmpty)
                            overrides[key] = ToOverrideDto(ov);
                }
                prefabInstances.Add(new PrefabInstanceDto
                {
                    Id = inst.Id,
                    PrefabPath = inst.PrefabPath.Replace('\\', '/'),
                    Name = inst.Name,
                    Position = [inst.Position.X, inst.Position.Y, inst.Position.Z],
                    Rotation = inst.Rotation != Vector3.Zero ? [inst.Rotation.X, inst.Rotation.Y, inst.Rotation.Z] : null,
                    Scale = inst.Scale != Vector3.One ? [inst.Scale.X, inst.Scale.Y, inst.Scale.Z] : null,
                    Spline = ToSplineLinkDto(inst.SplineLink),
                    Overrides = overrides is { Count: > 0 } ? overrides : null
                });
            }
        }

        List<SplineDto>? splines = null;
        if (level.Splines.Count > 0)
        {
            splines = new List<SplineDto>(level.Splines.Count);
            foreach (var sp in level.Splines)
            {
                var pts = new List<SplinePointDto>(sp.Points.Count);
                foreach (var pt in sp.Points)
                {
                    pts.Add(new SplinePointDto
                    {
                        Position = [pt.Position.X, pt.Position.Y, pt.Position.Z],
                        TangentIn = pt.TangentIn != Vector3.Zero ? [pt.TangentIn.X, pt.TangentIn.Y, pt.TangentIn.Z] : null,
                        TangentOut = pt.TangentOut != Vector3.Zero ? [pt.TangentOut.X, pt.TangentOut.Y, pt.TangentOut.Z] : null
                    });
                }
                splines.Add(new SplineDto
                {
                    Id = sp.Id,
                    Name = sp.Name,
                    Kind = SplineKindToJson(sp.Kind),
                    Closed = sp.Closed,
                    Width = sp.Width,
                    BlendWidth = sp.BlendWidth,
                    MaterialId = sp.MaterialId,
                    BankMaterialId = sp.BankMaterialId,
                    ClearVegetation = sp.ClearVegetation,
                    ChannelDepth = sp.Kind == SplineKind.River ? sp.ChannelDepth : null,
                    Road = sp.Road is { } road ? RoadDto.From(road) : null,
                    ScatterMesh = sp.ScatterMesh.Length > 0 ? sp.ScatterMesh.Replace('\\', '/') : null,
                    ScatterSpacing = sp.ScatterSpacing,
                    ScatterOffset = OffsetToJson(sp.ScatterOffset),
                    ScatterAlignTangent = sp.ScatterAlignTangent ? null : false,
                    Points = pts,
                    Even = sp.Even ? true : null,
                    Joins = sp.Joins.Count > 0 ? [.. sp.Joins.SelectMany(j => (float[])[j.At, j.Height])] : null,
                    Layer = sp.Stamp
                });
            }
        }

        List<ExclusionDto>? exclusions = null;
        if (level.VegetationExclusions.Count > 0)
        {
            exclusions = new List<ExclusionDto>(level.VegetationExclusions.Count);
            foreach (var ex in level.VegetationExclusions)
            {
                exclusions.Add(new ExclusionDto
                {
                    Center = [ex.CenterX, ex.CenterZ],
                    HalfExtents = [ex.HalfExtentX, ex.HalfExtentZ],
                    YawDeg = MathHelper.RadiansToDegrees(MathF.Atan2(ex.SinYaw, ex.CosYaw))
                });
            }
        }

        var spawns = new List<SpawnDto>(level.Spawns.Count);
        foreach (var sp in level.Spawns)
        {
            spawns.Add(new SpawnDto
            {
                Id = sp.Id,
                Name = sp.Name,
                Tags = [.. sp.Tags],
                Position = [sp.Position.X, sp.Position.Y],
                Yaw = sp.Yaw,
                Pitch = sp.Pitch
            });
        }

        var bookmarks = new List<BookmarkDto>(level.Bookmarks.Count);
        foreach (var mark in level.Bookmarks)
            bookmarks.Add(new BookmarkDto
            {
                Id = mark.Id, Name = mark.Name, Kind = mark.Kind.Length > 0 ? mark.Kind : null,
                Position = [mark.Position.X, mark.Position.Y, mark.Position.Z], Yaw = mark.Yaw, Pitch = mark.Pitch
            });

        var imports = new List<ImportDto>(level.Imports.Count);
        foreach (var import in level.Imports)
            imports.Add(new ImportDto { Path = import.Path.Replace('\\', '/'), Alias = import.Alias });

        return new LevelDto
        {
            Version = Level.FormatVersion,
            Metadata = new MetadataDto
            {
                Id = level.Id,
                Name = level.Name,
                Author = level.Author.Length > 0 ? level.Author : null,
                Description = level.Description.Length > 0 ? level.Description : null,
                Tags = level.Tags.Count > 0 ? [.. level.Tags] : null
            },
            Imports = imports.Count > 0 ? imports : null,
            Size = level.Bounds is { } b
                ? new SizeDto { Min = [b.MinChunk.X, b.MinChunk.Y], Max = [b.MaxChunk.X, b.MaxChunk.Y] }
                : null,
            WorldPartition = level.WorldPartition is { } wp
                ? new WorldPartitionDto
                {
                    CellSize = wp.CellSize,
                    LoadRadius = wp.LoadRadius,
                    HlodRadius = wp.HlodRadius,
                    CrossFadeWidth = wp.CrossFadeWidth
                }
                : null,
            Outside = level.Outside == LevelOutside.Void ? "void" : "base",
            HeightRange = new HeightRangeDto { Min = level.HeightRange.Min, Max = level.HeightRange.Max },
            Base = new BaseDto
            {
                Generator = level.Generator == LevelGenerator.Flat ? "flat" : "forest",
                Seed = level.Seed,
                Ground = level.Ground is not null ? true : null,
                Plots = level.Plots is not null ? true : null,
                TreeLine = level.TreeLine != Level.DefaultTreeLine ? level.TreeLine : null,
                SnowLine = level.SnowLine != Level.DefaultSnowLine ? level.SnowLine : null
            },
            Environment = new EnvironmentDto
            {
                Season = level.Environment.Season,
                Time = level.Environment.Time,
                Year = level.Environment.Year,
                Weather = WeatherToJson(level.Environment.Weather),
                DayLengthMinutes = level.Environment.DayLengthMinutes,
                WindDirectionDeg = level.Environment.WindDirectionDeg,
                WindStrength = level.Environment.WindStrength,
                HazeDensity = level.Environment.HazeDensity,
                HazeHeightFalloff = level.Environment.HazeHeightFalloff,
                CloudCoverage = level.Environment.CloudCoverage,
                Tonemapper = TonemapperToJson(level.Environment.Tonemapper),
                MoonAge = level.Environment.MoonAge,
                FollowCalendar = level.Environment.FollowCalendar,
                NightSkyBrightness = level.Environment.NightSkyBrightness,
                CloudDensity = level.Environment.CloudDensity,
                CloudShadowStrength = level.Environment.CloudShadowStrength,
                PrecipitationAmount = level.Environment.PrecipitationAmount,
                FallingLeafAmount = level.Environment.FallingLeafAmount,
                SkyIntensity = level.Environment.SkyIntensity,
                MieAnisotropy = level.Environment.MieAnisotropy,
                AutoExposure = level.Environment.AutoExposure,
                ExposureEv = level.Environment.ExposureEv,
                NightVision = level.Environment.NightVision,
                BloomIntensity = level.Environment.BloomIntensity,
                BloomThreshold = level.Environment.BloomThreshold
            },
            Spawns = spawns,
            TreeBark = [level.TreeBark[0], level.TreeBark[1], level.TreeBark[2]],
            Materials = materials,
            Objects = objects,
            Lights = lights,
            Volumes = volumes,
            AudioEmitters = audioEmitters,
            WaterBodies = waterBodies,
            Splines = splines,
            Decals = decals,
            Probes = probes,
            OffMeshLinks = offMeshLinks,
            Bookmarks = bookmarks.Count > 0 ? bookmarks : null,
            Junctions = level.Junctions.Count > 0 ? level.Junctions.ConvertAll(JunctionDto.From) : null,
            PrefabInstances = prefabInstances,
            VegetationExclusions = exclusions
        };
    }

    // Gives the stamps of splines from before the ground was graded along them as it's needed, too.
    /// <param name="within">
    ///     The level that <paramref name="dto" /> is a part of, or null when it's all of one. What the part names may be there,
    ///     and nothing checks that its objects' parents exist.
    /// </param>
    internal static Level FromDto(LevelDto dto, out Dictionary<Guid, SampledStamp> stamps, Level? within = null)
    {
        stamps = [];
        if (dto.Version is not (1 or Level.FormatVersion))
            throw new InvalidDataException($"Unsupported level version {dto.Version} (expected 1 or {Level.FormatVersion}).");
        var v1 = dto.Version == 1;

        LevelBounds? bounds = null;
        if (dto.Size is { } sz)
        {
            if (sz.Min is not { Length: 2 } || sz.Max is not { Length: 2 })
                throw new InvalidDataException("size.min and size.max must each have 2 integers.");
            if (sz.Min[0] >= sz.Max[0] || sz.Min[1] >= sz.Max[1])
                throw new InvalidDataException($"Invalid level bounds: min [{sz.Min[0]}, {sz.Min[1]}] must be < max [{sz.Max[0]}, {sz.Max[1]}].");
            bounds = new LevelBounds(new Vector2i(sz.Min[0], sz.Min[1]), new Vector2i(sz.Max[0], sz.Max[1]));
        }

        var outside = (dto.Outside ?? "base").Trim().ToLowerInvariant() switch
        {
            "base" => LevelOutside.Base,
            "void" => LevelOutside.Void,
            var other => throw new InvalidDataException($"Unknown outside mode '{other}'.")
        };

        var genStr = (dto.Base?.Generator ?? "forest").Trim().ToLowerInvariant();
        var generator = genStr switch
        {
            "forest" => LevelGenerator.Forest,
            "flat" => LevelGenerator.Flat,
            _ => throw new InvalidDataException($"Unknown base generator '{genStr}'.")
        };

        var name = (v1 ? dto.Name : dto.Metadata?.Name) is { } n && !string.IsNullOrWhiteSpace(n) ? n : "Untitled";
        var level = new Level
        {
            // Version 1 had no ID; derive one so loading the same folder twice gives the same level.
            Id = dto.Metadata?.Id ?? StableGuid("sundex-v1-level:" + name),
            Name = name,
            Author = dto.Metadata?.Author ?? "",
            Description = dto.Metadata?.Description ?? "",
            Bounds = bounds,
            WorldPartition = dto.WorldPartition is { } wp
                ? new WorldPartitionConfig
                {
                    CellSize = MathF.Max(16f, wp.CellSize ?? 128f),
                    LoadRadius = MathF.Max(32f, wp.LoadRadius ?? 384f),
                    HlodRadius = MathF.Max(64f, wp.HlodRadius ?? 1500f),
                    CrossFadeWidth = Math.Clamp(wp.CrossFadeWidth ?? 20f, 1f, 200f)
                }
                : null,
            Outside = outside,
            Generator = generator,
            Seed = dto.Base?.Seed ?? 1337,
            TreeLine = dto.Base?.TreeLine ?? Level.DefaultTreeLine,
            SnowLine = dto.Base?.SnowLine ?? Level.DefaultSnowLine
        };
        if (!(level.TreeLine >= 1f) || !float.IsFinite(level.TreeLine) || !float.IsFinite(level.SnowLine))
            throw new InvalidDataException("base.treeLine must be at least 1 and base.snowLine a number.");
        if (dto.Metadata?.Tags is { } levelTags)
            level.Tags.AddRange(ReadTags(levelTags, "metadata.tags"));

        if (dto.HeightRange is { } hr)
        {
            if (!float.IsFinite(hr.Min) || !float.IsFinite(hr.Max) || hr.Min >= hr.Max)
                throw new InvalidDataException($"Invalid heightRange [{hr.Min}, {hr.Max}].");
            level.HeightRange = new LevelHeightRange(hr.Min, hr.Max);
        }

        if (within is not null)
        {
            foreach (var material in within.Materials.CustomMaterials) level.Materials.Set(material);
            if (dto.Imports is null) level.Imports.AddRange(within.Imports);
        }

        if (dto.Imports is { } imports)
        {
            foreach (var import in imports)
                level.Imports.Add(new LevelImport(import.Path ?? "", import.Alias));
            LevelAssetResolver.Validate(level.Imports);
        }

        var spawnDtos = v1 ? dto.Spawn is { } single ? [single] : null : dto.Spawns;
        if (spawnDtos is not null)
        {
            if (spawnDtos.Count == 0)
                throw new InvalidDataException("A level needs at least one spawn.");
            level.Spawns.Clear();
            var spawnIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sp in spawnDtos)
            {
                // [x, z], or [x, y, z] with the height ignored: spawns stand on the terrain.
                if (sp.Position is not { Length: 2 or 3 } || !Array.TrueForAll(sp.Position, float.IsFinite)
                    || !float.IsFinite(sp.Yaw) || !float.IsFinite(sp.Pitch))
                    throw new InvalidDataException("Invalid spawn pose.");
                var spawn = new LevelSpawn(new Vector2(sp.Position[0], sp.Position[^1]), sp.Yaw, sp.Pitch);
                if (!string.IsNullOrWhiteSpace(sp.Id)) spawn = spawn with { Id = sp.Id };
                if (!string.IsNullOrWhiteSpace(sp.Name)) spawn = spawn with { Name = sp.Name };
                if (sp.Tags is not null) spawn = spawn with { Tags = ReadTags(sp.Tags, "spawn tags") };
                if (!spawnIds.Add(spawn.Id))
                    throw new InvalidDataException($"Duplicate spawn ID '{spawn.Id}'.");
                level.Spawns.Add(spawn);
            }
        }

        if (dto.Environment is { } env)
        {
            if (!float.IsFinite(env.Season) || !float.IsFinite(env.Time))
                throw new InvalidDataException("Invalid environment values.");
            var defaults = new LevelEnvironment();
            var dayLen = env.DayLengthMinutes is { } dl && float.IsFinite(dl) ? Math.Clamp(dl, 0f, 1440f) : defaults.DayLengthMinutes;
            var windDir = env.WindDirectionDeg is { } wd && float.IsFinite(wd) ? wd : defaults.WindDirectionDeg;
            var windStr = env.WindStrength is { } ws && float.IsFinite(ws) ? Math.Clamp(ws, 0f, 5f) : defaults.WindStrength;
            var hazeDens = env.HazeDensity is { } hd && float.IsFinite(hd) ? Math.Clamp(hd, 0f, 0.05f) : defaults.HazeDensity;
            var hazeFalloff = env.HazeHeightFalloff is { } hf && float.IsFinite(hf) ? Math.Clamp(hf, 0.001f, 1f) : defaults.HazeHeightFalloff;
            var clouds = env.CloudCoverage is { } cc && float.IsFinite(cc) ? Math.Clamp(cc, 0f, 1f) : defaults.CloudCoverage;
            float? moonAge = env.MoonAge is { } ma && float.IsFinite(ma) ? Math.Clamp(ma, 0f, Ephemeris.SynodicMonth - 0.01f) : defaults.MoonAge;
            var followCal = env.FollowCalendar ?? defaults.FollowCalendar;
            var nightSky = env.NightSkyBrightness is { } ns && float.IsFinite(ns) ? Math.Clamp(ns, 0f, 2f) : defaults.NightSkyBrightness;
            var cloudDens = env.CloudDensity is { } cd && float.IsFinite(cd) ? Math.Clamp(cd, 0f, 2f) : defaults.CloudDensity;
            var cloudShad = env.CloudShadowStrength is { } cs && float.IsFinite(cs) ? Math.Clamp(cs, 0f, 1f) : defaults.CloudShadowStrength;
            var precip = env.PrecipitationAmount is { } pa && float.IsFinite(pa) ? Math.Clamp(pa, 0f, 1f) : defaults.PrecipitationAmount;
            var leaves = env.FallingLeafAmount is { } fa && float.IsFinite(fa) ? Math.Clamp(fa, 0f, 1f) : defaults.FallingLeafAmount;
            var skyInt = env.SkyIntensity is { } si && float.IsFinite(si) ? Math.Clamp(si, 0.25f, 2f) : defaults.SkyIntensity;
            var mie = env.MieAnisotropy is { } mieVal && float.IsFinite(mieVal) ? Math.Clamp(mieVal, 0.6f, 0.9f) : defaults.MieAnisotropy;
            var autoExp = env.AutoExposure ?? defaults.AutoExposure;
            var expEv = env.ExposureEv is { } ev && float.IsFinite(ev) ? Math.Clamp(ev, -8f, 8f) : defaults.ExposureEv;
            var nightVis = env.NightVision ?? defaults.NightVision;
            var bloomInt = env.BloomIntensity is { } bi && float.IsFinite(bi) ? Math.Clamp(bi, 0f, 2f) : defaults.BloomIntensity;
            var bloomThr = env.BloomThreshold is { } bt && float.IsFinite(bt) ? Math.Clamp(bt, 0.5f, 4f) : defaults.BloomThreshold;
            level.Environment = new LevelEnvironment(
                Seasons.Wrap(env.Season),
                Math.Clamp(env.Time, 0f, 23.999f),
                env.Year == 0 ? 2027 : env.Year,
                ParseWeather(env.Weather),
                dayLen,
                windDir,
                windStr,
                hazeDens,
                hazeFalloff,
                clouds,
                ParseTonemapper(env.Tonemapper),
                moonAge,
                followCal,
                nightSky,
                cloudDens,
                cloudShad,
                precip,
                leaves,
                skyInt,
                mie,
                autoExp,
                expEv,
                nightVis,
                bloomInt,
                bloomThr);
        }

        if (dto.Materials is not null)
        {
            if (dto.Materials.Count > SurfaceMaterialTable.Capacity)
                throw new InvalidDataException($"Too many materials ({dto.Materials.Count}); maximum is {SurfaceMaterialTable.Capacity}.");

            var seenIds = new HashSet<int>();
            foreach (var m in dto.Materials)
            {
                if (m.Id < 0 || m.Id >= SurfaceMaterialTable.Capacity)
                    throw new InvalidDataException($"Material ID {m.Id} out of range 0..255.");
                if (m.Id >= SurfaceMaterialTable.FirstReservedId && m.Id < SurfaceMaterialTable.FirstCustomId)
                    throw new InvalidDataException($"Material ID {m.Id} is in reserved range 7..15.");
                if (!seenIds.Add(m.Id))
                    throw new InvalidDataException($"Duplicate material ID {m.Id}.");
                if (!SurfaceMaterial.TryParseVariant(m.Variant, out var variant))
                    throw new InvalidDataException($"Unknown material variant '{m.Variant}' for material ID {m.Id}.");

                var low = ReadColor(m.Low, "low", new Vector3(0.1f, 0.1f, 0.1f));
                var high = ReadColor(m.High, "high", low * 1.4f);
                var accent = ReadColor(m.Accent, "accent", high);
                var secondary = ReadColor(m.Secondary, "secondary", low);

                var albedoTex = m.AlbedoTexture?.Replace('\\', '/') ?? "";
                var normalTex = m.NormalTexture?.Replace('\\', '/') ?? "";
                var ormTex = m.OrmTexture?.Replace('\\', '/') ?? "";
                var heightTex = m.HeightTexture?.Replace('\\', '/') ?? "";
                if (albedoTex.Length > 0) LevelAssetResolver.ValidateReference(albedoTex, level.Imports);
                if (normalTex.Length > 0) LevelAssetResolver.ValidateReference(normalTex, level.Imports);
                if (ormTex.Length > 0) LevelAssetResolver.ValidateReference(ormTex, level.Imports);
                if (heightTex.Length > 0) LevelAssetResolver.ValidateReference(heightTex, level.Imports);

                var template = level.Materials[(byte)variant] ?? level.Materials[SurfaceMaterialTable.BuiltInDirt]!;
                var settings = new SurfaceMaterialSettings(
                    scale: m.Scale ?? template.Settings.Scale,
                    noiseOctaves: (uint)Math.Clamp(m.NoiseOctaves ?? (int)template.Settings.NoiseOctaves, 1, 8),
                    warpStrength: m.WarpStrength ?? template.Settings.WarpStrength,
                    displacementHeight: m.DisplacementHeight ?? template.Settings.DisplacementHeight,
                    normalIntensity: m.NormalIntensity ?? template.Settings.NormalIntensity);

                level.Materials.Set(new SurfaceMaterial
                {
                    Id = (byte)m.Id,
                    Name = string.IsNullOrWhiteSpace(m.Name) ? $"Material {m.Id}" : m.Name,
                    Variant = variant,
                    Low = low,
                    High = high,
                    Accent = accent,
                    Secondary = secondary,
                    Roughness = m.Roughness ?? template.Roughness,
                    RoughnessHigh = m.RoughnessHigh ?? template.RoughnessHigh,
                    Grass = Math.Clamp(m.Grass ?? template.Grass, 0f, 1f),
                    Trees = Math.Clamp(m.Trees ?? template.Trees, 0f, 1f),
                    GrassHeight = Math.Clamp(m.GrassHeight ?? 1f, SurfaceMaterial.MinGrassHeight, SurfaceMaterial.MaxGrassHeight),
                    Snow = Math.Clamp(m.Snow ?? template.Snow, 0f, 2f),
                    Extra0 = m.Extra0 ?? template.Extra0,
                    UnderstoryWeight = Math.Clamp(m.UnderstoryWeight ?? template.UnderstoryWeight, 0f, 1f),
                    Settings = settings,
                    FootstepTag = m.FootstepTag?.Trim() ?? "",
                    AlbedoTexture = albedoTex,
                    NormalTexture = normalTex,
                    OrmTexture = ormTex,
                    HeightTexture = heightTex,
                    TileMeters = Math.Clamp(m.TileMeters ?? 2.5f, 0.1f, 256f)
                });
            }
        }

        if (dto.TreeBark is not null)
        {
            if (dto.TreeBark.Length != 3)
                throw new InvalidDataException("treeBark must have exactly 3 material IDs.");
            for (var i = 0; i < 3; i++)
            {
                if (dto.TreeBark[i] < 0 || dto.TreeBark[i] >= SurfaceMaterialTable.Capacity
                    || !level.Materials.Contains((byte)dto.TreeBark[i]))
                    throw new InvalidDataException($"Unknown treeBark material ID {dto.TreeBark[i]} at index {i}.");
                level.TreeBark[i] = (byte)dto.TreeBark[i];
            }
        }

        if (dto.Objects is not null)
        {
            var ids = new HashSet<Guid>();
            for (var i = 0; i < dto.Objects.Count; i++)
            {
                var o = dto.Objects[i];
                // An object without a mesh groups its children.
                o.Mesh ??= "";
                if (o.Mesh.Length > 0) LevelAssetResolver.ValidateReference(o.Mesh, level.Imports);
                if (o.Position is not { Length: 3 } || o.Rotation is not { Length: 3 })
                    throw new InvalidDataException($"Object '{o.Name}' position and rotation must each have 3 floats.");
                var pos = new Vector3(o.Position[0], o.Position[1], o.Position[2]);
                var rot = new Vector3(o.Rotation[0], o.Rotation[1], o.Rotation[2]);
                var scale = ReadScale(o.Scale, o.Name);
                if (!IsFinite(pos) || !IsFinite(rot) || !IsFinite(scale) || scale.X <= 0f || scale.Y <= 0f || scale.Z <= 0f)
                    throw new InvalidDataException($"Object '{o.Name}' has invalid transform.");

                var mesh = o.Mesh.Replace('\\', '/');
                // Version 1 had no IDs; derive them so loading the same folder twice gives the same IDs.
                var id = o.Id ?? StableGuid($"sundex-v1-object:{i}:{mesh}");
                if (!ids.Add(id))
                    throw new InvalidDataException($"Duplicate object ID {id}.");

                level.Objects.Add(new LevelObject
                {
                    Id = id,
                    ParentId = o.ParentId,
                    PrefabInstanceId = o.PrefabInstanceId,
                    PrefabMemberId = o.PrefabMemberId,
                    SplineLink = ReadSplineLink(o.Spline, dto.Splines, within is not null),
                    Name = string.IsNullOrWhiteSpace(o.Name)
                        ? o.Mesh.Length > 0 ? Path.GetFileNameWithoutExtension(o.Mesh) : "Group"
                        : o.Name,
                    Mesh = mesh,
                    Position = pos,
                    Rotation = rot,
                    Scale = scale,
                    Layer = o.Layer ?? "",
                    Tags = o.Tags is null ? [] : ReadTags(o.Tags, $"object '{o.Name}' tags"),
                    Static = o.Static ?? true,
                    CastShadows = o.CastShadows ?? true,
                    AlwaysLoaded = o.AlwaysLoaded ?? false,
                    Collider = ParseCollider(o.Collider),
                    ClearVegetationPadding = o.ClearVegetationPadding is { } pad && float.IsFinite(pad) && pad >= 0f ? pad : 0f,
                    Properties = o.Properties is null ? new Dictionary<string, JsonElement>() : new Dictionary<string, JsonElement>(o.Properties),
                    Components = ReadComponents(o.Components, $"object '{o.Name}'"),
                    Graphs = LevelGraphRef.FromDtos(o.Graphs)
                });
            }

            foreach (var obj in within is null ? level.Objects : [])
                if (obj.ParentId is { } parent && !ids.Contains(parent))
                    throw new InvalidDataException($"Object '{obj.Name}' has unknown parent {parent}.");
            foreach (var obj in within is null ? level.Objects : [])
            {
                if (obj.ParentId is not { } parent) continue;
                // Walking up more parents than there are objects means the chain loops.
                var steps = 0;
                for (Guid? at = parent; at is { } cur; at = level.FindObject(cur)!.ParentId)
                    if (cur == obj.Id || ++steps > level.Objects.Count)
                        throw new InvalidDataException($"Object '{obj.Name}' is its own ancestor.");
            }
        }

        if (dto.Splines is not null)
        {
            var splineIds = new HashSet<Guid>();
            foreach (var sp in dto.Splines)
            {
                var id = sp.Id ?? Guid.NewGuid();
                if (!splineIds.Add(id))
                    throw new InvalidDataException($"Duplicate spline ID {id}.");
                var matId = sp.MaterialId ?? SurfaceMaterialTable.BuiltInDirt;
                if (matId < 0 || matId >= SurfaceMaterialTable.Capacity || !level.Materials.Contains((byte)matId))
                    throw new InvalidDataException($"Spline '{sp.Name}' references unknown material ID {matId}.");
                byte? bankMatId = null;
                if (sp.BankMaterialId is { } bm)
                {
                    if (bm < 0 || bm >= SurfaceMaterialTable.Capacity || !level.Materials.Contains((byte)bm))
                        throw new InvalidDataException($"Spline '{sp.Name}' references unknown bankMaterialId {bm}.");
                    bankMatId = (byte)bm;
                }
                var scatterMesh = sp.ScatterMesh?.Replace('\\', '/') ?? "";
                if (scatterMesh.Length > 0) LevelAssetResolver.ValidateReference(scatterMesh, level.Imports);

                var pts = new List<LevelSplinePoint>();
                if (sp.Points is not null)
                {
                    foreach (var pt in sp.Points)
                    {
                        if (pt.Position is not { Length: 3 } || !Array.TrueForAll(pt.Position, float.IsFinite))
                            throw new InvalidDataException($"Spline '{sp.Name}' has invalid point position.");
                        var pos = new Vector3(pt.Position[0], pt.Position[1], pt.Position[2]);
                        var tanIn = pt.TangentIn is { Length: 3 } && Array.TrueForAll(pt.TangentIn, float.IsFinite)
                            ? new Vector3(pt.TangentIn[0], pt.TangentIn[1], pt.TangentIn[2]) : Vector3.Zero;
                        var tanOut = pt.TangentOut is { Length: 3 } && Array.TrueForAll(pt.TangentOut, float.IsFinite)
                            ? new Vector3(pt.TangentOut[0], pt.TangentOut[1], pt.TangentOut[2]) : Vector3.Zero;
                        pts.Add(new LevelSplinePoint(pos, tanIn, tanOut));
                    }
                }

                float? stampedDepth = null;
                var stamp = sp.Stamp is { Length: > 0 } text ? SampledStamp.Decode(text, out stampedDepth) : null;
                if (stamp is not null) stamps[id] = stamp;
                var channelDepth = sp.ChannelDepth ?? stampedDepth;
                var road = sp.Road?.ToProfile($"Spline '{sp.Name}'", level.Materials);
                level.Splines.Add(new LevelSpline
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(sp.Name) ? "Spline" : sp.Name,
                    Kind = ParseSplineKind(sp.Kind),
                    Closed = sp.Closed ?? false,
                    Width = Math.Clamp(sp.Width ?? 3.5f, 0.25f, 64f),
                    BlendWidth = Math.Clamp(sp.BlendWidth ?? 2.0f, 0f, 64f),
                    MaterialId = (byte)matId,
                    BankMaterialId = bankMatId,
                    ClearVegetation = sp.ClearVegetation ?? true,
                    ChannelDepth = channelDepth is { } depth && float.IsFinite(depth) ? Math.Clamp(depth, 0f, 64f) : 1.6f,
                    Road = road,
                    ScatterMesh = scatterMesh,
                    ScatterSpacing = Math.Clamp(sp.ScatterSpacing ?? 4.0f, 0.5f, 100f),
                    ScatterOffset = ReadOffset(sp.ScatterOffset),
                    ScatterAlignTangent = sp.ScatterAlignTangent ?? true,
                    Points = pts,
                    Even = sp.Even ?? (stamp is null && sp.Layer is null),
                    Joins = ReadJoins(sp),
                    Stamp = sp.Layer is >= 0 and var layer ? layer : null
                });
            }
        }

        if (dto.Lights is not null)
        {
            var lightIds = new HashSet<Guid>();
            foreach (var l in dto.Lights)
            {
                var id = l.Id ?? Guid.NewGuid();
                if (!lightIds.Add(id))
                    throw new InvalidDataException($"Duplicate light ID {id}.");
                if (l.Position is not { Length: 3 } || !Array.TrueForAll(l.Position, float.IsFinite))
                    throw new InvalidDataException($"Light '{l.Name}' position must have 3 finite floats.");
                var rot = l.Rotation is { Length: 3 } && Array.TrueForAll(l.Rotation, float.IsFinite)
                    ? new Vector3(l.Rotation[0], l.Rotation[1], l.Rotation[2])
                    : Vector3.Zero;
                var color = ReadColor(l.Color, "light.color", LevelLight.KelvinToLinearRgb(LevelLight.LanternKelvin));
                var intensity = l.Intensity ?? LevelLight.DefaultIntensityCandela;
                var radius = l.Radius ?? 16f;
                if (!float.IsFinite(intensity) || intensity < 0f || !float.IsFinite(radius) || radius <= 0f)
                    throw new InvalidDataException($"Light '{l.Name}' has invalid intensity/radius.");
                var outerDeg = Math.Clamp(l.OuterConeDegrees ?? 38f, 1f, 89f);
                var innerDeg = Math.Clamp(l.InnerConeDegrees ?? 22f, 0.5f, outerDeg);
                LightTimeCurve? curve = null;
                if (l.TimeCurve is { } tc)
                {
                    if (!float.IsFinite(tc.StartHour) || !float.IsFinite(tc.EndHour) || !float.IsFinite(tc.FadeHours) || tc.FadeHours < 0f)
                        throw new InvalidDataException($"Light '{l.Name}' has invalid timeCurve.");
                    curve = new LightTimeCurve(tc.StartHour, tc.EndHour, tc.FadeHours);
                }

                level.Lights.Add(new LevelLight
                {
                    Id = id,
                    ParentId = l.ParentId,
                    PrefabInstanceId = l.PrefabInstanceId,
                    PrefabMemberId = l.PrefabMemberId,
                    Name = string.IsNullOrWhiteSpace(l.Name) ? "Light" : l.Name,
                    Type = ParseLightType(l.Type),
                    Position = new Vector3(l.Position[0], l.Position[1], l.Position[2]),
                    Rotation = rot,
                    Color = color,
                    Intensity = intensity,
                    Radius = radius,
                    InnerConeDegrees = innerDeg,
                    OuterConeDegrees = outerDeg,
                    NightOnly = l.NightOnly ?? false,
                    TimeCurve = curve,
                    Enabled = l.Enabled ?? true,
                    Tags = l.Tags is null ? [] : ReadTags(l.Tags, $"light '{l.Name}' tags"),
                    Properties = l.Properties is null ? new Dictionary<string, JsonElement>() : new Dictionary<string, JsonElement>(l.Properties)
                });
            }
        }

        if (dto.Volumes is not null)
        {
            var volIds = new HashSet<Guid>();
            foreach (var v in dto.Volumes)
            {
                var id = v.Id ?? Guid.NewGuid();
                if (!volIds.Add(id))
                    throw new InvalidDataException($"Duplicate volume ID {id}.");
                if (v.Position is not { Length: 3 } || !Array.TrueForAll(v.Position, float.IsFinite))
                    throw new InvalidDataException($"Volume '{v.Name}' position must have 3 finite floats.");
                var rot = v.Rotation is { Length: 3 } && Array.TrueForAll(v.Rotation, float.IsFinite)
                    ? new Vector3(v.Rotation[0], v.Rotation[1], v.Rotation[2])
                    : Vector3.Zero;
                if (v.Extents is not { Length: 3 } || !Array.TrueForAll(v.Extents, float.IsFinite)
                    || v.Extents[0] <= 0f || v.Extents[1] <= 0f || v.Extents[2] <= 0f)
                    throw new InvalidDataException($"Volume '{v.Name}' extents must have 3 positive finite floats.");
                var poly = new List<Vector2>();
                if (v.Polygon is not null)
                {
                    foreach (var p in v.Polygon)
                    {
                        if (p is not { Length: 2 } || !float.IsFinite(p[0]) || !float.IsFinite(p[1]))
                            throw new InvalidDataException($"Volume '{v.Name}' has invalid polygon vertex.");
                        poly.Add(new Vector2(p[0], p[1]));
                    }
                }
                level.Volumes.Add(new LevelVolume
                {
                    Id = id,
                    ParentId = v.ParentId,
                    PrefabInstanceId = v.PrefabInstanceId,
                    PrefabMemberId = v.PrefabMemberId,
                    Name = string.IsNullOrWhiteSpace(v.Name) ? "Volume" : v.Name,
                    Kind = ParseVolumeKind(v.Kind),
                    Shape = ParseVolumeShape(v.Shape),
                    Position = new Vector3(v.Position[0], v.Position[1], v.Position[2]),
                    Rotation = rot,
                    Extents = new Vector3(v.Extents[0], v.Extents[1], v.Extents[2]),
                    Polygon = poly,
                    Tags = v.Tags is null ? [] : ReadTags(v.Tags, $"volume '{v.Name}' tags"),
                    Properties = v.Properties is null ? new Dictionary<string, JsonElement>() : new Dictionary<string, JsonElement>(v.Properties)
                });
            }
        }

        if (dto.AudioEmitters is not null)
        {
            var emitterIds = new HashSet<Guid>();
            foreach (var e in dto.AudioEmitters)
            {
                var id = e.Id ?? Guid.NewGuid();
                if (!emitterIds.Add(id))
                    throw new InvalidDataException($"Duplicate audio emitter ID {id}.");
                if (e.Position is not { Length: 3 } || !Array.TrueForAll(e.Position, float.IsFinite))
                    throw new InvalidDataException($"Audio emitter '{e.Name}' position must have 3 finite floats.");
                var clip = (e.Clip ?? "").Replace('\\', '/');
                if (clip.Length > 0) LevelAssetResolver.ValidateReference(clip, level.Imports);
                var volume = e.Volume ?? 0.85f;
                var pitch = e.Pitch ?? 1.0f;
                var minDist = e.MinDistance ?? 2.0f;
                var maxDist = e.MaxDistance ?? 28.0f;
                var rolloff = e.Rolloff ?? 1.2f;
                if (!float.IsFinite(volume) || volume < 0f
                    || !float.IsFinite(pitch) || pitch <= 0f
                    || !float.IsFinite(minDist) || minDist <= 0f
                    || !float.IsFinite(maxDist) || maxDist < minDist
                    || !float.IsFinite(rolloff) || rolloff < 0f)
                    throw new InvalidDataException($"Audio emitter '{e.Name}' has invalid parameters.");

                level.AudioEmitters.Add(new LevelAudioEmitter
                {
                    Id = id,
                    ParentId = e.ParentId,
                    PrefabInstanceId = e.PrefabInstanceId,
                    PrefabMemberId = e.PrefabMemberId,
                    Name = string.IsNullOrWhiteSpace(e.Name) ? "Audio Emitter" : e.Name,
                    Clip = clip,
                    Position = new Vector3(e.Position[0], e.Position[1], e.Position[2]),
                    Volume = volume,
                    Pitch = pitch,
                    MinDistance = minDist,
                    MaxDistance = maxDist,
                    Rolloff = rolloff,
                    Attenuation = ParseAttenuation(e.Attenuation),
                    Looping = e.Looping ?? true,
                    Occlude = e.Occlude ?? true,
                    NightOnly = e.NightOnly ?? false,
                    Enabled = e.Enabled ?? true,
                    Tags = e.Tags is null ? [] : ReadTags(e.Tags, $"audio emitter '{e.Name}' tags"),
                    Properties = e.Properties is null ? new Dictionary<string, JsonElement>() : new Dictionary<string, JsonElement>(e.Properties)
                });
            }
        }

        if (dto.WaterBodies is not null)
        {
            var waterIds = new HashSet<Guid>();
            foreach (var w in dto.WaterBodies)
            {
                var id = w.Id ?? Guid.NewGuid();
                if (!waterIds.Add(id))
                    throw new InvalidDataException($"Duplicate water body ID {id}.");
                var kind = ParseWaterKind(w.Kind);
                var elevation = w.Elevation ?? 10f;
                var center = w.Center is { Length: 2 } && Array.TrueForAll(w.Center, float.IsFinite)
                    ? new Vector2(w.Center[0], w.Center[1])
                    : Vector2.Zero;
                var halfExtents = w.HalfExtents is { Length: 2 } && Array.TrueForAll(w.HalfExtents, float.IsFinite)
                    ? new Vector2(w.HalfExtents[0], w.HalfExtents[1])
                    : new Vector2(25f, 25f);
                var poly = new List<Vector2>();
                if (w.Polygon is not null)
                {
                    foreach (var p in w.Polygon)
                    {
                        if (p is not { Length: 2 } || !float.IsFinite(p[0]) || !float.IsFinite(p[1]))
                            throw new InvalidDataException($"Water body '{w.Name}' has invalid polygon vertex.");
                        poly.Add(new Vector2(p[0], p[1]));
                    }
                }
                var waveScale = w.WaveScale ?? 1.0f;
                var clarity = w.Clarity ?? 6.0f;
                var shallowColor = w.ShallowColor is { Length: 3 } && Array.TrueForAll(w.ShallowColor, float.IsFinite)
                    ? new Vector3(w.ShallowColor[0], w.ShallowColor[1], w.ShallowColor[2])
                    : new Vector3(0.15f, 0.17f, 0.11f);
                var deepColor = w.DeepColor is { Length: 3 } && Array.TrueForAll(w.DeepColor, float.IsFinite)
                    ? new Vector3(w.DeepColor[0], w.DeepColor[1], w.DeepColor[2])
                    : new Vector3(0.010f, 0.032f, 0.022f);
                var foamThreshold = w.FoamThreshold ?? 0.45f;
                var flowSpeed = w.FlowSpeed ?? 0.0f;
                var refractionStrength = w.RefractionStrength ?? 0.035f;
                var roughness = w.Roughness ?? 0.04f;
                if (!float.IsFinite(elevation)
                    || !float.IsFinite(waveScale) || waveScale < 0f
                    || !float.IsFinite(clarity) || clarity <= 0f
                    || !float.IsFinite(foamThreshold) || foamThreshold < 0f
                    || !float.IsFinite(flowSpeed)
                    || !float.IsFinite(refractionStrength) || refractionStrength < 0f
                    || !float.IsFinite(roughness) || roughness < 0f || roughness > 1f)
                    throw new InvalidDataException($"Water body '{w.Name}' has invalid parameters.");
                if (kind == WaterBodyKind.Lake && poly.Count < 3 && (halfExtents.X <= 0f || halfExtents.Y <= 0f))
                    throw new InvalidDataException($"Lake '{w.Name}' requires positive halfExtents or at least 3 polygon vertices.");

                level.WaterBodies.Add(new LevelWaterBody
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(w.Name) ? "Water Body" : w.Name,
                    Kind = kind,
                    Elevation = elevation,
                    Center = center,
                    HalfExtents = halfExtents,
                    Polygon = poly,
                    SplineId = w.SplineId,
                    WaveScale = waveScale,
                    Clarity = clarity,
                    ShallowColor = shallowColor,
                    DeepColor = deepColor,
                    FoamThreshold = foamThreshold,
                    FlowSpeed = flowSpeed,
                    RefractionStrength = refractionStrength,
                    Roughness = roughness,
                    Tags = w.Tags is null ? ["swimmable"] : ReadTags(w.Tags, $"water body '{w.Name}' tags"),
                    Enabled = w.Enabled ?? true
                });
            }
            if (level.WaterBodies.Count > 0 && within is null)
                level.NotifyWaterBodiesChanged();
        }

        if (dto.Decals is not null)
        {
            var decalIds = new HashSet<Guid>();
            foreach (var d in dto.Decals)
            {
                var id = d.Id ?? Guid.NewGuid();
                if (!decalIds.Add(id))
                    throw new InvalidDataException($"Duplicate decal ID {id}.");
                level.Decals.Add(new LevelDecal
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(d.Name) ? "Decal" : d.Name,
                    Position = d.Position is { Length: 3 } ? new Vector3(d.Position[0], d.Position[1], d.Position[2]) : Vector3.Zero,
                    Rotation = d.Rotation is { Length: 3 } ? new Vector3(d.Rotation[0], d.Rotation[1], d.Rotation[2]) : Vector3.Zero,
                    Scale = d.Scale is { Length: 3 } ? new Vector3(d.Scale[0], d.Scale[1], d.Scale[2]) : new Vector3(2f, 1f, 2f),
                    AlbedoTexture = d.AlbedoTexture ?? "",
                    NormalTexture = d.NormalTexture ?? "",
                    OrmTexture = d.OrmTexture ?? "",
                    TintAndOpacity = d.TintAndOpacity is { Length: 4 }
                        ? new Vector4(d.TintAndOpacity[0], d.TintAndOpacity[1], d.TintAndOpacity[2], d.TintAndOpacity[3])
                        : Vector4.One,
                    Priority = (byte)Math.Clamp(d.Priority ?? 0, 0, 255),
                    FadeAngleCos = d.FadeAngleCos ?? 0.25f,
                    Channels = d.Channels.HasValue ? (DecalChannelMask)d.Channels.Value : DecalChannelMask.All,
                    Enabled = d.Enabled ?? true
                });
            }
        }

        if (dto.Probes is not null)
        {
            var probeIds = new HashSet<Guid>();
            foreach (var p in dto.Probes)
            {
                var id = p.Id ?? Guid.NewGuid();
                if (!probeIds.Add(id))
                    throw new InvalidDataException($"Duplicate probe ID {id}.");
                level.Probes.Add(new LevelProbe
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(p.Name) ? "Reflection Probe" : p.Name,
                    Position = p.Position is { Length: 3 } ? new Vector3(p.Position[0], p.Position[1], p.Position[2]) : Vector3.Zero,
                    Rotation = p.Rotation is { Length: 3 } ? new Vector3(p.Rotation[0], p.Rotation[1], p.Rotation[2]) : Vector3.Zero,
                    HalfExtents = p.HalfExtents is { Length: 3 } ? new Vector3(p.HalfExtents[0], p.HalfExtents[1], p.HalfExtents[2]) : new Vector3(6f, 4f, 6f),
                    BlendDistance = p.BlendDistance ?? 1.0f,
                    Priority = p.Priority ?? 0u,
                    Intensity = p.Intensity ?? 1.0f,
                    IsSphere = p.IsSphere ?? false,
                    Enabled = p.Enabled ?? true,
                    CubemapPath = p.CubemapPath ?? "",
                    ShCoefficients = p.ShCoefficients is { Length: 27 } ? [.. p.ShCoefficients] : null
                });
            }
        }

        if (dto.OffMeshLinks is not null)
        {
            var linkIds = new HashSet<Guid>();
            foreach (var l in dto.OffMeshLinks)
            {
                var id = l.Id ?? Guid.NewGuid();
                if (!linkIds.Add(id))
                    throw new InvalidDataException($"Duplicate off-mesh link ID {id}.");
                level.OffMeshLinks.Add(new LevelOffMeshLink
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(l.Name) ? "Off-Mesh Link" : l.Name,
                    Start = l.Start is { Length: 3 } ? new Vector3(l.Start[0], l.Start[1], l.Start[2]) : Vector3.Zero,
                    End = l.End is { Length: 3 } ? new Vector3(l.End[0], l.End[1], l.End[2]) : Vector3.Zero,
                    Radius = l.Radius ?? 0.6f,
                    Bidirectional = l.Bidirectional ?? true,
                    Area = (byte)Math.Clamp(l.Area ?? 5, 0, 63),
                    Flags = (ushort)Math.Clamp(l.Flags ?? 1, 0, ushort.MaxValue)
                });
            }
        }

        if (dto.Bookmarks is not null)
        {
            var bookmarkIds = new HashSet<Guid>();
            foreach (var b in dto.Bookmarks)
            {
                var id = b.Id ?? Guid.NewGuid();
                if (!bookmarkIds.Add(id)) throw new InvalidDataException($"Duplicate bookmark ID {id}.");
                if (b.Position is not { Length: 3 } || !Array.TrueForAll(b.Position, float.IsFinite) || !float.IsFinite(b.Yaw) || !float.IsFinite(b.Pitch))
                    throw new InvalidDataException($"Bookmark '{b.Name}' has an invalid view.");
                level.Bookmarks.Add(new LevelBookmark
                {
                    Id = id, Name = string.IsNullOrWhiteSpace(b.Name) ? "Bookmark" : b.Name, Kind = b.Kind ?? "",
                    Position = new Vector3(b.Position[0], b.Position[1], b.Position[2]), Yaw = b.Yaw, Pitch = Math.Clamp(b.Pitch, -89f, 89f)
                });
            }
        }

        if (dto.Junctions is not null)
        {
            var junctionIds = new HashSet<Guid>();
            foreach (var j in dto.Junctions)
            {
                var junction = j.ToJunction();
                if (!junctionIds.Add(junction.Id)) throw new InvalidDataException($"Duplicate junction ID {junction.Id}.");
                level.Junctions.Add(junction);
            }
        }

        if (dto.PrefabInstances is not null)
        {
            var instIds = new HashSet<Guid>();
            foreach (var pi in dto.PrefabInstances)
            {
                var id = pi.Id ?? Guid.NewGuid();
                if (!instIds.Add(id))
                    throw new InvalidDataException($"Duplicate prefab instance ID {id}.");
                var prefabPath = (pi.PrefabPath ?? "").Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(prefabPath))
                    throw new InvalidDataException($"Prefab instance '{pi.Name}' has empty prefabPath.");
                LevelAssetResolver.ValidateReference(prefabPath, level.Imports);
                if (pi.Position is not { Length: 3 } || !Array.TrueForAll(pi.Position, float.IsFinite))
                    throw new InvalidDataException($"Prefab instance '{pi.Name}' position must have 3 finite floats.");
                var rot = pi.Rotation is { Length: 3 } && Array.TrueForAll(pi.Rotation, float.IsFinite)
                    ? new Vector3(pi.Rotation[0], pi.Rotation[1], pi.Rotation[2])
                    : Vector3.Zero;
                var scale = pi.Scale is { Length: 3 } && Array.TrueForAll(pi.Scale, float.IsFinite)
                    ? new Vector3(pi.Scale[0], pi.Scale[1], pi.Scale[2])
                    : Vector3.One;
                var overrides = new Dictionary<string, PrefabMemberOverride>(StringComparer.Ordinal);
                if (pi.Overrides is not null)
                    foreach (var (key, ovDto) in pi.Overrides)
                        overrides[key] = FromOverrideDto(ovDto);
                level.PrefabInstances.Add(new LevelPrefabInstance
                {
                    Id = id,
                    PrefabPath = prefabPath,
                    Name = string.IsNullOrWhiteSpace(pi.Name) ? Path.GetFileNameWithoutExtension(prefabPath) : pi.Name,
                    Position = new Vector3(pi.Position[0], pi.Position[1], pi.Position[2]),
                    Rotation = rot,
                    Scale = scale,
                    SplineLink = ReadSplineLink(pi.Spline, dto.Splines, within is not null),
                    Overrides = overrides
                });
            }
        }

        if (dto.VegetationExclusions is not null)
        {
            foreach (var ex in dto.VegetationExclusions)
            {
                if (ex.Center is not { Length: 2 } || ex.HalfExtents is not { Length: 2 }
                    || !Array.TrueForAll(ex.Center, float.IsFinite) || !Array.TrueForAll(ex.HalfExtents, float.IsFinite)
                    || !float.IsFinite(ex.YawDeg))
                    throw new InvalidDataException("Invalid vegetationExclusion entry.");
                level.VegetationExclusions.Add(VegetationExclusion.FromCenterHalfExtentsYaw(
                    new Vector2(ex.Center[0], ex.Center[1]),
                    new Vector2(ex.HalfExtents[0], ex.HalfExtents[1]),
                    MathHelper.DegreesToRadians(ex.YawDeg)));
            }
            level.NotifyExclusionsChanged();
        }

        return level;
    }

    private static SplineJoin[] ReadJoins(SplineDto spline)
    {
        if (spline.Joins is not { Length: > 0 } numbers) return [];
        if (numbers.Length % 2 != 0 || !Array.TrueForAll(numbers, float.IsFinite))
            throw new InvalidDataException($"Spline '{spline.Name}' has invalid joins.");
        var joins = new SplineJoin[numbers.Length / 2];
        for (var i = 0; i < joins.Length; i++) joins[i] = new SplineJoin(numbers[i * 2], numbers[i * 2 + 1]);
        Array.Sort(joins, static (a, b) => a.At.CompareTo(b.At));
        return joins;
    }

    // A link to a spline that's gone is dropped, which leaves the prop where it stands.
    private static SplinePropLink? ReadSplineLink(SplinePropDto? link, List<SplineDto>? splines, bool keepAll) =>
        link is { Id: { } id, Set: { } set } && (keepAll || splines is not null && splines.Exists(s => s.Id == id))
            ? new SplinePropLink(id, set,
                Math.Clamp(link.Spacing ?? 4f, 0.5f, 100f), ReadOffset(link.Offset), link.AlignTangent ?? true)
            : null;

    private static SplinePropDto? ToSplineLinkDto(SplinePropLink? link) =>
        link is null
            ? null
            : new SplinePropDto
            {
                Id = link.SplineId,
                Set = link.SetId,
                Spacing = link.Spacing,
                Offset = OffsetToJson(link.Offset),
                AlignTangent = link.AlignTangent ? null : false
            };

    // An offset that's only to the side is one number, which is all that levels used to have.
    private static JsonElement? OffsetToJson(Vector3 offset) =>
        offset == Vector3.Zero ? null
        : offset is { Y: 0f, Z: 0f } ? JsonSerializer.SerializeToElement(offset.X)
        : JsonSerializer.SerializeToElement(new[] { offset.X, offset.Y, offset.Z });

    private static Vector3 ReadOffset(JsonElement? element)
    {
        var offset = element switch
        {
            { ValueKind: JsonValueKind.Number } n => new Vector3(n.GetSingle(), 0f, 0f),
            { ValueKind: JsonValueKind.Array } a when a.GetArrayLength() == 3 && a[0].ValueKind == JsonValueKind.Number
                && a[1].ValueKind == JsonValueKind.Number && a[2].ValueKind == JsonValueKind.Number =>
                new Vector3(a[0].GetSingle(), a[1].GetSingle(), a[2].GetSingle()),
            null or { ValueKind: JsonValueKind.Null } => Vector3.Zero,
            _ => throw new InvalidDataException("A spline's scatter offset must be a number or 3 numbers.")
        };
        return IsFinite(offset) ? offset : Vector3.Zero;
    }

    private static Vector3 ReadColor(float[]? arr, string field, Vector3 fallback)
    {
        if (arr is null) return fallback;
        if (arr.Length != 3 || !float.IsFinite(arr[0]) || !float.IsFinite(arr[1]) || !float.IsFinite(arr[2]))
            throw new InvalidDataException($"Material color '{field}' must have 3 finite floats.");
        return new Vector3(Math.Clamp(arr[0], 0f, 4f), Math.Clamp(arr[1], 0f, 4f), Math.Clamp(arr[2], 0f, 4f));
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    // Version 1 wrote one uniform number; version 2 writes [x, y, z].
    private static Vector3 ReadScale(JsonElement? element, string? objectName)
    {
        if (element is not { } e || e.ValueKind == JsonValueKind.Null) return Vector3.One;
        if (e.ValueKind == JsonValueKind.Number) return new Vector3(e.GetSingle());
        if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() == 3
            && e[0].ValueKind == JsonValueKind.Number && e[1].ValueKind == JsonValueKind.Number && e[2].ValueKind == JsonValueKind.Number)
            return new Vector3(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle());
        throw new InvalidDataException($"Object '{objectName}' scale must be a number or 3 numbers.");
    }

    private static string[] ReadTags(string?[] tags, string what)
    {
        foreach (var tag in tags)
            if (string.IsNullOrWhiteSpace(tag))
                throw new InvalidDataException($"Empty tag in {what}.");
        return tags!;
    }

    private static Guid StableGuid(string text) => new(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));

    internal static string ColliderToJson(ColliderMode mode) => mode switch
    {
        ColliderMode.Box => "box",
        ColliderMode.Convex => "convex",
        ColliderMode.TriMesh => "trimesh",
        _ => "none"
    };

    internal static ColliderMode ParseCollider(string? value) => (value ?? "none").Trim().ToLowerInvariant() switch
    {
        "none" => ColliderMode.None,
        "box" => ColliderMode.Box,
        "convex" => ColliderMode.Convex,
        "trimesh" => ColliderMode.TriMesh,
        var other => throw new InvalidDataException($"Unknown collider mode '{other}'.")
    };

    internal static LevelLightType ParseLightType(string? value) => (value ?? "point").Trim().ToLowerInvariant() switch
    {
        "point" => LevelLightType.Point,
        "spot" => LevelLightType.Spot,
        var other => throw new InvalidDataException($"Unknown light type '{other}'.")
    };

    internal static string VolumeKindToJson(LevelVolumeKind kind) => kind switch
    {
        LevelVolumeKind.Blocker => "blocker",
        LevelVolumeKind.Audio => "audio",
        LevelVolumeKind.Fog => "fog",
        LevelVolumeKind.VegetationExclusion => "vegetation-exclusion",
        LevelVolumeKind.PostProcess => "post-process",
        _ => "trigger"
    };

    internal static LevelVolumeKind ParseVolumeKind(string? value) => (value ?? "trigger").Trim().ToLowerInvariant() switch
    {
        "trigger" => LevelVolumeKind.Trigger,
        "blocker" => LevelVolumeKind.Blocker,
        "audio" => LevelVolumeKind.Audio,
        "fog" => LevelVolumeKind.Fog,
        "vegetation-exclusion" or "vegetationexclusion" or "exclusion" => LevelVolumeKind.VegetationExclusion,
        "post-process" or "postprocess" => LevelVolumeKind.PostProcess,
        var other => throw new InvalidDataException($"Unknown volume kind '{other}'.")
    };

    internal static string VolumeShapeToJson(LevelVolumeShape shape) => shape switch
    {
        LevelVolumeShape.Sphere => "sphere",
        LevelVolumeShape.Polygon => "polygon",
        _ => "box"
    };

    internal static LevelVolumeShape ParseVolumeShape(string? value) => (value ?? "box").Trim().ToLowerInvariant() switch
    {
        "box" => LevelVolumeShape.Box,
        "sphere" => LevelVolumeShape.Sphere,
        "polygon" => LevelVolumeShape.Polygon,
        var other => throw new InvalidDataException($"Unknown volume shape '{other}'.")
    };

    internal static string AttenuationToJson(AudioAttenuationModel model) => model switch
    {
        AudioAttenuationModel.None => "none",
        AudioAttenuationModel.Linear => "linear",
        AudioAttenuationModel.Exponential => "exponential",
        _ => "inverse"
    };

    internal static AudioAttenuationModel ParseAttenuation(string? value) => (value ?? "inverse").Trim().ToLowerInvariant() switch
    {
        "none" => AudioAttenuationModel.None,
        "inverse" => AudioAttenuationModel.Inverse,
        "linear" => AudioAttenuationModel.Linear,
        "exponential" => AudioAttenuationModel.Exponential,
        var other => throw new InvalidDataException($"Unknown audio attenuation model '{other}'.")
    };

    private static string TonemapperToJson(Tonemapper tm) => tm switch
    {
        Tonemapper.Aces => "aces",
        Tonemapper.AgX => "agx",
        Tonemapper.AgXPunchy => "agx-punchy",
        _ => "tony-mcmapface"
    };

    private static Tonemapper ParseTonemapper(string? value) => (value ?? "tony-mcmapface").Trim().ToLowerInvariant() switch
    {
        "aces" => Tonemapper.Aces,
        "agx" => Tonemapper.AgX,
        "agx-punchy" or "agxpunchy" => Tonemapper.AgXPunchy,
        "tony-mcmapface" or "tonymcmapface" => Tonemapper.TonyMcMapface,
        var other => throw new InvalidDataException($"Unknown tonemapper '{other}'.")
    };

    private static PrefabMemberOverrideDto ToOverrideDto(PrefabMemberOverride ov) => new()
    {
        Name = ov.Name,
        Mesh = ov.Mesh,
        Position = ov.Position is { } p ? [p.X, p.Y, p.Z] : null,
        Rotation = ov.Rotation is { } r ? [r.X, r.Y, r.Z] : null,
        Scale = ov.Scale is { } s ? [s.X, s.Y, s.Z] : null,
        Layer = ov.Layer,
        Tags = ov.Tags is { } t ? [.. t] : null,
        Static = ov.Static,
        CastShadows = ov.CastShadows,
        Collider = ov.Collider is { } c ? ColliderToJson(c) : null,
        ClearVegetationPadding = ov.ClearVegetationPadding,
        LightType = ov.LightType is { } lt ? (lt == LevelLightType.Spot ? "spot" : "point") : null,
        Color = ov.Color is { } col ? [col.X, col.Y, col.Z] : null,
        Intensity = ov.Intensity,
        Radius = ov.Radius,
        InnerConeDegrees = ov.InnerConeDegrees,
        OuterConeDegrees = ov.OuterConeDegrees,
        NightOnly = ov.NightOnly,
        TimeCurve = ov.TimeCurve is { } tc ? new LightTimeCurveDto { StartHour = tc.StartHour, EndHour = tc.EndHour, FadeHours = tc.FadeHours } : null,
        Enabled = ov.Enabled,
        VolumeKind = ov.VolumeKind is { } vk ? VolumeKindToJson(vk) : null,
        VolumeShape = ov.VolumeShape is { } vs ? VolumeShapeToJson(vs) : null,
        Extents = ov.Extents is { } ex ? [ex.X, ex.Y, ex.Z] : null,
        Properties = ov.Properties is { Count: > 0 } props ? new Dictionary<string, JsonElement>(props) : null,
        RemovedProperties = ov.RemovedProperties is { Count: > 0 } rem ? [.. rem] : null,
        Components = ov.Components is { Count: > 0 } comps ? ToComponentDtos(comps) : null,
        RemovedComponents = ov.RemovedComponents is { Count: > 0 } remComps ? [.. remComps] : null,
        Graphs = ov.Graphs is null ? null : LevelGraphRef.ToDtos(ov.Graphs) ?? []
    };

    private static PrefabMemberOverride FromOverrideDto(PrefabMemberOverrideDto d) => new()
    {
        Name = d.Name,
        Mesh = d.Mesh?.Replace('\\', '/'),
        Position = d.Position is { Length: 3 } ? new Vector3(d.Position[0], d.Position[1], d.Position[2]) : null,
        Rotation = d.Rotation is { Length: 3 } ? new Vector3(d.Rotation[0], d.Rotation[1], d.Rotation[2]) : null,
        Scale = d.Scale is { Length: 3 } ? new Vector3(d.Scale[0], d.Scale[1], d.Scale[2]) : null,
        Layer = d.Layer,
        Tags = d.Tags is null ? null : ReadTags(d.Tags, "prefab override tags"),
        Static = d.Static,
        CastShadows = d.CastShadows,
        Collider = d.Collider is not null ? ParseCollider(d.Collider) : null,
        ClearVegetationPadding = d.ClearVegetationPadding,
        LightType = d.LightType is not null ? ParseLightType(d.LightType) : null,
        Color = d.Color is { Length: 3 } ? new Vector3(d.Color[0], d.Color[1], d.Color[2]) : null,
        Intensity = d.Intensity,
        Radius = d.Radius,
        InnerConeDegrees = d.InnerConeDegrees,
        OuterConeDegrees = d.OuterConeDegrees,
        NightOnly = d.NightOnly,
        TimeCurve = d.TimeCurve is { } tc ? new LightTimeCurve(tc.StartHour, tc.EndHour, tc.FadeHours) : null,
        Enabled = d.Enabled,
        VolumeKind = d.VolumeKind is not null ? ParseVolumeKind(d.VolumeKind) : null,
        VolumeShape = d.VolumeShape is not null ? ParseVolumeShape(d.VolumeShape) : null,
        Extents = d.Extents is { Length: 3 } ? new Vector3(d.Extents[0], d.Extents[1], d.Extents[2]) : null,
        Properties = d.Properties is null ? null : new Dictionary<string, JsonElement>(d.Properties),
        RemovedProperties = d.RemovedProperties is null ? null : d.RemovedProperties.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k!).ToArray(),
        Components = d.Components is null ? null : ReadComponents(d.Components, "prefab override"),
        RemovedComponents = d.RemovedComponents is null ? null : d.RemovedComponents.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k!).ToArray(),
        Graphs = d.Graphs is null ? null : LevelGraphRef.FromDtos(d.Graphs)
    };

    internal static List<ComponentDataDto> ToComponentDtos(IReadOnlyList<LevelComponentData> components)
    {
        var list = new List<ComponentDataDto>(components.Count);
        foreach (var comp in components)
        {
            var data = comp.Data.ValueKind == JsonValueKind.Undefined ? EmptyJsonObject : comp.Data.Clone();
            list.Add(new ComponentDataDto { Type = comp.Type, Data = data });
        }
        return list;
    }

    internal static LevelComponentData[] ReadComponents(List<ComponentDataDto>? dtos, string ownerDesc)
    {
        if (dtos is null || dtos.Count == 0) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new LevelComponentData[dtos.Count];
        for (var i = 0; i < dtos.Count; i++)
        {
            var dto = dtos[i];
            var type = dto.Type?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(type))
                throw new InvalidDataException($"Empty component type on {ownerDesc}.");
            if (!seen.Add(type))
                throw new InvalidDataException($"Duplicate component type '{type}' on {ownerDesc}.");
            var data = dto.Data is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } el
                ? el.Clone()
                : EmptyJsonObject;
            result[i] = new LevelComponentData(type, data);
        }
        return result;
    }

    private static readonly JsonElement EmptyJsonObject = CreateEmptyJsonObject();

    private static JsonElement CreateEmptyJsonObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    private static string SplineKindToJson(SplineKind kind) => kind switch
    {
        SplineKind.Road => "road",
        SplineKind.Trail => "trail",
        SplineKind.River => "river",
        SplineKind.Fence => "fence",
        _ => "custom"
    };

    private static SplineKind ParseSplineKind(string? value) => (value ?? "road").Trim().ToLowerInvariant() switch
    {
        "road" => SplineKind.Road,
        "trail" => SplineKind.Trail,
        "river" => SplineKind.River,
        "fence" => SplineKind.Fence,
        "custom" => SplineKind.Custom,
        var other => throw new InvalidDataException($"Unknown spline kind '{other}'.")
    };

    private static string WeatherToJson(WeatherMode mode) => mode switch
    {
        WeatherMode.Clear => "clear",
        WeatherMode.LightSnow => "light-snow",
        WeatherMode.HeavySnow => "heavy-snow",
        WeatherMode.LightRain => "light-rain",
        WeatherMode.HeavyRain => "heavy-rain",
        _ => "auto"
    };

    private static WeatherMode ParseWeather(string? value) => (value ?? "auto").Trim().ToLowerInvariant() switch
    {
        "auto" => WeatherMode.Auto,
        "clear" or "none" or "off" => WeatherMode.Clear,
        "snow" or "light-snow" or "lightsnow" => WeatherMode.LightSnow,
        "heavy-snow" or "heavysnow" => WeatherMode.HeavySnow,
        "rain" or "light-rain" or "lightrain" => WeatherMode.LightRain,
        "heavy-rain" or "heavyrain" => WeatherMode.HeavyRain,
        var other => throw new InvalidDataException($"Unknown weather mode '{other}'.")
    };

    internal sealed class LevelDto
    {
        public int Version { get; set; }
        public MetadataDto? Metadata { get; set; }
        public List<ImportDto>? Imports { get; set; }

        /// <summary>Version 1 only; version 2 keeps it in <see cref="Metadata" />.</summary>
        public string? Name { get; set; }

        public SizeDto? Size { get; set; }
        public WorldPartitionDto? WorldPartition { get; set; }
        public string? Outside { get; set; }
        public HeightRangeDto? HeightRange { get; set; }
        public BaseDto? Base { get; set; }

        /// <summary>Version 1 only; version 2 writes <see cref="Spawns" />.</summary>
        public SpawnDto? Spawn { get; set; }

        public List<SpawnDto>? Spawns { get; set; }
        public EnvironmentDto? Environment { get; set; }
        public int[]? TreeBark { get; set; }
        public List<MaterialDto>? Materials { get; set; }
        public List<ObjectDto>? Objects { get; set; }
        public List<LightDto>? Lights { get; set; }
        public List<VolumeDto>? Volumes { get; set; }
        public List<AudioEmitterDto>? AudioEmitters { get; set; }
        public List<WaterBodyDto>? WaterBodies { get; set; }
        public List<SplineDto>? Splines { get; set; }
        public List<DecalDto>? Decals { get; set; }
        public List<ProbeDto>? Probes { get; set; }
        public List<OffMeshLinkDto>? OffMeshLinks { get; set; }
        public List<BookmarkDto>? Bookmarks { get; set; }
        public List<JunctionDto>? Junctions { get; set; }
        public List<PrefabInstanceDto>? PrefabInstances { get; set; }
        public List<ExclusionDto>? VegetationExclusions { get; set; }
    }

    internal sealed class MetadataDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Author { get; set; }
        public string? Description { get; set; }
        public string?[]? Tags { get; set; }
    }

    internal sealed class ImportDto
    {
        public string? Path { get; set; }
        public string? Alias { get; set; }
    }

    internal sealed class HeightRangeDto
    {
        public float Min { get; set; } = Level.MinSculptHeight;
        public float Max { get; set; } = Level.MaxSculptHeight;
    }

    internal sealed class SizeDto
    {
        public int[]? Min { get; set; }
        public int[]? Max { get; set; }
    }

    internal sealed class BaseDto
    {
        public string? Generator { get; set; }
        public int Seed { get; set; }
        public bool? Ground { get; set; }
        public bool? Plots { get; set; }
        public float? TreeLine { get; set; }
        public float? SnowLine { get; set; }
    }

    internal sealed class BookmarkDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public float[]? Position { get; set; }
        public float Yaw { get; set; } = -90f;
        public float Pitch { get; set; }
    }

    internal sealed class SpawnDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string?[]? Tags { get; set; }
        public float[]? Position { get; set; }
        public float Yaw { get; set; } = -90f;
        public float Pitch { get; set; }
    }

    internal sealed class EnvironmentDto
    {
        public float Season { get; set; } = Seasons.Summer;
        public float Time { get; set; } = 16f + 50f / 60f;
        public int Year { get; set; } = 2027;
        public string? Weather { get; set; } = "auto";
        public float? DayLengthMinutes { get; set; }
        public float? WindDirectionDeg { get; set; }
        public float? WindStrength { get; set; }
        public float? HazeDensity { get; set; }
        public float? HazeHeightFalloff { get; set; }
        public float? CloudCoverage { get; set; }
        public string? Tonemapper { get; set; }
        public float? MoonAge { get; set; }
        public bool? FollowCalendar { get; set; }
        public float? NightSkyBrightness { get; set; }
        public float? CloudDensity { get; set; }
        public float? CloudShadowStrength { get; set; }
        public float? PrecipitationAmount { get; set; }
        public float? FallingLeafAmount { get; set; }
        public float? SkyIntensity { get; set; }
        public float? MieAnisotropy { get; set; }
        public bool? AutoExposure { get; set; }
        public float? ExposureEv { get; set; }
        public bool? NightVision { get; set; }
        public float? BloomIntensity { get; set; }
        public float? BloomThreshold { get; set; }
    }

    internal sealed class MaterialDto
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Variant { get; set; }
        public float[]? Low { get; set; }
        public float[]? High { get; set; }
        public float[]? Accent { get; set; }
        public float[]? Secondary { get; set; }
        public float? Roughness { get; set; }
        public float? RoughnessHigh { get; set; }
        public float? Grass { get; set; }
        public float? Trees { get; set; }
        public float? GrassHeight { get; set; }
        public float? Snow { get; set; }
        public float? Scale { get; set; }
        public float? WarpStrength { get; set; }
        public float? DisplacementHeight { get; set; }
        public float? NormalIntensity { get; set; }
        public int? NoiseOctaves { get; set; }
        public float? UnderstoryWeight { get; set; }
        public float? Extra0 { get; set; }
        public string? FootstepTag { get; set; }
        public string? AlbedoTexture { get; set; }
        public string? NormalTexture { get; set; }
        public string? OrmTexture { get; set; }
        public string? HeightTexture { get; set; }
        public float? TileMeters { get; set; }
    }

    internal sealed class ObjectDto
    {
        public Guid? Id { get; set; }
        public Guid? ParentId { get; set; }
        public Guid? PrefabInstanceId { get; set; }
        public string? PrefabMemberId { get; set; }
        public SplinePropDto? Spline { get; set; }
        public string? Name { get; set; }
        public string? Mesh { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public JsonElement? Scale { get; set; }
        public string? Layer { get; set; }
        public string?[]? Tags { get; set; }
        public bool? Static { get; set; }
        public bool? CastShadows { get; set; }
        public bool? AlwaysLoaded { get; set; }
        public string? Collider { get; set; }
        public float? ClearVegetationPadding { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
        public List<ComponentDataDto>? Components { get; set; }
        public List<LevelGraphRef.Dto>? Graphs { get; set; }
    }

    /// <summary>The spline an object follows; see <see cref="SplinePropLink" />.</summary>
    internal sealed class SplinePropDto
    {
        public Guid? Id { get; set; }
        public Guid? Set { get; set; }
        public float? Spacing { get; set; }
        public JsonElement? Offset { get; set; }
        public bool? AlignTangent { get; set; }
    }

    internal sealed class ComponentDataDto
    {
        public string? Type { get; set; }
        public JsonElement? Data { get; set; }
    }

    internal sealed class SplineDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public bool? Closed { get; set; }
        public float? Width { get; set; }
        public float? BlendWidth { get; set; }
        public int? MaterialId { get; set; }
        public int? BankMaterialId { get; set; }
        public bool? ClearVegetation { get; set; }
        public float? ChannelDepth { get; set; }
        public RoadDto? Road { get; set; }
        public string? ScatterMesh { get; set; }
        public float? ScatterSpacing { get; set; }
        public JsonElement? ScatterOffset { get; set; }
        public bool? ScatterAlignTangent { get; set; }
        public List<SplinePointDto>? Points { get; set; }
        public bool? Even { get; set; }

        /// <summary>Place and height of every <see cref="SplineJoin" />, one after another.</summary>
        public float[]? Joins { get; set; }

        /// <summary>The <see cref="LevelSpline.Stamp" />.</summary>
        public int? Layer { get; set; }

        /// <summary>What <see cref="SampledStamp" /> reads, in levels saved before <see cref="Layer" /> was there.</summary>
        public string? Stamp { get; set; }
    }

    internal sealed class SplinePointDto
    {
        public float[]? Position { get; set; }
        public float[]? TangentIn { get; set; }
        public float[]? TangentOut { get; set; }
    }

    internal sealed class LightTimeCurveDto
    {
        public float StartHour { get; set; }
        public float EndHour { get; set; }
        public float FadeHours { get; set; } = 0.5f;
    }

    internal sealed class LightDto
    {
        public Guid? Id { get; set; }
        public Guid? ParentId { get; set; }
        public Guid? PrefabInstanceId { get; set; }
        public string? PrefabMemberId { get; set; }
        public string? Name { get; set; }
        public string? Type { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Color { get; set; }
        public float? Intensity { get; set; }
        public float? Radius { get; set; }
        public float? InnerConeDegrees { get; set; }
        public float? OuterConeDegrees { get; set; }
        public bool? NightOnly { get; set; }
        public LightTimeCurveDto? TimeCurve { get; set; }
        public bool? Enabled { get; set; }
        public string?[]? Tags { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
    }

    internal sealed class VolumeDto
    {
        public Guid? Id { get; set; }
        public Guid? ParentId { get; set; }
        public Guid? PrefabInstanceId { get; set; }
        public string? PrefabMemberId { get; set; }
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public string? Shape { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Extents { get; set; }
        public List<float[]>? Polygon { get; set; }
        public string?[]? Tags { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
    }

    internal sealed class AudioEmitterDto
    {
        public Guid? Id { get; set; }
        public Guid? ParentId { get; set; }
        public Guid? PrefabInstanceId { get; set; }
        public string? PrefabMemberId { get; set; }
        public string? Name { get; set; }
        public string? Clip { get; set; }
        public float[]? Position { get; set; }
        public float? Volume { get; set; }
        public float? Pitch { get; set; }
        public float? MinDistance { get; set; }
        public float? MaxDistance { get; set; }
        public float? Rolloff { get; set; }
        public string? Attenuation { get; set; }
        public bool? Looping { get; set; }
        public bool? Occlude { get; set; }
        public bool? NightOnly { get; set; }
        public bool? Enabled { get; set; }
        public string?[]? Tags { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
    }

    internal sealed class WaterBodyDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public float? Elevation { get; set; }
        public float[]? Center { get; set; }
        public float[]? HalfExtents { get; set; }
        public List<float[]>? Polygon { get; set; }
        public Guid? SplineId { get; set; }
        public float? WaveScale { get; set; }
        public float? Clarity { get; set; }
        public float[]? ShallowColor { get; set; }
        public float[]? DeepColor { get; set; }
        public float? FoamThreshold { get; set; }
        public float? FlowSpeed { get; set; }
        public float? RefractionStrength { get; set; }
        public float? Roughness { get; set; }
        public string?[]? Tags { get; set; }
        public bool? Enabled { get; set; }
    }

    private static string WaterKindToJson(WaterBodyKind kind) => kind switch
    {
        WaterBodyKind.River => "river",
        WaterBodyKind.Ocean => "ocean",
        _ => "lake"
    };

    private static WaterBodyKind ParseWaterKind(string? raw) => (raw ?? "lake").Trim().ToLowerInvariant() switch
    {
        "river" => WaterBodyKind.River,
        "ocean" or "sea" => WaterBodyKind.Ocean,
        "lake" or "pond" or "" => WaterBodyKind.Lake,
        _ => throw new InvalidDataException($"Unknown water body kind '{raw}'.")
    };

    internal sealed class PrefabInstanceDto
    {
        public Guid? Id { get; set; }
        public string? PrefabPath { get; set; }
        public string? Name { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Scale { get; set; }
        public SplinePropDto? Spline { get; set; }
        public Dictionary<string, PrefabMemberOverrideDto>? Overrides { get; set; }
    }

    internal sealed class PrefabMemberOverrideDto
    {
        public string? Name { get; set; }
        public string? Mesh { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Scale { get; set; }
        public string? Layer { get; set; }
        public string?[]? Tags { get; set; }
        public bool? Static { get; set; }
        public bool? CastShadows { get; set; }
        public string? Collider { get; set; }
        public float? ClearVegetationPadding { get; set; }
        public string? LightType { get; set; }
        public float[]? Color { get; set; }
        public float? Intensity { get; set; }
        public float? Radius { get; set; }
        public float? InnerConeDegrees { get; set; }
        public float? OuterConeDegrees { get; set; }
        public bool? NightOnly { get; set; }
        public LightTimeCurveDto? TimeCurve { get; set; }
        public bool? Enabled { get; set; }
        public string? VolumeKind { get; set; }
        public string? VolumeShape { get; set; }
        public float[]? Extents { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
        public string?[]? RemovedProperties { get; set; }
        public List<ComponentDataDto>? Components { get; set; }
        public string?[]? RemovedComponents { get; set; }
        public List<LevelGraphRef.Dto>? Graphs { get; set; }
    }

    internal sealed class DecalDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Scale { get; set; }
        public string? AlbedoTexture { get; set; }
        public string? NormalTexture { get; set; }
        public string? OrmTexture { get; set; }
        public float[]? TintAndOpacity { get; set; }
        public int? Priority { get; set; }
        public float? FadeAngleCos { get; set; }
        public uint? Channels { get; set; }
        public bool? Enabled { get; set; }
    }

    internal sealed class ProbeDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? HalfExtents { get; set; }
        public float? BlendDistance { get; set; }
        public uint? Priority { get; set; }
        public float? Intensity { get; set; }
        public bool? IsSphere { get; set; }
        public bool? Enabled { get; set; }
        public string? CubemapPath { get; set; }
        public float[]? ShCoefficients { get; set; }
    }

    internal sealed class OffMeshLinkDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public float[]? Start { get; set; }
        public float[]? End { get; set; }
        public float? Radius { get; set; }
        public bool? Bidirectional { get; set; }
        public int? Area { get; set; }
        public int? Flags { get; set; }
    }

    internal sealed class WorldPartitionDto
    {
        public float? CellSize { get; set; }
        public float? LoadRadius { get; set; }
        public float? HlodRadius { get; set; }
        public float? CrossFadeWidth { get; set; }
    }

    internal sealed class ExclusionDto
    {
        public float[]? Center { get; set; }
        public float[]? HalfExtents { get; set; }
        public float YawDeg { get; set; }
    }
}
