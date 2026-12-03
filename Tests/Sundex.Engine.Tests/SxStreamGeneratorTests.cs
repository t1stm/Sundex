using System.Diagnostics;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Tests;

public class SxStreamGeneratorTests
{
    [Fact]
    public void Generates_Slang_And_CSharp_For_AoS_SoA_AoSoA64()
    {
        var slang = """
            [SxStream(Arrangement.AoSoA, 64)]
            struct Particle
            {
                float3 position;
                float4 color;
                uint flags;
            }
            """;

        var defs = SxStreamGenerator.Parse(slang);
        var def = Assert.Single(defs);
        Assert.Equal("Particle", def.Name);
        Assert.Equal("AoSoA", def.ArrangementName);
        Assert.Equal(64, def.BlockSize);
        Assert.Equal(32, def.RecordSize);

        var genSlang = SxStreamGenerator.GenerateSlang(def);
        Assert.Contains("module sundex_streams_Particle;", genSlang, StringComparison.Ordinal);
        Assert.Contains("public static float3 getPosition(ParticleStream s, uint i)", genSlang, StringComparison.Ordinal);
        Assert.Contains("public static void setPosition(ParticleStream s, uint i, float3 v)", genSlang, StringComparison.Ordinal);
        Assert.Contains("public static uint getFlags(ParticleStream s, uint i)", genSlang, StringComparison.Ordinal);

        var genCs = SxStreamGenerator.GenerateCSharp(def);
        Assert.Contains("public struct Particle : IVertexData", genCs, StringComparison.Ordinal);
        Assert.Contains("VertexArrangement.AoSoA", genCs, StringComparison.Ordinal);
        Assert.Contains("BlockSize => 64", genCs, StringComparison.Ordinal);
        Assert.Contains("layout.Push(VertexFormat.Float, 3, name: \"position\");", genCs, StringComparison.Ordinal);
    }

    [Fact]
    public void Generated_Slang_Accessors_Compile_And_Pass_SpirvVal()
    {
        var (slangc, _, spirvVal, _) = ShaderBundleCompiler.ResolveTools();
        var tempDir = Directory.CreateTempSubdirectory("sundex-sxstream-");
        try
        {
            var def = Assert.Single(SxStreamGenerator.Parse("""
                [SxStream(Arrangement.AoSoA, 64)]
                struct Particle
                {
                    float3 position;
                    float4 color;
                }
                """));
            File.WriteAllText(Path.Combine(tempDir.FullName, "sundex_streams_Particle.slang"),
                SxStreamGenerator.GenerateSlang(def));

            var csPath = Path.Combine(tempDir.FullName, "test_compute.slang");
            File.WriteAllText(csPath, """
                import sundex_streams_Particle;
                struct PC { ParticleStream Stream; };
                [[vk::push_constant]] ConstantBuffer<PC> Push;
                [shader("compute")]
                [numthreads(64, 1, 1)]
                void computeMain(uint3 tid : SV_DispatchThreadID)
                {
                    float3 p = Particle.getPosition(Push.Stream, tid.x);
                    Particle.setPosition(Push.Stream, tid.x, p + float3(1.0, 0.0, 0.0));
                }
                """);

            var engineBuildTransitive = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "Engine", "Sundex.Engine", "buildTransitive"));
            var outSpv = Path.Combine(tempDir.FullName, "out.spv");
            var psi = new ProcessStartInfo(slangc)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            foreach (var a in new[]
            {
                csPath, "-I", tempDir.FullName, "-I", engineBuildTransitive,
                "-target", "spirv", "-profile", "spirv_1_5", "-fvk-use-entrypoint-name",
                "-entry", "computeMain", "-stage", "compute", "-o", outSpv
            })
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi)!;
            var err = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"slangc failed: {err}");

            if (!string.IsNullOrEmpty(spirvVal))
            {
                using var vp = Process.Start(new ProcessStartInfo(spirvVal, ["--target-env", "vulkan1.3", outSpv])
                {
                    RedirectStandardError = true,
                    UseShellExecute = false
                })!;
                var vErr = vp.StandardError.ReadToEnd();
                vp.WaitForExit();
                Assert.True(vp.ExitCode == 0, $"spirv-val failed: {vErr}");
            }
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }
}
