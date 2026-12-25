using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Cook;

/// <summary>A cooked model in an assets folder: its mesh file, the source it came from, and its texture files.</summary>
public sealed record CookedModelEntry(string Mesh, string Source, IReadOnlyList<string> Textures);

/// <summary>High-level scene and single-model cooking helpers shared by the CLI and <c>Sundex.Editor</c>.</summary>
public static class SceneCooker
{
    /// <summary>The manifest that records where each cooked model in an assets folder came from.</summary>
    public const string ManifestFileName = "manifest.snx.json";

    private static readonly Lock ManifestLock = new();

    // The file each source image was cooked to, for as long as the program runs.
    private static readonly ConcurrentDictionary<string, string> CookedTextures = new(StringComparer.Ordinal);

    /// <summary>
    ///     Cooks one <c>.gltf</c> or <c>.glb</c> model and all of its referenced textures (external, GLB-packed, or
    ///     <c>data:</c> URI) into <paramref name="outputAssetsDir" />, returning the written <c>.snx.mesh</c> full path.
    ///     Files are named <c>&lt;stem&gt;_&lt;hash8&gt;</c> after their cooked content, so two sources with the same
    ///     name never overwrite each other and cooking the same source again writes nothing new. The model is recorded
    ///     in the folder's <see cref="ManifestFileName" />.
    /// </summary>
    public static string CookModel(string sourceGltfOrGlb, string outputAssetsDir, bool quantizePositions = true)
    {
        Directory.CreateDirectory(outputAssetsDir);
        var model = GltfCooker.CookWithTextures(sourceGltfOrGlb, quantizePositions);

        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        var textures = new List<string>(model.Textures.Count);
        foreach (var tex in model.Textures)
        {
            // Models often share textures, which are what takes the time.
            var stem = Slug(Path.GetFileNameWithoutExtension(tex.OutputFileName));
            var key = $"{outputAssetsDir}|{stem}|{Convert.ToHexString(SHA256.HashData(tex.EncodedBytes))}|{tex.Srgb}|{tex.IsNormalMap}";
            if (!CookedTextures.TryGetValue(key, out var name) || !File.Exists(Path.Combine(outputAssetsDir, name)))
            {
                var bytes = Serialize(TextureCooker.Cook(tex.EncodedBytes, tex.Srgb, isNormalMap: tex.IsNormalMap).Write);
                name = $"{stem}_{Hash8(bytes)}.ktx2";
                WriteNew(Path.Combine(outputAssetsDir, name), bytes);
                CookedTextures[key] = name;
            }
            renamed[tex.OutputFileName] = name;
            textures.Add(name);
        }

        foreach (var m in model.Mesh.Materials)
        {
            m.BaseColorTexture = Renamed(m.BaseColorTexture);
            m.NormalTexture = Renamed(m.NormalTexture);
            m.MetallicRoughnessTexture = Renamed(m.MetallicRoughnessTexture);
            m.EmissiveTexture = Renamed(m.EmissiveTexture);
            m.HeightTexture = Renamed(m.HeightTexture);
        }

        var meshBytes = Serialize(model.Mesh.Write);
        var meshName = $"{Slug(Path.GetFileNameWithoutExtension(sourceGltfOrGlb))}_{Hash8(meshBytes)}{CookedMesh.FileExtension}";
        var meshPath = Path.Combine(outputAssetsDir, meshName);
        WriteNew(meshPath, meshBytes);
        RecordInManifest(outputAssetsDir, new CookedModelEntry(meshName, Path.GetFullPath(sourceGltfOrGlb), textures));
        return meshPath;

        string? Renamed(string? uri) => uri is not null && renamed.TryGetValue(uri, out var name) ? name : uri;
    }

    /// <summary>
    ///     Cooks one standalone texture (<c>.png</c>/<c>.jpg</c>/<c>.tga</c>/<c>.bmp</c> or pre-cooked <c>.ktx2</c>)
    ///     into <paramref name="outputAssetsDir" /> with content-hashed filename <c>&lt;stem&gt;_&lt;hash8&gt;.ktx2</c>
    ///     and BC7/BC5 compression, returning the full path written.
    /// </summary>
    public static string CookTexture(string sourceImagePath, string outputAssetsDir, bool srgb = true, bool isNormalMap = false)
    {
        Directory.CreateDirectory(outputAssetsDir);
        var ext = Path.GetExtension(sourceImagePath);
        byte[] bytes = ext.Equals(".ktx2", StringComparison.OrdinalIgnoreCase)
            ? File.ReadAllBytes(sourceImagePath)
            : Serialize(TextureCooker.Cook(sourceImagePath, srgb, isNormalMap: isNormalMap).Write);
        var name = $"{Slug(Path.GetFileNameWithoutExtension(sourceImagePath))}_{Hash8(bytes)}.ktx2";
        var dst = Path.Combine(outputAssetsDir, name);
        WriteNew(dst, bytes);
        return dst;
    }

    /// <summary>Reads the cooked models recorded in <paramref name="assetsDir" />'s manifest; empty when it has none.</summary>
    public static List<CookedModelEntry> ReadManifest(string assetsDir)
    {
        var path = Path.Combine(assetsDir, ManifestFileName);
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<ManifestDto>(File.ReadAllBytes(path), ManifestJson)?.Models ?? [];
    }

