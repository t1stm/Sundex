namespace Sundex.Cook;

/// <summary>High-level scene and single-model cooking helpers shared by the CLI and <c>Sundex.Editor</c>.</summary>
public static class SceneCooker
{
    /// <summary>
    ///     Cooks one <c>.gltf</c> or <c>.glb</c> model and all of its referenced textures (external, GLB-packed, or
    ///     <c>data:</c> URI) into <paramref name="outputAssetsDir" />, returning the written <c>.sxms</c> full path.
    /// </summary>
    public static string CookModel(string sourceGltfOrGlb, string outputAssetsDir, bool quantizePositions = true)
    {
        Directory.CreateDirectory(outputAssetsDir);
        var modelResult = GltfCooker.CookWithTextures(sourceGltfOrGlb, quantizePositions);

        foreach (var tex in modelResult.Textures)
        {
            var dstTex = Path.Combine(outputAssetsDir, tex.OutputFileName);
            var cookedTex = TextureCooker.Cook(tex.EncodedBytes, tex.Srgb);
            cookedTex.Save(dstTex);
        }

        var stem = Path.GetFileNameWithoutExtension(sourceGltfOrGlb);
        var dstMesh = Path.Combine(outputAssetsDir, stem + ".sxms");
        modelResult.Mesh.Save(dstMesh);
        return dstMesh;
    }

    /// <summary>Cooks every <c>.gltf</c>/<c>.glb</c> and standalone texture under <paramref name="inputDir" /> into <paramref name="outputDir" />.</summary>
    public static void CookScene(string inputDir, string outputDir, bool quantizePositions = true, Action<string>? log = null)
    {
        Directory.CreateDirectory(outputDir);
        foreach (var file in Directory.EnumerateFiles(inputDir, "*.*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            var rel = Path.GetRelativePath(inputDir, file);
            if (ext is ".gltf" or ".glb")
            {
                var dst = Path.Combine(outputDir, Path.ChangeExtension(rel, ".sxms"));
                var dstDir = Path.GetDirectoryName(dst) ?? outputDir;
                Directory.CreateDirectory(dstDir);
                var result = GltfCooker.CookWithTextures(file, quantizePositions);
                foreach (var tex in result.Textures)
                {
                    var dstTex = Path.Combine(dstDir, tex.OutputFileName);
                    if (!File.Exists(dstTex))
                        TextureCooker.Cook(tex.EncodedBytes, tex.Srgb).Save(dstTex);
                }
                result.Mesh.Save(dst);
                log?.Invoke($"Mesh: {rel} -> {dst} ({result.Mesh.Meshlets.Length} meshlets)");
            }
            else if (ext is ".png" or ".jpg" or ".jpeg")
            {
                var dst = Path.Combine(outputDir, Path.ChangeExtension(rel, ".ktx2"));
                var srgb = !rel.Contains("normal", StringComparison.OrdinalIgnoreCase) &&
                           !rel.Contains("rough", StringComparison.OrdinalIgnoreCase) &&
                           !rel.Contains("metal", StringComparison.OrdinalIgnoreCase);
                var cooked = TextureCooker.Cook(file, srgb);
                cooked.Save(dst);
                log?.Invoke($"Texture: {rel} -> {dst} ({cooked.MipLevels.Length} mips)");
            }
        }
    }
}
