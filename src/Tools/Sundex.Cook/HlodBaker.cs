using System.Text.Json;
using System.Text.Json.Nodes;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Cook;

/// <summary>Configuration for <see cref="HlodBaker.BakeLevel" />.</summary>
public sealed record HlodBakeOptions
{
    public float CellSize { get; init; } = 128f;
    public int MaxTrianglesPerCell { get; init; } = 2500;
    public int AtlasSize { get; init; } = 512;
    public bool CompressAtlasBc7 { get; init; } = true;
}

/// <summary>Summary returned after baking per-cell HLOD proxy meshes and atlases.</summary>
public sealed record HlodBakeSummary(
    int CellsBaked,
    int TotalSourceTriangles,
    int TotalHlodTriangles,
    int AtlasFilesWritten);

/// <summary>
///     Offline HLOD baker: groups static <c>LevelObject</c>s per 128×128 m cell, merges their lowest LOD meshes
///     in cell-local space, runs QEM simplification (<see cref="MeshOptimizer.SimplifySubmesh" />) to a strict
///     triangle budget (default 2,500 tris/cell), bakes a single 512×512 BC7 atlas texture, writes
///     <c>Assets/HLOD/cell_&lt;cx&gt;_&lt;cz&gt;.snx.mesh</c> + <c>.ktx2</c>, and updates each cell's <c>hlodMesh</c> link.
/// </summary>
public static class HlodBaker
{
    private static readonly JsonSerializerOptions JsonWriteOptions = new() { WriteIndented = true };

    public static HlodBakeSummary BakeLevel(
        string levelDir,
        HlodBakeOptions? options = null,
        Action<string>? log = null)
    {
        options ??= new HlodBakeOptions();
        var fullDir = Path.GetFullPath(levelDir);
        var manifestPath = Path.Combine(fullDir, "level.snx.json");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"Missing level manifest: {manifestPath}");

        var cellSize = options.CellSize;
        var manifestNode = JsonNode.Parse(File.ReadAllText(manifestPath)) as JsonObject;
        if (manifestNode?["worldPartition"] is JsonObject wp && wp["cellSize"] is JsonValue csVal && csVal.TryGetValue<float>(out var cs) && cs >= 16f)
            cellSize = cs;

