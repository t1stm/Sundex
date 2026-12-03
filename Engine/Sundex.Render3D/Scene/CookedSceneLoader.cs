using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>Loads a folder that <c>Sundex.Cook cook scene</c> wrote: every <c>.sxms</c> mesh and the KTX2 textures its materials name.</summary>
public static class CookedSceneLoader
{
    public static Scene3DData Load(IGraphicsDevice device, string directory)
    {
        var pool = new MeshPool();
        var opaque = new GpuScene();
        var transparent = new GpuScene(64);
        var materials = new MaterialTable();
        var textures = new List<GPUTexture>();
        var loaded = new Dictionary<(string Path, bool Srgb), GPUTexture?>();

        foreach (var file in Directory.EnumerateFiles(directory, "*.sxms", SearchOption.AllDirectories).Order())
        {
            var mesh = CookedMesh.Load(file);
            var folder = Path.GetDirectoryName(file)!;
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
                    BaseColorTex = Texture(cooked.BaseColorTexture, srgb: true),
                    NormalTex = Texture(cooked.NormalTexture, srgb: false),
                    MrTex = Texture(cooked.MetallicRoughnessTexture, srgb: false),
                    EmissiveTex = Texture(cooked.EmissiveTexture, srgb: true)
                };
            }

            var materialBase = (uint)materials.Count;
            foreach (var record in records) materials.Add(record);
            foreach (var (handle, material) in pool.AddSubmeshes(mesh))
            {
                var index = Math.Clamp(material, 0, Math.Max(0, records.Length - 1));
                var target = records.Length > 0 && records[index].AlphaMode == MaterialAlphaMode.Blend ? transparent : opaque;
                // The cook bakes node transforms into the vertices.
                target.AddInstance(Matrix4.Identity, handle, materialBase + (uint)index);
            }

            continue;

            uint Texture(string? uri, bool srgb)
            {
                if (string.IsNullOrEmpty(uri)) return 0;
                var path = Path.Combine(folder, Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2"));
                if (loaded.TryGetValue((path, srgb), out var texture)) return MaterialRecord.Texture(texture);

                texture = File.Exists(path) ? Ktx2Image.Load(path).CreateTexture(format: srgb ? TextureFormat.Rgba8Srgb : TextureFormat.Rgba8Unorm) : null;
                if (texture is not null)
                {
                    device.RegisterBindless(texture);
                    textures.Add(texture);
                }
                loaded[(path, srgb)] = texture;
                return MaterialRecord.Texture(texture);
            }
        }

        return new Scene3DData
        {
            MeshPool = pool,
            OpaqueScene = opaque,
            TransparentScene = transparent,
            Materials = materials,
            Lights = new LightTable(),
            Textures = textures
        };
    }
}
