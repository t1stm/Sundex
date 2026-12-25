using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Render3D.Landscape.Levels;

public enum ValidationSeverity : byte
{
    Warning,
    Error
}

public sealed record ValidationIssue(ValidationSeverity Severity, string Category, string Message);

/// <summary>Result of running <see cref="LevelValidator.Validate" /> on a level before shipping or export.</summary>
public sealed class LevelValidationReport
{
    public List<ValidationIssue> Issues { get; } = [];
    public List<string> OrphanedAssets { get; } = [];
    public long EstimatedTextureVramBytes { get; set; }

    public int ErrorCount => Issues.Count(i => i.Severity == ValidationSeverity.Error);
    public int WarningCount => Issues.Count(i => i.Severity == ValidationSeverity.Warning);
    public bool HasErrors => ErrorCount > 0;
}

/// <summary>
///     Preflight validator checking missing assets, unresolved imports, broken prefabs, invalid paths/transforms,
///     spawn placement, orphaned <c>Assets/</c> files, chunk count pressure, VRAM estimate, and unbaked maps.
/// </summary>
public static class LevelValidator
{
    private const long HighVramWarningBytes = 256L * 1024 * 1024;

    public static LevelValidationReport Validate(
        Level level,
        string? assetsRoot,
        IReadOnlyList<string>? assetSearchPaths = null,
        LevelRuntime? runtime = null)
    {
        var report = new LevelValidationReport();
        var root = assetsRoot ?? level.FolderPath;

        // 1. Validate imports
        LevelAssetResolver? resolver = null;
        try
        {
            LevelAssetResolver.Validate(level.Imports);
            if (!string.IsNullOrWhiteSpace(root))
            {
                SnxArchive? archive = level.ArchivePath is { } ap && File.Exists(ap) ? SnxArchive.Open(ap) : null;
                resolver = new LevelAssetResolver(root, level.Imports, assetSearchPaths, archive, ownsLevelArchive: archive is not null);
                for (var i = 0; i < level.Imports.Count; i++)
                {
                    if (!resolver.ImportExists(i))
                        report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Imports",
                            $"Unresolved library import '{level.Imports[i].Path}'."));
                }
            }
        }
        catch (InvalidDataException ex)
        {
            report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Imports", ex.Message));
        }

        try
        {
            var referencedLocalFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var checkedMeshes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var checkedTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CheckAssetRef(string assetPath, string context)
            {
                try
                {
                    LevelAssetResolver.ValidateReference(assetPath, level.Imports);
                }
                catch (InvalidDataException ex)
                {
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Path", $"{context}: {ex.Message}"));
                    return;
                }

                if (!assetPath.StartsWith('$'))
                    referencedLocalFiles.Add(assetPath.Replace('\\', '/'));

                if (resolver is not null && !resolver.Exists(assetPath))
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Asset",
                        $"{context} references missing file '{assetPath}'."));
            }

            void InspectTexture(string texPath, string context)
            {
                CheckAssetRef(texPath, context);
                if (resolver is null || !checkedTextures.Add(texPath) || !resolver.Exists(texPath)) return;
                try
                {
                    if (texPath.EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase))
                    {
                        using var s = resolver.OpenRead(texPath);
                        var ktx = Ktx2Image.Read(s);
                        foreach (var mip in ktx.MipLevels) report.EstimatedTextureVramBytes += mip.Length;
                    }
                    else
                    {
                        using var s = resolver.OpenRead(texPath);
                        report.EstimatedTextureVramBytes += s.Length * 4;
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
                {
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Texture",
                        $"Corrupt texture '{texPath}': {ex.Message}"));
                }
            }

            void InspectMesh(string meshPath, string context)
            {
                CheckAssetRef(meshPath, context);
                if (resolver is null || !checkedMeshes.Add(meshPath) || !resolver.Exists(meshPath)) return;
                try
                {
                    CookedMesh mesh;
                    using (var s = resolver.OpenRead(meshPath)) mesh = CookedMesh.Read(s);
                    foreach (var mat in mesh.Materials)
                    {
                        foreach (var uri in mat.Textures)
                        {
                            if (string.IsNullOrEmpty(uri)) continue;
                            var ktxUri = Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2");
                            var sibling = resolver.ResolveRelativeTo(meshPath, ktxUri);
                            InspectTexture(sibling, $"Mesh '{meshPath}'");
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Mesh",
                        $"Corrupt mesh '{meshPath}': {ex.Message}"));
                }
            }

            // 2. Materials
            foreach (var mat in level.Materials.CustomMaterials)
            {
                if (mat.AlbedoTexture.Length > 0) InspectTexture(mat.AlbedoTexture, $"Material '{mat.Name}' albedo");
                if (mat.NormalTexture.Length > 0) InspectTexture(mat.NormalTexture, $"Material '{mat.Name}' normal");
                if (mat.OrmTexture.Length > 0) InspectTexture(mat.OrmTexture, $"Material '{mat.Name}' ORM");
                if (mat.HeightTexture.Length > 0) InspectTexture(mat.HeightTexture, $"Material '{mat.Name}' height");
            }

            // 3. Objects
            foreach (var obj in level.Objects)
            {
                if (!IsFinite(obj.Position) || !IsFinite(obj.Rotation) || !IsFinite(obj.Scale)
                    || obj.Scale.X <= 0f || obj.Scale.Y <= 0f || obj.Scale.Z <= 0f)
                {
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Transform",
                        $"Object '{obj.Name}' has non-finite or non-positive transform."));
                }
                if (!string.IsNullOrWhiteSpace(obj.Mesh))
                    InspectMesh(obj.Mesh, $"Object '{obj.Name}'");
                foreach (var graph in obj.Graphs)
                    if (!level.Graphs.ContainsKey(graph.Graph))
                        report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Graph",
                            $"Object '{obj.Name}' runs missing graph '{graph.Graph}'."));
            }

            // 4. Splines
            foreach (var sp in level.Splines)
            {
                if (sp.ScatterMesh.Length > 0) InspectMesh(sp.ScatterMesh, $"Spline '{sp.Name}'");
                foreach (var pt in sp.Points)
                    if (!IsFinite(pt.Position) || !IsFinite(pt.TangentIn) || !IsFinite(pt.TangentOut))
                        report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Transform",
                            $"Spline '{sp.Name}' has non-finite control point."));
            }

            // 5. Lights & Volumes
            foreach (var l in level.Lights)
            {
                if (!IsFinite(l.Position) || !IsFinite(l.Rotation) || !IsFinite(l.Color)
                    || !float.IsFinite(l.Intensity) || l.Intensity < 0f || !float.IsFinite(l.Radius) || l.Radius <= 0f)
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Light",
                        $"Light '{l.Name}' has invalid transform, intensity, or radius."));
            }
            foreach (var v in level.Volumes)
            {
                if (!IsFinite(v.Position) || !IsFinite(v.Rotation) || !IsFinite(v.Extents)
                    || v.Extents.X <= 0f || v.Extents.Y <= 0f || v.Extents.Z <= 0f)
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Volume",
                        $"Volume '{v.Name}' has invalid transform or extents."));
                if (v.Kind == LevelVolumeKind.Audio && v.TryGetString("ambientClip", out var ambClip) && !string.IsNullOrWhiteSpace(ambClip))
                    CheckAssetRef(ambClip, $"Audio volume '{v.Name}' ambientClip");
            }

            foreach (var em in level.AudioEmitters)
            {
                if (!IsFinite(em.Position)
                    || !float.IsFinite(em.Volume) || em.Volume < 0f
                    || !float.IsFinite(em.Pitch) || em.Pitch <= 0f
                    || !float.IsFinite(em.MinDistance) || em.MinDistance <= 0f
                    || !float.IsFinite(em.MaxDistance) || em.MaxDistance < em.MinDistance
                    || !float.IsFinite(em.Rolloff) || em.Rolloff < 0f)
                {
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Audio",
                        $"Audio emitter '{em.Name}' has invalid parameters."));
                }
                if (!string.IsNullOrWhiteSpace(em.Clip))
                    CheckAssetRef(em.Clip, $"Audio emitter '{em.Name}'");
            }

            foreach (var wb in level.WaterBodies)
            {
                if (!float.IsFinite(wb.Elevation)
                    || !float.IsFinite(wb.Center.X) || !float.IsFinite(wb.Center.Y)
                    || !float.IsFinite(wb.Clarity) || wb.Clarity <= 0f
                    || !float.IsFinite(wb.WaveScale) || wb.WaveScale < 0f
                    || !float.IsFinite(wb.FlowSpeed) || wb.FlowSpeed < 0f
                    || !IsFinite(wb.ShallowColor) || !IsFinite(wb.DeepColor))
                {
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Water",
                        $"Water body '{wb.Name}' has invalid parameters."));
                }
                if (wb.Kind == WaterBodyKind.Lake)
                {
                    if (wb.Polygon.Count > 0)
                    {
                        if (wb.Polygon.Count < 3 || wb.Polygon.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y)))
                            report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Water",
                                $"Lake '{wb.Name}' polygon must have at least 3 finite vertices."));
                    }
                    else if (!float.IsFinite(wb.HalfExtents.X) || !float.IsFinite(wb.HalfExtents.Y)
                             || wb.HalfExtents.X <= 0f || wb.HalfExtents.Y <= 0f)
                    {
                        report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Water",
                            $"Lake '{wb.Name}' has non-positive half-extents."));
                    }
                }
                else if (wb.Kind == WaterBodyKind.River)
                {
                    if (wb.SplineId is not { } sid || level.FindSpline(sid) is not { } sp)
                    {
                        report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Water",
                            $"River '{wb.Name}' references missing spline."));
                    }
                    else if (sp.Points.Count < 2)
                    {
                        report.Issues.Add(new ValidationIssue(ValidationSeverity.Warning, "Water",
                            $"River '{wb.Name}' linked spline '{sp.Name}' has fewer than 2 control points."));
                    }
                }
            }

            foreach (var decal in level.Decals)
                foreach (var texture in (ReadOnlySpan<string>)[decal.AlbedoTexture, decal.NormalTexture, decal.OrmTexture])
                    if (!string.IsNullOrWhiteSpace(texture)) CheckAssetRef(texture, $"Decal '{decal.Name}'");
            foreach (var probe in level.Probes)
                if (!string.IsNullOrWhiteSpace(probe.CubemapPath)) CheckAssetRef(probe.CubemapPath, $"Probe '{probe.Name}'");

            // 6. Prefab references (verify prefab file + every mesh referenced inside it)
            var checkedPrefabs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var inst in level.PrefabInstances)
            {
                CheckAssetRef(inst.PrefabPath, $"Prefab instance '{inst.Name}'");
                if (resolver is not null && checkedPrefabs.Add(inst.PrefabPath) && resolver.Exists(inst.PrefabPath))
                {
                    try
                    {
                        using var ps = resolver.OpenRead(inst.PrefabPath);
                        var prefab = LevelPrefab.Read(ps);
                        foreach (var pObj in prefab.Objects)
                        {
                            if (!string.IsNullOrWhiteSpace(pObj.Mesh))
                                InspectMesh(pObj.Mesh, $"Prefab '{inst.PrefabPath}' member '{pObj.Name}'");
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
                    {
                        report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Prefab",
                            $"Prefab '{inst.PrefabPath}' is corrupt: {ex.Message}"));
                    }
                }
                if (!IsFinite(inst.Position) || !IsFinite(inst.Rotation) || !IsFinite(inst.Scale))
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Prefab",
                        $"Prefab instance '{inst.Name}' has non-finite transform."));
            }

            // 7. Spawns (outside void = Error; colliding or out of height range = Warning)
            if (level.Spawns.Count == 0)
                report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Spawn", "Level has no spawn points."));

            foreach (var sp in level.Spawns)
            {
                if (!float.IsFinite(sp.Position.X) || !float.IsFinite(sp.Position.Y) || !float.IsFinite(sp.Yaw) || !float.IsFinite(sp.Pitch))
                {
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Spawn",
                        $"Spawn '{sp.Name}' has non-finite pose."));
                    continue;
                }
                if (level.IsOutsideVoid(sp.Position.X, sp.Position.Y))
                {
                    report.Issues.Add(new ValidationIssue(ValidationSeverity.Error, "Spawn",
                        $"Spawn '{sp.Name}' is outside fixed void bounds."));
                }
                else if (runtime is not null)
                {
                    var val = runtime.ValidateSpawn(sp);
                    if ((val.Issues & (SpawnIssues.IntersectingMesh | SpawnIssues.OutOfHeightRange | SpawnIssues.Underwater)) != 0)
                        report.Issues.Add(new ValidationIssue(ValidationSeverity.Warning, "Spawn",
                            $"Spawn '{sp.Name}': {val.Summary}."));
                }
            }

            // 8. Orphaned files in local Assets/
            if (!string.IsNullOrWhiteSpace(root))
            {
                var assetsDir = Path.Combine(root, LevelFile.AssetsDirName);
                if (Directory.Exists(assetsDir))
                {
                    foreach (var file in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                        var fileName = Path.GetFileName(rel);
                        if (string.Equals(fileName, "manifest.snx.json", StringComparison.OrdinalIgnoreCase)) continue;
                        if (rel.StartsWith('.') || rel.Contains("/.")) continue;
                        if (!referencedLocalFiles.Contains(rel))
                            report.OrphanedAssets.Add(rel);
                    }
                    if (report.OrphanedAssets.Count > 0)
                    {
                        report.Issues.Add(new ValidationIssue(ValidationSeverity.Warning, "Assets",
                            $"{report.OrphanedAssets.Count} orphaned file(s) in Assets/ (can be pruned on export)."));
                    }
                }
            }

            // 9. Chunk budget warning (>75% of MaxChunks)
            if (level.ChunkCount > Level.MaxChunks * 3 / 4)
            {
                report.Issues.Add(new ValidationIssue(ValidationSeverity.Warning, "Terrain",
                    $"High edited chunk count: {level.ChunkCount:N0} / {Level.MaxChunks:N0} (>75%)."));
            }

            // 10. High VRAM texture estimate warning
            if (report.EstimatedTextureVramBytes > HighVramWarningBytes)
            {
                report.Issues.Add(new ValidationIssue(ValidationSeverity.Warning, "Memory",
                    $"Estimated texture VRAM is {report.EstimatedTextureVramBytes / (1024 * 1024)} MB (>256 MB)."));
            }

            // 11. Unbaked Forest-generator map warning
            if (level.Bounds.HasValue && level.Generator == LevelGenerator.Forest)
            {
                report.Issues.Add(new ValidationIssue(ValidationSeverity.Warning, "Terrain",
                    "Fixed level still uses the procedural Forest base; bake to Flat if standalone determinism is required."));
            }
        }
        finally
        {
            resolver?.Dispose();
        }

        return report;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
