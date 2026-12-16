using System.Diagnostics;
using OpenTK.Mathematics;
using Serilog;
using Sundex.Core;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Tests;

public class ShaderBundleTests
{
    private static readonly string[] AllSundexShaders =
    [
        "Assets/Shaders/Blur/kawase",
        "Assets/Shaders/Box/box",
        "Assets/Shaders/Planes/Colored/colored",
        "Assets/Shaders/Planes/Colored/instanced",
        "Assets/Shaders/Planes/Colored/shaded-instanced",
        "Assets/Shaders/Planes/Gradient/gradient",
        "Assets/Shaders/Planes/Textured/textured",
        "Assets/Shaders/Text/Batched"
    ];

    [Fact]
    public void Bundle_RoundTripsThroughBinaryStream()
    {
        var original = new ShaderBundle(
            "slangc=v2026.18.2;spirv-cross=1.4.363",
            new ShaderReflection(
                [new ShaderBindingInfo("View", "ViewData_std140", 0, 0, ShaderBindingType.UniformBuffer, ShaderStageFlags.Vertex, 64)],
                [new ShaderVertexInputInfo("aPosition", 0, ShaderScalarType.Float, 3, 1)],
                "VertexIn",
                [new ShaderConstantInfo("kFlag", 3, ShaderScalarType.Bool, "SPIRV_CROSS_CONSTANT_ID_3")]),
            [
                new ShaderEntryPoint("vertexMain", ShaderStage.Vertex, [1, 2, 3, 4], [], "// vert", "// es vert"),
                new ShaderEntryPoint("fragmentMain", ShaderStage.Fragment, [5, 6, 7, 8], [], "// frag", "// es frag")
            ]);

        using var ms = new MemoryStream();
        original.Write(ms);
        ms.Position = 0;

        var loaded = ShaderBundle.Read(ms);
        Assert.Equal(original.ToolFingerprint, loaded.ToolFingerprint);
        Assert.Equal("VertexIn", loaded.Reflection.VertexInputStructName);
        Assert.Single(loaded.Reflection.Bindings);
        Assert.Equal("ViewData_std140", loaded.Reflection.Bindings[0].GlslName);
        Assert.Single(loaded.Reflection.VertexInputs);
        Assert.Single(loaded.Reflection.Constants);
        Assert.Equal(2, loaded.EntryPoints.Count);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, loaded.EntryPoints[0].Spirv);
        Assert.Equal("// es frag", loaded.EntryPoints[1].GlslEs);
    }

    [Fact]
    public void LastWriteUtc_FollowsImportsAndIncludes()
    {
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var sources = Directory.CreateTempSubdirectory("sundex-shader-src-");
        var modules = Directory.CreateTempSubdirectory("sundex-shader-inc-");
        try
        {
            Write(sources, "main.slang", "import shared;\n#include \"pass.slang\"\n// import unrelated;\n");
            Write(sources, "pass.slang", "import main;\n");
            Write(sources, "unrelated.slang", "");
            Write(modules, "shared.slang", "import deep;\n");
            Write(modules, "deep.slang", "");

            Assert.Equal(old, Newest());
            File.SetLastWriteTimeUtc(Path.Combine(sources.FullName, "unrelated.slang"), old.AddDays(3));
            Assert.Equal(old, Newest());
            File.SetLastWriteTimeUtc(Path.Combine(sources.FullName, "pass.slang"), old.AddDays(1));
            Assert.Equal(old.AddDays(1), Newest());
            File.SetLastWriteTimeUtc(Path.Combine(modules.FullName, "deep.slang"), old.AddDays(2));
            Assert.Equal(old.AddDays(2), Newest());
        }
        finally
        {
            sources.Delete(recursive: true);
            modules.Delete(recursive: true);
        }

        DateTime Newest() =>
            ShaderBundleCompiler.LastWriteUtc(Path.Combine(sources.FullName, "main.slang"), [modules.FullName]);

        void Write(DirectoryInfo directory, string name, string text)
        {
            var path = Path.Combine(directory.FullName, name);
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, old);
        }
    }

    [Fact]
    public void AllSundexShaders_LoadAndValidateSpirvAndGlsl()
    {
        var logger = new LoggerConfiguration().CreateLogger();
        var assets = new AssetProvider(logger, [typeof(Renderable).Assembly, typeof(Game).Assembly]);

        var hasSpirvVal = FindOnPath("spirv-val") is not null;
        var hasGlslang = FindOnPath("glslangValidator") is not null;
        var tempDir = Directory.CreateTempSubdirectory("sundex-shader-val-");

        try
        {
            foreach (var path in AllSundexShaders)
            {
                var shader = assets.ShaderPool.GetOrLoad(path);
                Assert.NotNull(shader);
                Assert.True(shader.Bundle.EntryPoints.Count >= 2, $"{path} should have vertex and fragment entry points.");

                var vert = shader.Bundle.FindEntryPoint(ShaderStage.Vertex);
                var frag = shader.Bundle.FindEntryPoint(ShaderStage.Fragment);
                Assert.NotNull(vert);
                Assert.NotNull(frag);
                Assert.NotEmpty(vert.Spirv);
                Assert.NotEmpty(vert.PulledSpirv);
                Assert.NotEmpty(frag.Spirv);
                Assert.Contains("#version 330", vert.GlslDesktop, StringComparison.Ordinal);
                Assert.Contains("#version 330", frag.GlslDesktop, StringComparison.Ordinal);
                Assert.Contains("#version 300 es", vert.GlslEs, StringComparison.Ordinal);
                Assert.Contains("#version 300 es", frag.GlslEs, StringComparison.Ordinal);
                Assert.Contains("precision highp float;", frag.GlslEs, StringComparison.Ordinal);

                if (hasSpirvVal)
                {
                    var vSpv = Path.Combine(tempDir.FullName, "v.spv");
                    var vpSpv = Path.Combine(tempDir.FullName, "vp.spv");
                    var fSpv = Path.Combine(tempDir.FullName, "f.spv");
                    File.WriteAllBytes(vSpv, vert.Spirv);
                    File.WriteAllBytes(vpSpv, vert.PulledSpirv);
                    File.WriteAllBytes(fSpv, frag.Spirv);
                    RunTool("spirv-val", ["--target-env", "vulkan1.3", vSpv], path);
                    RunTool("spirv-val", ["--target-env", "vulkan1.3", vpSpv], $"{path} (pulled)");
                    RunTool("spirv-val", ["--target-env", "vulkan1.3", fSpv], path);
                }

                if (hasGlslang)
                {
                    var v330 = Path.Combine(tempDir.FullName, "v330.vert");
                    var f330 = Path.Combine(tempDir.FullName, "f330.frag");
                    var vEs = Path.Combine(tempDir.FullName, "ves.vert");
                    var fEs = Path.Combine(tempDir.FullName, "fes.frag");
                    File.WriteAllText(v330, vert.GlslDesktop);
                    File.WriteAllText(f330, frag.GlslDesktop);
                    File.WriteAllText(vEs, vert.GlslEs);
                    File.WriteAllText(fEs, frag.GlslEs);
                    RunTool("glslangValidator", ["-l", v330, f330], $"{path} GLSL 330");
                    RunTool("glslangValidator", ["-l", vEs, fEs], $"{path} ES 300");
                }
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Camera_OrthographicMatrixUsesZeroToOneDepth()
    {
        var camera = new TestCamera();
        var vp = camera.GetVPMatrix();

        var z0 = Vector4.TransformRow(new Vector4(0, 0, 0, 1), vp);
        var z1 = Vector4.TransformRow(new Vector4(0, 0, 1, 1), vp);
        var zn1 = Vector4.TransformRow(new Vector4(0, 0, -1, 1), vp);

        Assert.Equal(0.5f, z0.Z, 4);
        Assert.Equal(0.0f, z1.Z, 4);
        Assert.Equal(1.0f, zn1.Z, 4);
    }

    private sealed class TestCamera() : Camera(Vector3.Zero, new Vector2i(800, 600));

    private static string? FindOnPath(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name + ext);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static void RunTool(string exe, string[] args, string context)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"{exe} failed for {context}:\n{stdout}\n{stderr}");
    }
}
