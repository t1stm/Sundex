using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>One submesh uploaded to <see cref="MeshPool" /> and its material/blend routing.</summary>
/// <param name="MaterialCount">How many materials from <paramref name="MaterialIndex" /> on it has, when several submeshes were joined.</param>
public readonly record struct LoadedSubmesh(MeshHandle Handle, uint MaterialIndex, bool Transparent, int MaterialCount = 1);

/// <summary>A single cooked <c>.snx.mesh</c> asset registered into a <see cref="Scene3DData" /> with its local AABB.</summary>
public sealed record LoadedMeshAsset(
    IReadOnlyList<LoadedSubmesh> Submeshes,
    Vector3 BoundsMin,
    Vector3 BoundsMax);

/// <summary>Loads cooked <c>.snx.mesh</c> meshes and their KTX2 textures into a new or running <see cref="Scene3DData" />.</summary>
public static class CookedSceneLoader
{
    public static Scene3DData Load(IGraphicsDevice device, string directory)
    {
        var scene = new Scene3DData
        {
            MeshPool = new MeshPool(),
            OpaqueScene = new GpuScene(),
            TransparentScene = new GpuScene(64),
            Materials = new MaterialTable(),
            Lights = new LightTable(),
            Textures = []
        };
        var loadedTextures = new Dictionary<(string Path, bool Srgb), GPUTexture?>();

        foreach (var file in EnumerateCookedMeshes(directory))
        {
            var asset = LoadMeshAsset(device, scene, file, loadedTextures);
            // The cook bakes node transforms into the vertices.
            PlaceMeshAsset(scene, asset, Matrix4.Identity);
        }

        return scene;
    }

    /// <summary>Every cooked mesh under <paramref name="directory" />, <c>.snx.mesh</c> and legacy <c>.snx.mesh</c>, in path order.</summary>
    public static IEnumerable<string> EnumerateCookedMeshes(string directory) =>
        Directory.EnumerateFiles(directory, "*" + CookedMesh.FileExtension, SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(directory, "*" + CookedMesh.LegacyFileExtension, SearchOption.AllDirectories))
            .Order();