        var meshCache = new Dictionary<string, CookedMesh?>(StringComparer.OrdinalIgnoreCase);
        CookedMesh? LoadMesh(string relPath)
        {
            if (string.IsNullOrWhiteSpace(relPath)) return null;
            if (meshCache.TryGetValue(relPath, out var cached)) return cached;
            var full = Path.Combine(fullDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            CookedMesh? loaded = null;
            if (File.Exists(full))
            {
                using var fs = File.OpenRead(full);
                loaded = CookedMesh.Read(fs);
            }
            meshCache[relPath] = loaded;
            return loaded;
        }

        // Discover cells from Cells/*.snx.cell; if none exist, group static objects from level.snx.json by cell.
        var cellsDir = Path.Combine(fullDir, "Cells");
        var cellEntries = new List<(Vector2i Coord, string? CellFilePath, JsonObject? CellJson, List<StaticInstance> Instances)>();

        if (Directory.Exists(cellsDir))
        {
            foreach (var cellFile in Directory.EnumerateFiles(cellsDir, "*.snx.cell", SearchOption.TopDirectoryOnly))
            {
                var node = JsonNode.Parse(File.ReadAllText(cellFile)) as JsonObject;
                if (node is null) continue;
                var coord = ReadCoord(node["coord"] as JsonArray);
                var instances = ExtractStaticInstances(node["objects"] as JsonArray);
                if (instances.Count > 0)
                    cellEntries.Add((coord, cellFile, node, instances));
            }
        }
        else if (manifestNode?["objects"] is JsonArray inlineObjs)
        {
            var grouped = new Dictionary<Vector2i, List<StaticInstance>>();
            foreach (var inst in ExtractStaticInstances(inlineObjs))
            {
                var coord = new Vector2i(
                    (int)MathF.Floor(inst.Position.X / cellSize),
                    (int)MathF.Floor(inst.Position.Z / cellSize));
                if (!grouped.TryGetValue(coord, out var list))
                {
                    list = [];
                    grouped[coord] = list;
                }
                list.Add(inst);
            }
            foreach (var (coord, list) in grouped)
                cellEntries.Add((coord, null, null, list));
        }

        var hlodDir = Path.Combine(fullDir, "Assets", "HLOD");
        Directory.CreateDirectory(hlodDir);

        var cellsBaked = 0;
        var totalSrcTris = 0;
        var totalHlodTris = 0;
        var atlasesWritten = 0;

        foreach (var (coord, cellFilePath, cellJson, instances) in cellEntries)
        {
            var cellCenter = new Vector3((coord.X + 0.5f) * cellSize, 0f, (coord.Y + 0.5f) * cellSize);
            var (hlodMesh, atlasKtx, srcTris) = BakeCellMesh(instances, cellCenter, LoadMesh, options);
            if (hlodMesh is null) continue;

            var stem = $"cell_{coord.X}_{coord.Y}";
            var meshRel = $"Assets/HLOD/{stem}.snx.mesh";
            var atlasName = $"{stem}.ktx2";
            var atlasPath = Path.Combine(hlodDir, atlasName);
            var meshPath = Path.Combine(hlodDir, $"{stem}.snx.mesh");

            if (atlasKtx is not null)
            {
                atlasKtx.Save(atlasPath);
                atlasesWritten++;
            }

            hlodMesh.Materials =
            [
                new CookedMaterial
                {
                    Name = $"hlod_{stem}",
                    BaseColorFactor = Vector4.One,
                    RoughnessFactor = 0.85f,
                    MetallicFactor = 0.0f,
                    BaseColorTexture = atlasKtx is not null ? atlasName : null,
                    AlphaMode = CookedAlphaMode.Mask,
                    AlphaCutoff = 0.5f
                }
            ];
            hlodMesh.Save(meshPath);

            if (cellFilePath is not null && cellJson is not null)
            {
                cellJson["hlodMesh"] = meshRel;
                File.WriteAllText(cellFilePath, cellJson.ToJsonString(JsonWriteOptions));
            }

            var hlodTris = hlodMesh.Indices.Length / 3;
            cellsBaked++;
            totalSrcTris += srcTris;
            totalHlodTris += hlodTris;
            log?.Invoke($"HLOD {stem}: {instances.Count} objects, {srcTris} -> {hlodTris} tris ({meshRel})");
        }

        return new HlodBakeSummary(cellsBaked, totalSrcTris, totalHlodTris, atlasesWritten);
    }

