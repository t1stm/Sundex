using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>One submesh uploaded to <see cref="MeshPool" /> and its material/blend routing.</summary>
public readonly record struct LoadedSubmesh(MeshHandle Handle, uint MaterialIndex, bool Transparent);

/// <summary>A single cooked <c>.sxms</c> asset registered into a <see cref="Scene3DData" /> with its local AABB.</summary>
public sealed record LoadedMeshAsset(
    IReadOnlyList<LoadedSubmesh> Submeshes,
    Vector3 BoundsMin,
    Vector3 BoundsMax);

/// <summary>Loads cooked <c>.sxms</c> meshes and their KTX2 textures into a new or running <see cref="Scene3DData" />.</summary>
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

        foreach (var file in Directory.EnumerateFiles(directory, "*.sxms", SearchOption.AllDirectories).Order())
        {
            var asset = LoadMeshAsset(device, scene, file, loadedTextures);
            // The cook bakes node transforms into the vertices.
            PlaceMeshAsset(scene, asset, Matrix4.Identity);
        }

        return scene;
    }

    /// <summary>
    ///     Loads one <c>.sxms</c> mesh and its KTX2 textures into an existing <see cref="Scene3DData" /> without placing
    ///     any instances. Must be called on the main/render thread because it registers bindless textures.
    /// </summary>
    public static LoadedMeshAsset LoadMeshAsset(
        IGraphicsDevice device,
        Scene3DData scene,
        string sxmsPath,
        Dictionary<(string Path, bool Srgb), GPUTexture?> textureCache)
    {
        var mesh = CookedMesh.Load(sxmsPath);
        var folder = Path.GetDirectoryName(Path.GetFullPath(sxmsPath))!;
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
                EmissiveTex = LoadTexture(cooked.EmissiveTexture, srgb: true)
            };
        }

        var materialBase = (uint)scene.Materials.Count;
        foreach (var record in records)
            scene.Materials.Add(record);

        var submeshes = new List<LoadedSubmesh>();
        foreach (var (handle, material) in scene.MeshPool.AddSubmeshes(mesh))
        {
            var index = Math.Clamp(material, 0, Math.Max(0, records.Length - 1));
            var transparent = records.Length > 0 && records[index].AlphaMode == MaterialAlphaMode.Blend;
            submeshes.Add(new LoadedSubmesh(handle, materialBase + (uint)index, transparent));
        }

        return new LoadedMeshAsset(submeshes, mesh.BoundsMin, mesh.BoundsMax);

        uint LoadTexture(string? uri, bool srgb)
        {
            if (string.IsNullOrEmpty(uri)) return 0;
            var path = Path.Combine(folder, Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2"));
            if (textureCache.TryGetValue((path, srgb), out var texture))
                return MaterialRecord.Texture(texture);

            texture = File.Exists(path)
                ? Ktx2Image.Load(path).CreateTexture(format: srgb ? TextureFormat.Rgba8Srgb : TextureFormat.Rgba8Unorm)
                : null;
            if (texture is not null)
            {
                device.RegisterBindless(texture);
                scene.Textures.Add(texture);
            }
            textureCache[(path, srgb)] = texture;
            return MaterialRecord.Texture(texture);
        }
    }

    /// <summary>Places all submeshes of <paramref name="asset" /> at <paramref name="transform" /> in <paramref name="scene" />.</summary>
    public static List<(bool Transparent, int InstanceIndex)> PlaceMeshAsset(
        Scene3DData scene,
        LoadedMeshAsset asset,
        in Matrix4 transform)
    {
        var handles = new List<(bool Transparent, int InstanceIndex)>(asset.Submeshes.Count);
        foreach (var sub in asset.Submeshes)
        {
            var target = sub.Transparent ? scene.TransparentScene : scene.OpaqueScene;
            var handle = sub.Handle;
            var idx = target.AddInstance(in transform, in handle, sub.MaterialIndex);
            handles.Add((sub.Transparent, idx));
        }
        return handles;
    }
}