    /// <summary>Removes <paramref name="meshFileName" /> from <paramref name="assetsDir" />'s manifest if present.</summary>
    public static void RemoveFromManifest(string assetsDir, string meshFileName)
    {
        lock (ManifestLock)
        {
            var path = Path.Combine(assetsDir, ManifestFileName);
            if (!File.Exists(path)) return;
            var models = ReadManifest(assetsDir);
            if (models.RemoveAll(m => string.Equals(m.Mesh, meshFileName, StringComparison.OrdinalIgnoreCase)) == 0)
                return;
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(new ManifestDto { Models = models }, ManifestJson));
            File.Move(tmp, path, overwrite: true);
        }
    }

    private static void RecordInManifest(string assetsDir, CookedModelEntry entry)
    {
        // ponytail: one process-wide lock; two processes cooking into one folder at once can still drop an entry.
        lock (ManifestLock)
        {
            var models = ReadManifest(assetsDir);
            models.RemoveAll(m => string.Equals(m.Mesh, entry.Mesh, StringComparison.OrdinalIgnoreCase));
            models.Add(entry);
            models.Sort((a, b) => string.CompareOrdinal(a.Mesh, b.Mesh));
            var path = Path.Combine(assetsDir, ManifestFileName);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(new ManifestDto { Models = models }, ManifestJson));
            File.Move(tmp, path, overwrite: true);
        }
    }

    // Names carry their content's hash, so a file already there holds these bytes.
    private static void WriteNew(string path, byte[] bytes)
    {
        if (File.Exists(path)) return;
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    private static byte[] Serialize(Action<Stream> write)
    {
        using var ms = new MemoryStream();
        write(ms);
        return ms.ToArray();
    }

    private static string Hash8(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes))[..8];

    private static string Slug(string stem)
    {
        var chars = stem.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (!char.IsAsciiLetterOrDigit(chars[i]) && chars[i] is not ('_' or '-')) chars[i] = '_';
        return chars.Length == 0 ? "asset" : new string(chars);
    }

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class ManifestDto
    {
        public int Version { get; set; } = 1;
        public List<CookedModelEntry> Models { get; set; } = [];
    }

    /// <summary>Cooks every <c>.gltf</c>/<c>.glb</c> and standalone texture under <paramref name="inputDir" /> into <paramref name="outputDir" />.</summary>
    public static void CookScene(string inputDir, string outputDir, bool quantizePositions = true, Action<string>? log = null)
    {
        Directory.CreateDirectory(outputDir);
        var modelFiles = new List<string>();
        var imageFiles = new List<string>();
        foreach (var file in Directory.EnumerateFiles(inputDir, "*.*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is ".gltf" or ".glb") modelFiles.Add(file);
            else if (ext is ".png" or ".jpg" or ".jpeg") imageFiles.Add(file);
        }

        // Cook models first so textures referenced by glTF/GLB materials receive exact sRGB / BC5 normal-map semantics
        // even when filenames are opaque hashes (e.g., Sponza).
        var cookedTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in modelFiles)
        {
            var rel = Path.GetRelativePath(inputDir, file);
            var dst = Path.Combine(outputDir, Path.ChangeExtension(rel, null) + CookedMesh.FileExtension);
            var dstDir = Path.GetDirectoryName(dst) ?? outputDir;
            Directory.CreateDirectory(dstDir);
            var result = GltfCooker.CookWithTextures(file, quantizePositions);
            foreach (var tex in result.Textures)
            {
                var dstTex = Path.GetFullPath(Path.Combine(dstDir, tex.OutputFileName));
                if (cookedTextures.Add(dstTex))
                {
                    var cookedTex = TextureCooker.Cook(tex.EncodedBytes, tex.Srgb, isNormalMap: tex.IsNormalMap);
                    cookedTex.Save(dstTex);
                    log?.Invoke($"Texture: {tex.OutputFileName} -> {dstTex} ({cookedTex.MipLevels.Length} mips, {cookedTex.Format})");
                }
            }
            result.Mesh.Save(dst);
            log?.Invoke($"Mesh: {rel} -> {dst} ({result.Mesh.VertexCount} verts, {result.Mesh.Indices.Length / 3} tris, {result.Mesh.Meshlets.Length} meshlets, {result.Mesh.Lods.Length} LODs)");
        }

        foreach (var file in imageFiles)
        {
            var rel = Path.GetRelativePath(inputDir, file);
            var dst = Path.GetFullPath(Path.Combine(outputDir, Path.ChangeExtension(rel, ".ktx2")));
            if (!cookedTextures.Add(dst))
                continue;

            var isNormal = rel.Contains("normal", StringComparison.OrdinalIgnoreCase);
            var srgb = !isNormal &&
                       !rel.Contains("rough", StringComparison.OrdinalIgnoreCase) &&
                       !rel.Contains("metal", StringComparison.OrdinalIgnoreCase);
            var cooked = TextureCooker.Cook(file, srgb, isNormalMap: isNormal);
            cooked.Save(dst);
            log?.Invoke($"Texture: {rel} -> {dst} ({cooked.MipLevels.Length} mips, {cooked.Format})");
        }
    }
}
