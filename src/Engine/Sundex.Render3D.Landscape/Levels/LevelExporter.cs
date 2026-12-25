using System.Text;
using System.Text.Json;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>How imported shared asset libraries are handled during level export.</summary>
public enum LevelExportMode
{
    /// <summary>Keeps <c>imports</c> declarations intact so shared <c>.snx.lib</c> packs stay external.</summary>
    Thin,

    /// <summary>Embeds every referenced imported library asset inside the exported bundle and removes external imports.</summary>
    Standalone
}

/// <summary>Options controlling <see cref="LevelExporter.Export" />.</summary>
public sealed class LevelExportOptions
{
    public LevelExportMode Mode { get; init; } = LevelExportMode.Standalone;
    public bool PackSingleArchive { get; init; } = true;
    public bool PruneOrphanedAssets { get; init; } = true;
    public IReadOnlyList<string> AssetSearchPaths { get; init; } = [];
    public byte[]? PreviewPngBytes { get; init; }

    /// <summary>The longest side a texture keeps, for a smaller bundle on phones. 0 keeps every texture as it is.</summary>
    public int MaxTextureSize { get; init; }
}

/// <summary>Summary returned after exporting a level folder or <c>.snx.lvl</c> shipping archive.</summary>
public sealed record LevelExportResult(string OutputPath, int EntryCount, long TotalBytes, int PrunedOrphans);

/// <summary>
///     Exports a <see cref="Level" /> to either a clean release folder or a single-file <c>.snx.lvl</c> archive,
///     supporting Thin (library-linked) and Standalone (self-contained) modes, orphan pruning, and <c>preview.png</c>.
/// </summary>
public static class LevelExporter
{
    public const string PreviewFileName = "preview.png";