    /// <summary>
    ///     Loads one <c>.snx.mesh</c> mesh and its KTX2 textures into an existing <see cref="Scene3DData" /> without placing
    ///     any instances. Must be called on the main/render thread because it registers bindless textures.
    /// </summary>
    public static LoadedMeshAsset LoadMeshAsset(
        IGraphicsDevice device,
        Scene3DData scene,
        string meshPath,
        Dictionary<(string Path, bool Srgb), GPUTexture?> textureCache)
    {
        var mesh = CookedMesh.Load(meshPath);
        var folder = Path.GetDirectoryName(Path.GetFullPath(meshPath))!;
        return LoadMeshAsset(device, scene, mesh, uri =>
        {
            var path = Path.Combine(folder, Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2"));
            return (path, File.Exists(path) ? () => File.OpenRead(path) : null);
        }, textureCache);
    }

    /// <summary>
    ///     Loads a pre-read <see cref="CookedMesh" /> and resolves its referenced KTX2 textures through
    ///     <paramref name="findTexture" /> (supporting folders, <c>.snx.lib</c> and <c>.snx.lvl</c> archives). It opens
    ///     a texture only when <paramref name="textureCache" /> doesn't have it.
    /// </summary>
    public static LoadedMeshAsset LoadMeshAsset(
        IGraphicsDevice device,
        Scene3DData scene,
        CookedMesh mesh,
        Func<string, (string CacheKey, Func<Stream>? Open)> findTexture,
        Dictionary<(string Path, bool Srgb), GPUTexture?> textureCache)
    {
        var records = new MaterialRecord[mesh.Materials.Length];
        for (var m = 0; m < records.Length; m++)
        {
            var cooked = mesh.Materials[m];
            records[m] = new MaterialRecord
            {
                BaseColorFactor = cooked.BaseColorFactor,
                EmissiveAndRoughness = new Vector4(cooked.EmissiveFactor, cooked.RoughnessFactor),
                MetallicFactor = cooked.MetallicFactor,
                AlphaCutoff = cooked.AlphaCutoff,
                AlphaMode = (MaterialAlphaMode)cooked.AlphaMode,
                BaseColorTex = LoadTexture(cooked.BaseColorTexture, srgb: true),
                NormalTex = LoadTexture(cooked.NormalTexture, srgb: false),
                MrTex = LoadTexture(cooked.MetallicRoughnessTexture, srgb: false),
                EmissiveTex = LoadTexture(cooked.EmissiveTexture, srgb: true),
                HeightTex = LoadTexture(cooked.HeightTexture, srgb: false),
                HeightDepth = cooked.HeightDepth
            };
        }

        var materialBase = (uint)scene.Materials.Count;
        foreach (var record in records)
            scene.Materials.Add(record);

        if (scene.MergeSubmeshes) mesh = mesh.MergeSubmeshes();
        var merged = mesh.MaterialSlots.Length > 0;
        var submeshes = new List<LoadedSubmesh>();
        var (lod0, extraLods) = scene.MeshPool.AddSubmeshesWithLods(mesh);
        for (var s = 0; s < lod0.Length; s++)
        {
            var (handle, material) = lod0[s];
            var index = Math.Clamp(material, 0, Math.Max(0, records.Length - 1));
            var transparent = records.Length > 0 && records[index].AlphaMode == MaterialAlphaMode.Blend;
            submeshes.Add(new LoadedSubmesh(handle, materialBase + (uint)index, transparent,
                merged && !transparent ? records.Length - index : 1));

            if (!merged && index < records.Length && records[index].HeightTex != 0 && mesh.Materials[index] is { AlphaMode: CookedAlphaMode.Opaque } cooked)
                scene.Reliefs.Add(handle, mesh, s, records[index].HeightTex, cooked.HeightDepth);

            if (transparent || extraLods.Length == 0) continue;
            var prev = handle;
            var prevThreshold = float.MaxValue;
            for (var l = 0; l < extraLods.Length; l++)
            {
                var (lodHandles, screenError) = extraLods[l];
                if (s >= lodHandles.Length) break;
                var next = lodHandles[s];
                var threshold = MeshLods.ScreenSize(screenError, l, prevThreshold);
                scene.Lods.Link(prev, next, threshold);
                prev = next;
                prevThreshold = threshold;
            }
        }

        return new LoadedMeshAsset(submeshes, mesh.BoundsMin, mesh.BoundsMax);

        uint LoadTexture(string? uri, bool srgb)
        {
            if (string.IsNullOrEmpty(uri)) return 0;
            var (key, open) = findTexture(uri);
            if (textureCache.TryGetValue((key, srgb), out var texture)) return MaterialRecord.Texture(texture);
            if (open is not null)
            {
                using var stream = open();
                var ktx = Ktx2Image.Read(stream);
                texture = ktx.CreateTexture(format: ktx.ResolveColorSpace(srgb));
            }

            if (texture is not null)
            {
                device.RegisterBindless(texture);
                scene.Textures.Add(texture);
            }
            textureCache[(key, srgb)] = texture;
            return MaterialRecord.Texture(texture);
        }
    }

    /// <summary>Places all submeshes of <paramref name="asset" /> at <paramref name="transform" /> in <paramref name="scene" />.</summary>
    public static List<(bool Transparent, int InstanceIndex)> PlaceMeshAsset(
        Scene3DData scene,
        LoadedMeshAsset asset,
        in Matrix4 transform,
        bool castShadows = true)
    {
        var handles = new List<(bool Transparent, int InstanceIndex)>(asset.Submeshes.Count);
        foreach (var sub in asset.Submeshes)
        {
            var target = sub.Transparent ? scene.TransparentScene : scene.OpaqueScene;
            var handle = sub.Handle;
            var idx = target.AddInstance(in transform, in handle, sub.MaterialIndex, castShadows: castShadows);
            handles.Add((sub.Transparent, idx));
        }
        return handles;
    }
}