    private static (CookedMesh? Mesh, Ktx2Image? Atlas, int SourceTris) BakeCellMesh(
        List<StaticInstance> instances,
        Vector3 cellCenter,
        Func<string, CookedMesh?> loadMesh,
        HlodBakeOptions options)
    {
        // Collect unique material colors for the cell atlas so each submesh maps to a clean atlas tile.
        var materialSwatches = new List<Vector4>();
        var mergedPositions = new List<Vector3>();
        var mergedNormals = new List<Vector3>();
        var mergedUvs = new List<Vector2>();
        var mergedIndices = new List<uint>();
        var vertSwatchIndex = new List<int>();

        foreach (var inst in instances)
        {
            var mesh = loadMesh(inst.Mesh);
            if (mesh is null || mesh.VertexCount == 0 || mesh.Indices.Length < 3) continue;

            // Select the lowest available LOD in the cooked mesh.
            var subStart = 0;
            var subCount = mesh.Submeshes.Length;
            if (mesh.Lods.Length > 0)
            {
                var lowest = mesh.Lods[^1];
                subStart = (int)lowest.SubmeshOffset;
                subCount = (int)lowest.SubmeshCount;
            }

            var worldMat = inst.BuildWorldMatrix();
            var localMat = worldMat * Matrix4.CreateTranslation(-cellCenter);
            var normalMat = new Matrix3(localMat);
            try { normalMat.Invert(); normalMat.Transpose(); }
            catch { normalMat = Matrix3.Identity; }

            if (subCount == 0)
            {
                var swatchIdx = AddSwatch(materialSwatches, mesh.Materials.Length > 0 ? mesh.Materials[0].BaseColorFactor : Vector4.One);
                AppendIndexRange(mesh, 0, (uint)mesh.Indices.Length, swatchIdx, in localMat, in normalMat,
                    mergedPositions, mergedNormals, mergedUvs, mergedIndices, vertSwatchIndex);
            }
            else
            {
                for (var s = 0; s < subCount; s++)
                {
                    var sub = mesh.Submeshes[subStart + s];
                    var matColor = sub.MaterialIndex >= 0 && sub.MaterialIndex < mesh.Materials.Length
                        ? mesh.Materials[sub.MaterialIndex].BaseColorFactor
                        : Vector4.One;
                    var swatchIdx = AddSwatch(materialSwatches, matColor);
                    AppendIndexRange(mesh, sub.IndexOffset, sub.IndexCount, swatchIdx, in localMat, in normalMat,
                        mergedPositions, mergedNormals, mergedUvs, mergedIndices, vertSwatchIndex);
                }
            }
        }

        var sourceTris = mergedIndices.Count / 3;
        if (sourceTris == 0) return (null, null, 0);

        // Bake 512x512 BC7 atlas packing every material swatch into an MxM grid, and remap vertex UVs into each tile.
        var atlasSize = Math.Max(16, options.AtlasSize);
        var grid = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(Math.Max(1, materialSwatches.Count))));
        var atlasRgba = new byte[atlasSize * atlasSize * 4];
        for (var y = 0; y < atlasSize; y++)
        {
            var gy = Math.Min(grid - 1, y * grid / atlasSize);
            for (var x = 0; x < atlasSize; x++)
            {
                var gx = Math.Min(grid - 1, x * grid / atlasSize);
                var idx = Math.Min(materialSwatches.Count - 1, gy * grid + gx);
                var col = materialSwatches[idx];
                var px = (y * atlasSize + x) * 4;
                atlasRgba[px + 0] = LinearToSrgbByte(col.X);
                atlasRgba[px + 1] = LinearToSrgbByte(col.Y);
                atlasRgba[px + 2] = LinearToSrgbByte(col.Z);
                atlasRgba[px + 3] = 255;
            }
        }

        // Remap every vertex UV into the interior of its atlas tile (with half-texel inset to prevent bleed).
        var cellUvScale = 1f / grid;
        var pad = 1.5f / atlasSize;
        for (var i = 0; i < mergedUvs.Count; i++)
        {
            var sw = vertSwatchIndex[i];
            var gx = sw % grid;
            var gy = sw / grid;
            var localUv = new Vector2(
                Math.Clamp(mergedUvs[i].X - MathF.Floor(mergedUvs[i].X), 0f, 1f),
                Math.Clamp(mergedUvs[i].Y - MathF.Floor(mergedUvs[i].Y), 0f, 1f));
            var u0 = gx * cellUvScale + pad;
            var v0 = gy * cellUvScale + pad;
            var span = MathF.Max(cellUvScale - 2f * pad, 1e-4f);
            mergedUvs[i] = new Vector2(u0 + localUv.X * span, v0 + localUv.Y * span);
        }

        var posArr = mergedPositions.ToArray();
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (var i = 0; i < posArr.Length; i++)
        {
            min = Vector3.ComponentMin(min, posArr[i]);
            max = Vector3.ComponentMax(max, posArr[i]);
        }

        // QEM simplify merged cell geometry to strict triangle budget (default 2,500 tris/cell).
        var rawIdx = mergedIndices.ToArray();
        var targetTris = Math.Max(12, options.MaxTrianglesPerCell);
        var simplifiedIdx = sourceTris > targetTris
            ? MeshOptimizer.SimplifySubmesh(posArr, rawIdx, min, max, targetTris)
            : rawIdx;
        if (simplifiedIdx.Length < 3) simplifiedIdx = rawIdx;

        // Compact referenced vertices only so HLOD buffers stay tiny.
        var remap = new int[posArr.Length];
        Array.Fill(remap, -1);
        var compPos = new List<Vector3>();
        var compNorm = new List<CookedOctahedral16x2>();
        var compTan = new List<CookedOctahedral16x2>();
        var compSign = new List<sbyte>();
        var compUv = new List<CookedHalf2>();
        var compIdx = new uint[simplifiedIdx.Length];

        for (var i = 0; i < simplifiedIdx.Length; i++)
        {
            var oldV = (int)simplifiedIdx[i];
            var newV = remap[oldV];
            if (newV < 0)
            {
                newV = compPos.Count;
                remap[oldV] = newV;
                compPos.Add(posArr[oldV]);
                var n = mergedNormals[oldV];
                compNorm.Add(CookedMesh.EncodeOctahedral(n));
                var t = MathF.Abs(n.Y) < 0.99f ? Vector3.Normalize(Vector3.Cross(Vector3.UnitY, n)) : Vector3.UnitX;
                compTan.Add(CookedMesh.EncodeOctahedral(t));
                compSign.Add(1);
                var uv = mergedUvs[oldV];
                compUv.Add(new CookedHalf2 { U = (Half)uv.X, V = (Half)uv.Y });
            }
            compIdx[i] = (uint)newV;
        }

        var optIdx = MeshOptimizer.OptimizeVertexCache(compIdx, compPos.Count);
        var center = (min + max) * 0.5f;
        var radius = (max - center).Length;

        var cooked = new CookedMesh
        {
            PositionMode = MeshPositionMode.Float3,
            BoundsMin = min,
            BoundsMax = max,
            BoundsCenter = center,
            BoundsRadius = radius,
            FloatPositions = compPos.ToArray(),
            Normals = compNorm.ToArray(),
            Tangents = compTan.ToArray(),
            TangentSigns = compSign.ToArray(),
            UVs = compUv.ToArray(),
            Indices = optIdx,
            Submeshes =
            [
                new SubmeshDescriptor
                {
                    IndexOffset = 0,
                    IndexCount = (uint)optIdx.Length,
                    MaterialIndex = 0,
                    BoundsMin = min,
                    BoundsMax = max
                }
            ],
            Lods =
            [
                new LodDescriptor { SubmeshOffset = 0, SubmeshCount = 1, ScreenError = 0f }
            ]
        };
        cooked.BuildMeshlets();

        var atlasKtx = TextureCooker.CookRgba8(
            atlasRgba,
            atlasSize,
            atlasSize,
            srgb: true,
            isNormalMap: false,
            compression: options.CompressAtlasBc7 ? TextureCompression.Auto : TextureCompression.None);

        return (cooked, atlasKtx, sourceTris);
    }

    private static void AppendIndexRange(
        CookedMesh mesh,
        uint indexOffset,
        uint indexCount,
        int swatchIdx,
        in Matrix4 localMat,
        in Matrix3 normalMat,
        List<Vector3> outPos,
        List<Vector3> outNorm,
        List<Vector2> outUv,
        List<uint> outIdx,
        List<int> outSwatch)
    {
        var localRemap = new Dictionary<uint, uint>();
        var end = Math.Min((uint)mesh.Indices.Length, indexOffset + indexCount);
        for (var i = indexOffset; i + 2 < end; i += 3)
        {
            for (var k = 0; k < 3; k++)
            {
                var srcV = mesh.Indices[i + k];
                if (!localRemap.TryGetValue(srcV, out var dstV))
                {
                    dstV = (uint)outPos.Count;
                    localRemap[srcV] = dstV;
                    var p = Vector3.TransformPosition(mesh.DequantizePosition((int)srcV), localMat);
                    var rawN = (int)srcV < mesh.Normals.Length ? DecodeOctahedral(mesh.Normals[srcV]) : Vector3.UnitY;
                    var n = Vector3.TransformRow(rawN, normalMat);
                    n = n.LengthSquared > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitY;
                    var uv = (int)srcV < mesh.UVs.Length
                        ? new Vector2((float)mesh.UVs[srcV].U, (float)mesh.UVs[srcV].V)
                        : Vector2.Zero;

                    outPos.Add(p);
                    outNorm.Add(n);
                    outUv.Add(uv);
                    outSwatch.Add(swatchIdx);
                }
                outIdx.Add(dstV);
            }
        }
    }

    private static int AddSwatch(List<Vector4> swatches, Vector4 color)
    {
        for (var i = 0; i < swatches.Count; i++)
            if ((swatches[i] - color).LengthSquared < 1e-4f)
                return i;
        swatches.Add(color);
        return swatches.Count - 1;
    }

    private static Vector3 DecodeOctahedral(CookedOctahedral16x2 oct)
    {
        var ex = Math.Clamp(oct.X / 32767f, -1f, 1f);
        var ey = Math.Clamp(oct.Y / 32767f, -1f, 1f);
        var z = 1f - MathF.Abs(ex) - MathF.Abs(ey);
        if (z < 0f)
        {
            var nx = (1f - MathF.Abs(ey)) * (ex >= 0f ? 1f : -1f);
            var ny = (1f - MathF.Abs(ex)) * (ey >= 0f ? 1f : -1f);
            ex = nx;
            ey = ny;
        }
        var v = new Vector3(ex, ey, z);
        return v.LengthSquared > 1e-8f ? Vector3.Normalize(v) : Vector3.UnitY;
    }

    private static byte LinearToSrgbByte(float lin)
    {
        var c = Math.Clamp(lin, 0f, 1f);
        var srgb = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(srgb * 255f), 0, 255);
    }

    private static Vector2i ReadCoord(JsonArray? arr) =>
        arr is { Count: >= 2 }
            ? new Vector2i(arr[0]?.GetValue<int>() ?? 0, arr[1]?.GetValue<int>() ?? 0)
            : Vector2i.Zero;

    private static List<StaticInstance> ExtractStaticInstances(JsonArray? arr)
    {
        var list = new List<StaticInstance>();
        if (arr is null) return list;
        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            var isStatic = obj["static"] is JsonValue sv ? sv.GetValue<bool>() : true;
            if (!isStatic) continue;
            var mesh = obj["mesh"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(mesh)) continue;
            list.Add(new StaticInstance(
                mesh,
                ReadVec3(obj["position"] as JsonArray, Vector3.Zero),
                ReadVec3(obj["rotation"] as JsonArray, Vector3.Zero),
                ReadVec3(obj["scale"] as JsonArray, Vector3.One)));
        }
        return list;
    }

    private static Vector3 ReadVec3(JsonArray? arr, Vector3 fallback) =>
        arr is { Count: >= 3 }
            ? new Vector3(
                arr[0]?.GetValue<float>() ?? fallback.X,
                arr[1]?.GetValue<float>() ?? fallback.Y,
                arr[2]?.GetValue<float>() ?? fallback.Z)
            : fallback;

    private readonly record struct StaticInstance(string Mesh, Vector3 Position, Vector3 Rotation, Vector3 Scale)
    {
        public Matrix4 BuildWorldMatrix() =>
            Matrix4.CreateScale(Scale)
            * Matrix4.CreateRotationX(MathHelper.DegreesToRadians(Rotation.X))
            * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(Rotation.Y))
            * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(Rotation.Z))
            * Matrix4.CreateTranslation(Position);
    }
}