    public static LevelExportResult Export(
        Level sourceLevel,
        string sourceAssetsRoot,
        string outputPath,
        LevelExportOptions? options = null)
    {
        options ??= new LevelExportOptions();

        SnxArchive? srcArchive = sourceLevel.ArchivePath is { } ap && File.Exists(ap) ? SnxArchive.Open(ap) : null;
        using var resolver = new LevelAssetResolver(sourceAssetsRoot, sourceLevel.Imports, options.AssetSearchPaths,
            srcArchive, ownsLevelArchive: srcArchive is not null);

        // Clone level manifest state cleanly via save/reload roundtrip in memory so we never mutate the live editor level.
        var exportLevel = CloneForExport(sourceLevel);

        var bundleFiles = new SortedDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var rewrittenMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var referencedLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string ProcessAsset(string assetPath, bool isMesh)
        {
            if (string.IsNullOrWhiteSpace(assetPath)) return assetPath;
            var normalized = assetPath.Replace('\\', '/');
            var isImported = normalized.StartsWith('$') || !File.Exists(LevelFile.ResolveAssetPath(sourceAssetsRoot, normalized));

            if (isImported && options.Mode == LevelExportMode.Thin)
            {
                // Thin mode leaves library imports external.
                return normalized;
            }

            if (rewrittenMap.TryGetValue(normalized, out var already))
                return already;

            string targetRel;
            if (isImported)
            {
                // Standalone mode embeds referenced library assets into local Assets/lib_<alias>/...
                var stripped = normalized.StartsWith('$')
                    ? "lib_" + normalized[1..]
                    : normalized;
                targetRel = stripped.StartsWith(LevelFile.AssetsDirName + "/", StringComparison.OrdinalIgnoreCase)
                    ? stripped
                    : $"{LevelFile.AssetsDirName}/{stripped}";
            }
            else
            {
                targetRel = normalized;
                referencedLocal.Add(targetRel);
            }

            rewrittenMap[normalized] = targetRel;
            if (resolver.Exists(normalized))
            {
                var bytes = resolver.ReadBytes(normalized);
                bundleFiles[targetRel] = bytes;

                // If this is a cooked mesh, also embed all KTX2 textures referenced by its materials!
                if (isMesh)
                {
                    using var ms = new MemoryStream(bytes, writable: false);
                    var mesh = CookedMesh.Read(ms);
                    var targetDir = Path.GetDirectoryName(targetRel)?.Replace('\\', '/') ?? "";
                    foreach (var mat in mesh.Materials)
                    {
                        foreach (var uri in mat.Textures)
                        {
                            if (string.IsNullOrEmpty(uri)) continue;
                            var ktxName = Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2");
                            var srcTex = resolver.ResolveRelativeTo(normalized, ktxName);
                            if (!resolver.Exists(srcTex)) continue;
                            var dstTex = string.IsNullOrEmpty(targetDir) ? ktxName : $"{targetDir}/{ktxName}";
                            if (!bundleFiles.ContainsKey(dstTex))
                                bundleFiles[dstTex] = resolver.ReadBytes(srcTex);
                            referencedLocal.Add(dstTex);
                        }
                    }
                }
            }

            return targetRel;
        }

        // Rewrite and gather objects
        for (var i = 0; i < exportLevel.Objects.Count; i++)
        {
            var obj = exportLevel.Objects[i];
            if (obj.Mesh.Length > 0)
                exportLevel.Objects[i] = obj with { Mesh = ProcessAsset(obj.Mesh, isMesh: true) };
        }

        // Rewrite and gather custom material textures
        foreach (var mat in exportLevel.Materials.CustomMaterials.ToArray())
        {
            var albedo = mat.AlbedoTexture.Length > 0 ? ProcessAsset(mat.AlbedoTexture, isMesh: false) : "";
            var normal = mat.NormalTexture.Length > 0 ? ProcessAsset(mat.NormalTexture, isMesh: false) : "";
            var orm = mat.OrmTexture.Length > 0 ? ProcessAsset(mat.OrmTexture, isMesh: false) : "";
            var height = mat.HeightTexture.Length > 0 ? ProcessAsset(mat.HeightTexture, isMesh: false) : "";
            if (albedo != mat.AlbedoTexture || normal != mat.NormalTexture || orm != mat.OrmTexture || height != mat.HeightTexture)
                exportLevel.Materials.Set(mat with { AlbedoTexture = albedo, NormalTexture = normal, OrmTexture = orm, HeightTexture = height });
        }

        // Rewrite and gather spline scatter meshes
        for (var i = 0; i < exportLevel.Splines.Count; i++)
        {
            var sp = exportLevel.Splines[i];
            if (sp.ScatterMesh.Length > 0)
                exportLevel.Splines[i] = sp with { ScatterMesh = ProcessAsset(sp.ScatterMesh, isMesh: true) };
        }

        // Rewrite and gather prefabs
        for (var i = 0; i < exportLevel.PrefabInstances.Count; i++)
        {
            var inst = exportLevel.PrefabInstances[i];
            var newPath = ProcessAsset(inst.PrefabPath, isMesh: false);
            if (newPath != inst.PrefabPath)
                exportLevel.PrefabInstances[i] = inst with { PrefabPath = newPath };
        }

        // Rewrite and gather audio emitter clips
        for (var i = 0; i < exportLevel.AudioEmitters.Count; i++)
        {
            var em = exportLevel.AudioEmitters[i];
            if (em.Clip.Length > 0)
            {
                var newClip = ProcessAsset(em.Clip, isMesh: false);
                if (newClip != em.Clip)
                    exportLevel.AudioEmitters[i] = em with { Clip = newClip };
            }
        }

        // Rewrite and gather Audio volume ambientClip paths
        for (var i = 0; i < exportLevel.Volumes.Count; i++)
        {
            var vol = exportLevel.Volumes[i];
            if (vol.Kind == LevelVolumeKind.Audio
                && vol.TryGetString("ambientClip", out var ambClip)
                && !string.IsNullOrWhiteSpace(ambClip))
            {
                var newClip = ProcessAsset(ambClip, isMesh: false);
                if (newClip != ambClip)
                {
                    var props = new Dictionary<string, JsonElement>(vol.Properties)
                    {
                        ["ambientClip"] = JsonSerializer.SerializeToElement(newClip)
                    };
                    exportLevel.Volumes[i] = vol with { Properties = props };
                }
            }
        }

        // Rewrite and gather decal textures & baked probe cubemaps
        for (var i = 0; i < exportLevel.Decals.Count; i++)
        {
            var d = exportLevel.Decals[i];
            var albedo = d.AlbedoTexture.Length > 0 ? ProcessAsset(d.AlbedoTexture, isMesh: false) : "";
            var normal = d.NormalTexture.Length > 0 ? ProcessAsset(d.NormalTexture, isMesh: false) : "";
            var orm = d.OrmTexture.Length > 0 ? ProcessAsset(d.OrmTexture, isMesh: false) : "";
            if (albedo != d.AlbedoTexture || normal != d.NormalTexture || orm != d.OrmTexture)
                exportLevel.Decals[i] = d with { AlbedoTexture = albedo, NormalTexture = normal, OrmTexture = orm };
        }
        for (var i = 0; i < exportLevel.Probes.Count; i++)
        {
            var p = exportLevel.Probes[i];
            if (p.CubemapPath.Length > 0)
            {
                var newCube = ProcessAsset(p.CubemapPath, isMesh: false);
                if (newCube != p.CubemapPath)
                    exportLevel.Probes[i] = p with { CubemapPath = newCube };
            }
        }

        if (options.Mode == LevelExportMode.Standalone)
            exportLevel.Imports.Clear();

        // Include non-orphaned (or all if PruneOrphanedAssets == false) local Assets/ files.
        var pruned = 0;
        var localAssetsDir = Path.Combine(sourceAssetsRoot, LevelFile.AssetsDirName);
        if (Directory.Exists(localAssetsDir))
        {
            foreach (var file in Directory.EnumerateFiles(localAssetsDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceAssetsRoot, file).Replace('\\', '/');
                if (rel.StartsWith('.') || rel.Contains("/.")) continue;
                if (string.Equals(Path.GetFileName(rel), "manifest.snx.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (bundleFiles.ContainsKey(rel)) continue;
                if (options.PruneOrphanedAssets && !referencedLocal.Contains(rel))
                {
                    pruned++;
                    continue;
                }
                bundleFiles[rel] = File.ReadAllBytes(file);
            }
        }

        // Include partitioned Cells/*.snx.cell files and baked Assets/HLOD/* proxies.
        var cellsDir = Path.Combine(sourceAssetsRoot, LevelCellFile.CellsDirName);
        if (Directory.Exists(cellsDir))
        {
            foreach (var file in Directory.EnumerateFiles(cellsDir, "*" + LevelCellFile.CellExtension, SearchOption.TopDirectoryOnly))
            {
                var rel = Path.GetRelativePath(sourceAssetsRoot, file).Replace('\\', '/');
                bundleFiles[rel] = File.ReadAllBytes(file);
            }
        }
        else if (srcArchive is not null)
        {
            foreach (var entry in srcArchive.Entries)
            {
                if (entry.Path.StartsWith(LevelCellFile.CellsDirName + "/", StringComparison.OrdinalIgnoreCase) &&
                    entry.Path.EndsWith(LevelCellFile.CellExtension, StringComparison.OrdinalIgnoreCase) &&
                    !bundleFiles.ContainsKey(entry.Path))
                {
                    bundleFiles[entry.Path] = srcArchive.ReadBytes(entry.Path);
                }
            }
        }

        var hlodDir = Path.Combine(sourceAssetsRoot, LevelFile.AssetsDirName, "HLOD");
        if (Directory.Exists(hlodDir))
        {
            foreach (var file in Directory.EnumerateFiles(hlodDir, "*", SearchOption.TopDirectoryOnly))
            {
                var rel = Path.GetRelativePath(sourceAssetsRoot, file).Replace('\\', '/');
                referencedLocal.Add(rel);
                if (!bundleFiles.ContainsKey(rel))
                    bundleFiles[rel] = File.ReadAllBytes(file);
            }
        }

        // Include baked NavMesh/<cx>_<cz>.snx.nav tiles from folder or source archive.
        var navDir = Path.Combine(sourceAssetsRoot, "NavMesh");
        if (Directory.Exists(navDir))
        {
            foreach (var file in Directory.EnumerateFiles(navDir, "*.snx.nav", SearchOption.TopDirectoryOnly))
            {
                var rel = Path.GetRelativePath(sourceAssetsRoot, file).Replace('\\', '/');
                bundleFiles[rel] = File.ReadAllBytes(file);
            }
        }
        else if (srcArchive is not null)
        {
            foreach (var entry in srcArchive.Entries)
            {
                if (entry.Path.StartsWith("NavMesh/", StringComparison.OrdinalIgnoreCase) &&
                    entry.Path.EndsWith(".snx.nav", StringComparison.OrdinalIgnoreCase) &&
                    !bundleFiles.ContainsKey(entry.Path))
                {
                    bundleFiles[entry.Path] = srcArchive.ReadBytes(entry.Path);
                }
            }
        }

        foreach (var (path, json) in exportLevel.Graphs)
            bundleFiles[path] = Encoding.UTF8.GetBytes(json);

        // Include preview.png (either captured bytes or existing preview.png from source folder).
        if (options.PreviewPngBytes is { Length: > 0 } preview)
            bundleFiles[PreviewFileName] = preview;
        else if (File.Exists(Path.Combine(sourceAssetsRoot, PreviewFileName)))
            bundleFiles[PreviewFileName] = File.ReadAllBytes(Path.Combine(sourceAssetsRoot, PreviewFileName));

        if (exportLevel.Ground is { } ground)
            bundleFiles[LevelFile.GroundFileName] = ground.Encode();
        if (exportLevel.Plots is { } plots)
            bundleFiles[LevelFile.PlotsFileName] = plots.Encode();

        if (options.MaxTextureSize > 0)
            foreach (var path in bundleFiles.Keys.Where(p => p.EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                var image = Ktx2Image.Read(new MemoryStream(bundleFiles[path]));
                var smaller = image.Shrink(options.MaxTextureSize);
                if (ReferenceEquals(smaller, image)) continue;
                using var shrunk = new MemoryStream();
                smaller.Write(shrunk);
                bundleFiles[path] = shrunk.ToArray();
            }

        // Capture manifest JSON + chunks.snx.bin v2 bytes.
        var snapshot = LevelFile.Capture(exportLevel);
        var manifestBytes = snapshot.SerializeManifestBytes();
        var chunksBytes = snapshot.SerializeChunksV2Bytes();
        if (snapshot.SerializeChunksOnTopBytes() is { } onTop) bundleFiles[LevelFile.ChunksOnTopFileName] = onTop;

        if (options.PackSingleArchive)
        {
            var entries = new List<(string Path, byte[] Data, bool Compress)>(bundleFiles.Count + 2)
            {
                (LevelFile.ManifestFileName, manifestBytes, true),
                (LevelFile.ChunksFileName, chunksBytes, false) // chunks.snx.bin v2 already compresses per-chunk blocks
            };
            foreach (var (rel, data) in bundleFiles)
            {
                var compress = !rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                               && !rel.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)
                               && !rel.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)
                               && !rel.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)
                               && rel is not (LevelFile.GroundFileName or LevelFile.PlotsFileName or LevelFile.ChunksOnTopFileName);
                entries.Add((rel, data, compress));
            }
            SnxArchive.Create(outputPath, SnxArchiveKind.Level, entries);
            var size = new FileInfo(outputPath).Length;
            return new LevelExportResult(Path.GetFullPath(outputPath), entries.Count, size, pruned);
        }
        else
        {
            var fullFolder = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(fullFolder);
            File.WriteAllBytes(Path.Combine(fullFolder, LevelFile.ManifestFileName), manifestBytes);
            File.WriteAllBytes(Path.Combine(fullFolder, LevelFile.ChunksFileName), chunksBytes);
            long total = manifestBytes.Length + chunksBytes.Length;
            foreach (var (rel, data) in bundleFiles)
            {
                var dst = Path.Combine(fullFolder, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.WriteAllBytes(dst, data);
                total += data.Length;
            }
            return new LevelExportResult(fullFolder, bundleFiles.Count + 2, total, pruned);
        }
    }

    private static Level CloneForExport(Level src)
    {
        var copy = new Level
        {
            Bounds = src.Bounds,
            Outside = src.Outside,
            Generator = src.Generator,
            Seed = src.Seed,
            Ground = src.Ground,
            Plots = src.Plots
        };
        src.CopyContentTo(copy);
        copy.LoadChunks(src.Chunks, src.ChunksOnTop);
        return copy;
    }
}
