using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Cook;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class AssetCookTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class TestCamera(Vector2i viewport) : Camera(Vector3.Zero, viewport);

    private static (string GltfPath, Vector3[] SourcePositions, Vector3[] SourceNormals) WriteSyntheticGridGltf(
        string dir, string name, float scale = 5f)
    {
        const int n = 11; // 11x11 = 121 verts, 10*10*2 = 200 tris (forces multiple meshlets)
        var positions = new Vector3[n * n];
        var normals = new Vector3[n * n];
        var uvs = new Vector2[n * n];
        for (var y = 0; y < n; y++)
        {
            for (var x = 0; x < n; x++)
            {
                var idx = y * n + x;
                positions[idx] = new Vector3(x * scale * 0.1f - 2f, MathF.Sin(x * 0.5f) * 0.3f, y * scale * 0.1f - 1f);
                normals[idx] = Vector3.Normalize(new Vector3(0.2f, 1f, 0.1f));
                uvs[idx] = new Vector2(x / (float)(n - 1), y / (float)(n - 1));
            }
        }

        var indices = new List<ushort>();
        for (var y = 0; y < n - 1; y++)
        {
            for (var x = 0; x < n - 1; x++)
            {
                var i0 = (ushort)(y * n + x);
                var i1 = (ushort)(i0 + 1);
                var i2 = (ushort)(i0 + n);
                var i3 = (ushort)(i2 + 1);
                indices.Add(i0); indices.Add(i2); indices.Add(i1);
                indices.Add(i1); indices.Add(i2); indices.Add(i3);
            }
        }

        var posBytes = MemoryMarshal.AsBytes(positions.AsSpan()).ToArray();
        var normBytes = MemoryMarshal.AsBytes(normals.AsSpan()).ToArray();
        var uvBytes = MemoryMarshal.AsBytes(uvs.AsSpan()).ToArray();
        var idxBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(indices)).ToArray();

        var binPath = Path.Combine(dir, $"{name}.bin");
        using (var fs = File.Create(binPath))
        {
            fs.Write(posBytes);
            fs.Write(normBytes);
            fs.Write(uvBytes);
            fs.Write(idxBytes);
        }

        var posLen = posBytes.Length;
        var normOff = posLen;
        var normLen = normBytes.Length;
        var uvOff = normOff + normLen;
        var uvLen = uvBytes.Length;
        var idxOff = uvOff + uvLen;
        var idxLen = idxBytes.Length;
        var totalLen = idxOff + idxLen;

        var gltfJson = $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "materials": [{
                "name": "TestMat",
                "pbrMetallicRoughness": {
                  "baseColorFactor": [0.8, 0.2, 0.1, 1.0],
                  "metallicFactor": 0.25,
                  "roughnessFactor": 0.6
                }
              }],
              "meshes": [{
                "primitives": [{
                  "attributes": { "POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2 },
                  "indices": 3,
                  "material": 0
                }]
              }],
              "buffers": [{ "uri": "{{name}}.bin", "byteLength": {{totalLen}} }],
              "bufferViews": [
                { "buffer": 0, "byteOffset": 0, "byteLength": {{posLen}} },
                { "buffer": 0, "byteOffset": {{normOff}}, "byteLength": {{normLen}} },
                { "buffer": 0, "byteOffset": {{uvOff}}, "byteLength": {{uvLen}} },
                { "buffer": 0, "byteOffset": {{idxOff}}, "byteLength": {{idxLen}} }
              ],
              "accessors": [
                { "bufferView": 0, "componentType": 5126, "count": {{positions.Length}}, "type": "VEC3" },
                { "bufferView": 1, "componentType": 5126, "count": {{normals.Length}}, "type": "VEC3" },
                { "bufferView": 2, "componentType": 5126, "count": {{uvs.Length}}, "type": "VEC2" },
                { "bufferView": 3, "componentType": 5123, "count": {{indices.Count}}, "type": "SCALAR" }
              ]
            }
            """;

        var gltfPath = Path.Combine(dir, $"{name}.gltf");
        File.WriteAllText(gltfPath, gltfJson);
        return (gltfPath, positions, normals);
    }

    [Fact]
    public void GltfCooker_RoundTrip_Float3_And_Snorm16x4_WithinQuantizationError_And_ValidMeshlets()
    {
        var tempDir = Directory.CreateTempSubdirectory("sundex-d4-mesh-");
        try
        {
            var (gltfPath, srcPos, srcNorm) = WriteSyntheticGridGltf(tempDir.FullName, "grid");

            // 1. Float3 round-trip
            var floatCooked = GltfCooker.Cook(gltfPath, quantizePositions: false);
            var floatSxms = Path.Combine(tempDir.FullName, "grid_f32.sxms");
            floatCooked.Save(floatSxms);
            var floatLoaded = CookedMesh.Load(floatSxms);

            Assert.Equal(MeshPositionMode.Float3, floatLoaded.PositionMode);
            Assert.Equal(srcPos.Length, floatLoaded.VertexCount);
            Assert.True(floatLoaded.Lods.Length >= 1);
            Assert.Equal(200u * 3u, floatLoaded.Submeshes[floatLoaded.Lods[0].SubmeshOffset].IndexCount);
            // OptimizeVertexFetch reorders vertices in first-use order; verify every cooked vertex matches a source vertex.
            for (var i = 0; i < srcPos.Length; i++)
            {
                var p = floatLoaded.DequantizePosition(i);
                var n = CookedMesh.DecodeOctahedral(floatLoaded.Normals[i]);
                var matched = false;
                for (var j = 0; j < srcPos.Length; j++)
                {
                    if ((p - srcPos[j]).Length < 1e-5f && (n - srcNorm[j]).Length < 1e-3f)
                    {
                        matched = true;
                        break;
                    }
                }
                Assert.True(matched, $"Cooked vertex {i} at {p} did not match any source vertex.");
            }

            // 2. Snorm16x4 quantized round-trip
            var quantCooked = GltfCooker.Cook(gltfPath, quantizePositions: true);
            var quantSxms = Path.Combine(tempDir.FullName, "grid_q16.sxms");
            quantCooked.Save(quantSxms);
            var quantLoaded = CookedMesh.Load(quantSxms);

            Assert.Equal(MeshPositionMode.Snorm16x4, quantLoaded.PositionMode);
            var maxScale = MathF.Max(quantLoaded.DequantScale.X, MathF.Max(quantLoaded.DequantScale.Y, quantLoaded.DequantScale.Z));
            var maxErr = maxScale / 32766f;
            for (var i = 0; i < srcPos.Length; i++)
            {
                var diff = quantLoaded.DequantizePosition(i) - floatLoaded.DequantizePosition(i);
                Assert.True(MathF.Abs(diff.X) <= maxErr);
                Assert.True(MathF.Abs(diff.Y) <= maxErr);
                Assert.True(MathF.Abs(diff.Z) <= maxErr);
            }

            // 3. Meshlet bounds & coverage (LOD0 covers all 200 source triangles)
            var lod0Sub = quantLoaded.Submeshes[quantLoaded.Lods[0].SubmeshOffset];
            Assert.True(lod0Sub.MeshletCount >= 2);
            uint lod0MeshletTris = 0;
            for (var mi = 0u; mi < lod0Sub.MeshletCount; mi++)
            {
                var m = quantLoaded.Meshlets[lod0Sub.MeshletOffset + mi];
                Assert.InRange(m.VertexCount, 1u, (uint)CookedMesh.MaxMeshletVertices);
                Assert.InRange(m.TriangleCount, 1u, (uint)CookedMesh.MaxMeshletTriangles);
                lod0MeshletTris += m.TriangleCount;
            }
            Assert.Equal(200u, lod0MeshletTris);
            Assert.Single(quantLoaded.Materials);
            Assert.Equal("TestMat", quantLoaded.Materials[0].Name);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void Ktx2_Cook_RoundTrip_And_Vulkan_MipUpload()
    {
        var tempDir = Directory.CreateTempSubdirectory("sundex-d4-ktx2-");
        try
        {
            var rgba = new byte[16 * 16 * 4];
            for (var i = 0; i < 16 * 16; i++)
            {
                rgba[i * 4 + 0] = 200;
                rgba[i * 4 + 1] = 100;
                rgba[i * 4 + 2] = 50;
                rgba[i * 4 + 3] = 255;
            }

            var ktx = TextureCooker.CookRgba8(rgba, 16, 16, srgb: false);
            var ktxPath = Path.Combine(tempDir.FullName, "test.ktx2");
            ktx.Save(ktxPath);
            var loaded = Ktx2Image.Load(ktxPath);

            Assert.Equal(16, loaded.Width);
            Assert.Equal(16, loaded.Height);
            Assert.Equal(5, loaded.MipLevels.Length);
            Assert.Equal(TextureFormat.Bc7Unorm, loaded.Format);

            var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                             !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

            var prevVal = SundexEnvironment.VulkanValidation;
            SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
            try
            {
                var shaderSlang = Path.Combine(tempDir.FullName, "ktx_sample.slang");
                File.WriteAllText(shaderSlang, """
                    import sundex;
                    [[vk::binding(2, 0)]] Sampler2D tex;
                    struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
                    [shader("vertex")]
                    VSOut vertexMain(uint vid : SV_VertexID)
                    {
                        float2 pts[3] = { float2(-1, -1), float2(3, -1), float2(-1, 3) };
                        VSOut o;
                        o.pos = float4(pts[vid], 0, 1);
                        o.uv = float2(0.5, 0.5);
                        return o;
                    }
                    [shader("fragment")]
                    float4 fragmentMain(VSOut i) : SV_Target0
                    {
                        return tex.SampleLevel(i.uv, 2.0);
                    }
                    """);

                var engineBt = Path.GetFullPath(Path.Combine(
                    AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                    "Engine", "Sundex.Engine", "buildTransitive"));
                var bundle = ShaderBundleCompiler.Compile(shaderSlang, new ShaderCompileOptions
                {
                    IncludeDirectories = [engineBt],
                    VulkanOnly = true
                });

                var sink = new CaptureSink();
                var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
                var nws = new NativeWindowSettings { ClientSize = new Vector2i(32, 32), Title = "Ktx2Test", StartVisible = false };
                backend.ConfigureWindow(nws);
                using var window = new NativeWindow(nws);
                using var device = backend.CreateDevice(window, logger);
                using var shader = new Shader(null, "ktx_sample", bundle);
                var pipe = new Pipeline(new PipelineDescription(shader, []));
                var cam = new TestCamera(new Vector2i(32, 32));
                using var gpuTex = loaded.CreateTexture();

                var cmd = device.BeginFrame();
                cmd.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
                cmd.SetView(cam.GetVPMatrix());
                cmd.SetPipeline(pipe);
                cmd.SetTexture(2, gpuTex, Sampler.LinearClamp);
                cmd.Draw(3);
                cmd.EndPass();
                var px = new byte[32 * 32 * 4];
                device.ReadPixels(new Box2i(0, 0, 32, 32), px);
                device.EndFrame();

                Assert.InRange(px[0], 196, 204);
                Assert.InRange(px[1], 96, 104);
                Assert.InRange(px[2], 46, 54);
                Assert.Equal(255, px[3]);

                var problems = sink.Events
                    .Where(e => e.Level >= LogEventLevel.Warning)
                    .Select(e => e.RenderMessage())
                    .ToList();
                Assert.Empty(problems);
            }
            finally
            {
                SundexEnvironment.VulkanValidation = prevVal;
            }
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void AssetCookHotReload_ReloadsValidEdit_And_KeepsPreviousOnError()
    {
        var tempDir = Directory.CreateTempSubdirectory("sundex-d4-reload-");
        try
        {
            var (gltfPath, _, _) = WriteSyntheticGridGltf(tempDir.FullName, "hot", scale: 1f);
            using var hot = new AssetCookHotReload<CookedMesh>(gltfPath, p => GltfCooker.Cook(p, quantizePositions: true));
            var initial = hot.Current;
            Assert.Equal(121, initial.VertexCount);

            // Valid edit
            WriteSyntheticGridGltf(tempDir.FullName, "hot", scale: 10f);
            Assert.True(hot.TryReload());
            var validReloaded = hot.Current;
            Assert.NotSame(initial, validReloaded);
            Assert.True(validReloaded.DequantScale.X > initial.DequantScale.X);

            // Invalid edit keeps previous valid mesh
            Thread.Sleep(50); // let any FSWatcher event from the valid write settle
            var countBeforeError = hot.ReloadCount;
            File.WriteAllText(gltfPath, "{ invalid json !!!");
            Assert.False(hot.TryReload());
            Assert.Equal(countBeforeError, hot.ReloadCount);
            Assert.Equal(validReloaded.DequantScale, hot.Current.DequantScale);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void TextureCooker_SrgbMips_PreserveLinearEnergy()
    {
        var rgba = new byte[16 * 16 * 4];
        for (var y = 0; y < 16; y++)
        for (var x = 0; x < 16; x++)
        {
            var i = (y * 16 + x) * 4;
            var bright = ((x + y) & 1) == 0 ? (byte)255 : (byte)0;
            rgba[i + 0] = bright;
            rgba[i + 1] = bright;
            rgba[i + 2] = bright;
            rgba[i + 3] = bright;
        }

        var ktx = TextureCooker.CookRgba8(rgba, 16, 16, srgb: true, isNormalMap: false, compression: TextureCompression.None);
        var topMip = ktx.MipLevels[^1];
        // Linear 0.5 encodes to ~188 in sRGB (naive sRGB box averaging would yield 128); alpha stays linear (~128).
        Assert.InRange(topMip[0], 180, 196);
        Assert.InRange(topMip[1], 180, 196);
        Assert.InRange(topMip[2], 180, 196);
        Assert.InRange(topMip[3], 122, 134);
    }

    [Fact]
    public void TextureCooker_NormalMips_RenormalizeTangentVectors()
    {
        var rgba = new byte[8 * 8 * 4];
        for (var y = 0; y < 8; y++)
        for (var x = 0; x < 8; x++)
        {
            var i = (y * 8 + x) * 4;
            // Alternate (+0.8, 0, +0.6) and (0, +0.8, +0.6); unnormalized average has length sqrt(0.16 + 0.16 + 0.36) = 0.825.
            // Renormalized average has x = y = 0.4 / 0.8246 = 0.485 -> byte ~189 (vs unnormalized ~178).
            var first = ((x + y) & 1) == 0;
            rgba[i + 0] = first ? (byte)230 : (byte)128;
            rgba[i + 1] = first ? (byte)128 : (byte)230;
            rgba[i + 2] = 204;
            rgba[i + 3] = 255;
        }

        var ktx = TextureCooker.CookRgba8(rgba, 8, 8, srgb: false, isNormalMap: true, compression: TextureCompression.None);
        var mip1 = ktx.MipLevels[1];
        var nx = mip1[0] * (2f / 255f) - 1f;
        var ny = mip1[1] * (2f / 255f) - 1f;
        var nz = mip1[2] * (2f / 255f) - 1f;
        var len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
        Assert.InRange(len, 0.98f, 1.02f);
        Assert.True(nx > 0.45f && ny > 0.45f, $"Expected renormalized XY > 0.45, got ({nx:F3}, {ny:F3}).");
    }

    [Fact]
    public void TextureCooker_Remip_PreservesMip0_AndUpgradesMips()
    {
        var rgba = new byte[16 * 16 * 4];
        for (var y = 0; y < 16; y++)
        for (var x = 0; x < 16; x++)
        {
            var i = (y * 16 + x) * 4;
            var bright = ((x + y) & 1) == 0 ? (byte)255 : (byte)0;
            rgba[i + 0] = bright;
            rgba[i + 1] = bright;
            rgba[i + 2] = bright;
            rgba[i + 3] = 255;
        }

        var srgbKtx = TextureCooker.CookRgba8(rgba, 16, 16, srgb: true, isNormalMap: false);
        // Simulate an older cooked texture with darkened sRGB mip levels.
        srgbKtx.MipLevels[^1] = BlockCompressor.CompressBc7Mode6([128, 128, 128, 255], 1, 1);
        var remipped = TextureCooker.Remip(srgbKtx);
        Assert.NotNull(remipped);
        Assert.Equal(srgbKtx.MipLevels[0], remipped!.MipLevels[0]);
        Assert.True(BlockCompressor.TryDecompressBc7Mode6(remipped.MipLevels[^1], 1, 1, out var topRgba));
        Assert.InRange(topRgba[0], 175, 198);

        var normRgba = new byte[8 * 8 * 4];
        for (var y = 0; y < 8; y++)
        for (var x = 0; x < 8; x++)
        {
            var i = (y * 8 + x) * 4;
            var first = ((x + y) & 1) == 0;
            normRgba[i + 0] = first ? (byte)230 : (byte)128;
            normRgba[i + 1] = first ? (byte)128 : (byte)230;
            normRgba[i + 2] = 204;
            normRgba[i + 3] = 255;
        }

        var bc5 = TextureCooker.CookRgba8(normRgba, 8, 8, srgb: false, isNormalMap: true);
        var remippedNorm = TextureCooker.Remip(bc5);
        Assert.NotNull(remippedNorm);
        Assert.Equal(bc5.MipLevels[0], remippedNorm!.MipLevels[0]);
        var mip1 = BlockCompressor.DecompressBc5(remippedNorm.MipLevels[1], 4, 4);
        Assert.True(mip1[0] > 180 && mip1[1] > 180, $"Expected renormalized BC5 mip1 > 180, got ({mip1[0]}, {mip1[1]}).");
    }
}
