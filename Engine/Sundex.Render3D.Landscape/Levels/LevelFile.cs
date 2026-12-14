using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Lightweight header metadata read by in-game map pickers without loading chunks or assets.</summary>
public sealed record LevelMetadata(Guid Id, string Name, string Author, string Description, IReadOnlyList<string> Tags);

/// <summary>
///     Atomic save and strictly validated load for Sundex level folders (<c>level.snx.json</c> + <c>chunks.snx.bin</c>)
///     and packed <c>.snx.lvl</c> shipping archives. Loading also reads version 1 folders (<c>level.json</c> + <c>chunks.bin</c>);
///     saving always writes version 2.
/// </summary>
public static class LevelFile
{
    public const string ManifestFileName = "level.snx.json";
    public const string ChunksFileName = "chunks.snx.bin";
    public const string LegacyManifestFileName = "level.json";
    public const string LegacyChunksFileName = "chunks.bin";
    public const string AssetsDirName = "Assets";
    public const string BundleExtension = SnxArchive.LevelExtension;

    /// <summary>The editor's recovery snapshots inside a level folder, left out of exports.</summary>
    public const string AutosaveDirName = ".autosave";

    private static readonly JsonSerializerOptions JsonOptions = new()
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
        return new LevelSnapshot(ToDto(level), chunks);
    }

    /// <summary>A level's saved state, taken by <see cref="Capture" />.</summary>
    public sealed class LevelSnapshot
    {
        private readonly LevelDto _dto;
        private readonly List<LevelChunk> _chunks;

        internal LevelSnapshot(LevelDto dto, List<LevelChunk> chunks)
        {
            _dto = dto;
            _chunks = chunks;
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

            WriteAtomic(Path.Combine(fullFolder, ManifestFileName), SerializeManifestBytes());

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

        var level = FromDto(dto);
        level.FolderPath = fullFolder;

        if (loadChunks)
        {
            var chunksPath = Path.Combine(fullFolder, ChunksFileName);
            if (!File.Exists(chunksPath))
                chunksPath = Path.Combine(fullFolder, LegacyChunksFileName);
            if (File.Exists(chunksPath))
            {
                using var fs = new FileStream(chunksPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var chunks = LevelChunkStore.ReadAllFromStream(fs, level, Path.GetFileName(chunksPath));
                level.LoadChunks(chunks);
            }
        }

        return level;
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

        var level = FromDto(dto);
        level.FolderPath = Path.GetDirectoryName(archivePath);
        level.ArchivePath = archivePath;

        if (loadChunks && archive.Contains(ChunksFileName))
        {
            using var chunksStream = archive.OpenRead(ChunksFileName);
            var chunks = LevelChunkStore.ReadAllFromStream(chunksStream, level, ChunksFileName);
            level.LoadChunks(chunks);
        }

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
        }
        foreach (var obj in level.Objects)
        {
            if (!string.IsNullOrEmpty(obj.Mesh))
                LevelAssetResolver.ValidateReference(obj.Mesh, level.Imports);
            if (!IsFinite(obj.Position) || !IsFinite(obj.Rotation) || !IsFinite(obj.Scale))
                throw new InvalidDataException($"Object '{obj.Name}' has non-finite transform values.");
            if (!float.IsFinite(obj.ClearVegetationPadding) || obj.ClearVegetationPadding < 0f)
                throw new InvalidDataException($"Object '{obj.Name}' has invalid clearVegetationPadding.");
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

    private static LevelDto ToDto(Level level)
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
                Name = o.Name,
                Mesh = o.Mesh,
                Position = [o.Position.X, o.Position.Y, o.Position.Z],
                Rotation = [o.Rotation.X, o.Rotation.Y, o.Rotation.Z],
                Scale = JsonSerializer.SerializeToElement(new[] { o.Scale.X, o.Scale.Y, o.Scale.Z }),
                Layer = o.Layer.Length > 0 ? o.Layer : null,
                Tags = o.Tags.Count > 0 ? [.. o.Tags] : null,
                Static = o.Static ? null : false,
                CastShadows = o.CastShadows,
                Collider = ColliderToJson(o.Collider),
                ClearVegetationPadding = o.ClearVegetationPadding > 0f ? o.ClearVegetationPadding : null,
                Properties = o.Properties.Count > 0 ? new Dictionary<string, JsonElement>(o.Properties) : null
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
                    ScatterMesh = sp.ScatterMesh.Length > 0 ? sp.ScatterMesh.Replace('\\', '/') : null,
                    ScatterSpacing = sp.ScatterMesh.Length > 0 ? sp.ScatterSpacing : null,
                    ScatterOffset = sp.ScatterMesh.Length > 0 && sp.ScatterOffset != 0f ? sp.ScatterOffset : null,
                    ScatterAlignTangent = sp.ScatterMesh.Length > 0 ? sp.ScatterAlignTangent : null,
                    Points = pts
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
            Outside = level.Outside == LevelOutside.Void ? "void" : "base",
            HeightRange = new HeightRangeDto { Min = level.HeightRange.Min, Max = level.HeightRange.Max },
            Base = new BaseDto
            {
                Generator = level.Generator == LevelGenerator.Flat ? "flat" : "forest",
                Seed = level.Seed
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
                Tonemapper = TonemapperToJson(level.Environment.Tonemapper)
            },
            Spawns = spawns,
            TreeBark = [level.TreeBark[0], level.TreeBark[1], level.TreeBark[2]],
            Materials = materials,
            Objects = objects,
            Lights = lights,
            Volumes = volumes,
            Splines = splines,
            PrefabInstances = prefabInstances,
            VegetationExclusions = exclusions
        };
    }

    private static Level FromDto(LevelDto dto)
    {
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
            Outside = outside,
            Generator = generator,
            Seed = dto.Base?.Seed ?? 1337
        };
        if (dto.Metadata?.Tags is { } levelTags)
            level.Tags.AddRange(ReadTags(levelTags, "metadata.tags"));

        if (dto.HeightRange is { } hr)
        {
            if (!float.IsFinite(hr.Min) || !float.IsFinite(hr.Max) || hr.Min >= hr.Max)
                throw new InvalidDataException($"Invalid heightRange [{hr.Min}, {hr.Max}].");
            level.HeightRange = new LevelHeightRange(hr.Min, hr.Max);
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
                ParseTonemapper(env.Tonemapper));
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
                if (albedoTex.Length > 0) LevelAssetResolver.ValidateReference(albedoTex, level.Imports);
                if (normalTex.Length > 0) LevelAssetResolver.ValidateReference(normalTex, level.Imports);
                if (ormTex.Length > 0) LevelAssetResolver.ValidateReference(ormTex, level.Imports);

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
                    Snow = Math.Clamp(m.Snow ?? template.Snow, 0f, 2f),
                    Extra0 = m.Extra0 ?? template.Extra0,
                    UnderstoryWeight = Math.Clamp(m.UnderstoryWeight ?? template.UnderstoryWeight, 0f, 1f),
                    Settings = settings,
                    FootstepTag = m.FootstepTag?.Trim() ?? "",
                    AlbedoTexture = albedoTex,
                    NormalTexture = normalTex,
                    OrmTexture = ormTex,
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
                    Collider = ParseCollider(o.Collider),
                    ClearVegetationPadding = o.ClearVegetationPadding is { } pad && float.IsFinite(pad) && pad >= 0f ? pad : 0f,
                    Properties = o.Properties is null ? new Dictionary<string, JsonElement>() : new Dictionary<string, JsonElement>(o.Properties)
                });
            }

            foreach (var obj in level.Objects)
                if (obj.ParentId is { } parent && !ids.Contains(parent))
                    throw new InvalidDataException($"Object '{obj.Name}' has unknown parent {parent}.");
            foreach (var obj in level.Objects)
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
                    ScatterMesh = scatterMesh,
                    ScatterSpacing = Math.Clamp(sp.ScatterSpacing ?? 4.0f, 0.5f, 100f),
                    ScatterOffset = sp.ScatterOffset is { } off && float.IsFinite(off) ? off : 0f,
                    ScatterAlignTangent = sp.ScatterAlignTangent ?? true,
                    Points = pts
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
                var intensity = l.Intensity ?? 14f;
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
        RemovedProperties = ov.RemovedProperties is { Count: > 0 } rem ? [.. rem] : null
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
        RemovedProperties = d.RemovedProperties is null ? null : d.RemovedProperties.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k!).ToArray()
    };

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
        public List<SplineDto>? Splines { get; set; }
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
        public float? TileMeters { get; set; }
    }

    internal sealed class ObjectDto
    {
        public Guid? Id { get; set; }
        public Guid? ParentId { get; set; }
        public Guid? PrefabInstanceId { get; set; }
        public string? PrefabMemberId { get; set; }
        public string? Name { get; set; }
        public string? Mesh { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public JsonElement? Scale { get; set; }
        public string? Layer { get; set; }
        public string?[]? Tags { get; set; }
        public bool? Static { get; set; }
        public bool? CastShadows { get; set; }
        public string? Collider { get; set; }
        public float? ClearVegetationPadding { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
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
        public string? ScatterMesh { get; set; }
        public float? ScatterSpacing { get; set; }
        public float? ScatterOffset { get; set; }
        public bool? ScatterAlignTangent { get; set; }
        public List<SplinePointDto>? Points { get; set; }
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

    internal sealed class PrefabInstanceDto
    {
        public Guid? Id { get; set; }
        public string? PrefabPath { get; set; }
        public string? Name { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Scale { get; set; }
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
    }

    internal sealed class ExclusionDto
    {
        public float[]? Center { get; set; }
        public float[]? HalfExtents { get; set; }
        public float YawDeg { get; set; }
    }
}
