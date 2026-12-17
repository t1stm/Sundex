using System.Security.Cryptography;
using System.Text.Json;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Cook;

/// <summary>Manifest stored as <c>library.snx.json</c> inside a shared asset library folder or <c>.snx.lib</c> archive.</summary>
public sealed class AssetLibraryManifest
{
    public const string FileName = "library.snx.json";
    public int Version { get; set; } = 1;
    public string Name { get; set; } = "Library";
    public List<AssetLibraryEntry> Assets { get; set; } = [];
}

public sealed record AssetLibraryEntry(string Path, string Kind, long SizeBytes, string Sha256);

/// <summary>Compiles and packs a shared asset library folder into a single-file <c>.snx.lib</c> archive.</summary>
public static class LibraryPacker
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    ///     Cooks any raw <c>.gltf</c>/<c>.glb</c>/<c>.png</c>/<c>.jpg</c> files in <paramref name="sourceDir" />,
    ///     preserves already-cooked <c>.snx.mesh</c>/<c>.ktx2</c>/<c>.snx.prefab</c> files, writes
    ///     <c>library.snx.json</c>, and packs everything into <paramref name="outputSnxLib" />.
    /// </summary>
    public static AssetLibraryManifest PackLibrary(
        string sourceDir,
        string outputSnxLib,
        bool quantizePositions = true,
        Action<string>? log = null)
    {
        var fullSrc = Path.GetFullPath(sourceDir);
        if (!Directory.Exists(fullSrc))
            throw new DirectoryNotFoundException($"Source library directory not found: '{fullSrc}'.");

        var libName = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullSrc));
        if (string.IsNullOrWhiteSpace(libName)) libName = "Library";

        var staging = Path.Combine(Path.GetTempPath(), "sundex-pack-lib-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var packedFiles = new SortedDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in Directory.EnumerateFiles(fullSrc, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(fullSrc, file).Replace('\\', '/');
                if (rel.StartsWith('.') || rel.Contains("/.")) continue;
                var lower = rel.ToLowerInvariant();

                if (lower.EndsWith(".gltf") || lower.EndsWith(".glb"))
                {
                    var cookedRel = Path.ChangeExtension(rel, null) + CookedMesh.FileExtension;
                    var cookedDir = Path.GetDirectoryName(cookedRel)?.Replace('\\', '/') ?? "";
                    var result = GltfCooker.CookWithTextures(file, quantizePositions);
                    foreach (var tex in result.Textures)
                    {
                        var texRel = string.IsNullOrEmpty(cookedDir) ? tex.OutputFileName : $"{cookedDir}/{tex.OutputFileName}";
                        if (!packedFiles.ContainsKey(texRel))
                        {
                            using var ms = new MemoryStream();
                            TextureCooker.Cook(tex.EncodedBytes, tex.Srgb, isNormalMap: tex.IsNormalMap).Write(ms);
                            packedFiles[texRel] = ms.ToArray();
                        }
                    }
                    using (var ms = new MemoryStream())
                    {
                        result.Mesh.Write(ms);
                        packedFiles[cookedRel] = ms.ToArray();
                    }
                    log?.Invoke($"Cooked {rel} -> {cookedRel} ({result.Mesh.Lods.Length} LODs, {result.Mesh.Meshlets.Length} meshlets)");
                }
                else if (lower.EndsWith(CookedMesh.FileExtension) || lower.EndsWith(CookedMesh.LegacyFileExtension)
                         || lower.EndsWith(".ktx2") || lower.EndsWith(".snx.prefab") || lower.EndsWith(".snx.col"))
                {
                    packedFiles[rel] = File.ReadAllBytes(file);
                }
                else if (lower.EndsWith(".png") || lower.EndsWith(".jpg") || lower.EndsWith(".jpeg"))
                {
                    var texRel = Path.ChangeExtension(rel, ".ktx2");
                    if (!packedFiles.ContainsKey(texRel))
                    {
                        var isNormal = lower.Contains("normal") || lower.Contains("_n.") || lower.EndsWith("_n.png");
                        var srgb = !isNormal && !lower.Contains("rough") && !lower.Contains("metal") && !lower.Contains("orm");
                        using var ms = new MemoryStream();
                        TextureCooker.Cook(file, srgb, isNormalMap: isNormal).Write(ms);
                        packedFiles[texRel] = ms.ToArray();
                    }
                }
            }

            var manifest = new AssetLibraryManifest { Name = libName };
            var entries = new List<(string Path, byte[] Data, bool Compress)>(packedFiles.Count + 1);
            foreach (var (relPath, data) in packedFiles)
            {
                var kind = relPath.EndsWith(CookedMesh.FileExtension, StringComparison.OrdinalIgnoreCase) ? "mesh"
                    : relPath.EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase) ? "texture"
                    : relPath.EndsWith(".snx.prefab", StringComparison.OrdinalIgnoreCase) ? "prefab"
                    : "asset";
                var hash = Convert.ToHexStringLower(SHA256.HashData(data));
                manifest.Assets.Add(new AssetLibraryEntry(relPath, kind, data.Length, hash));
                entries.Add((relPath, data, Compress: true));
            }

            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            entries.Insert(0, (AssetLibraryManifest.FileName, manifestBytes, Compress: true));

            SnxArchive.Create(outputSnxLib, SnxArchiveKind.Library, entries);
            log?.Invoke($"Packed {manifest.Assets.Count} asset(s) into {outputSnxLib}");
            return manifest;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
    }
}
