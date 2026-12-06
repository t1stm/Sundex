using System.Collections.Concurrent;
using System.Diagnostics;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.OpenGL;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Components.Tests;

[Collection("VulkanGpu")]
public class RayQueryPlumbingTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    private static bool IsOpenGlForced() =>
        string.Equals(Environment.GetEnvironmentVariable(GraphicsBackend.ForceVariable), "OpenGL",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsFeatureDisabled(string feature)
    {
        return ContainsToken(Environment.GetEnvironmentVariable("SUNDEX_DISABLE_FEATURES"), feature) ||
               ContainsToken(Environment.GetEnvironmentVariable("SUNDEX_VULKAN_DISABLE"), feature);

        static bool ContainsToken(string? raw, string target)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(t => string.Equals(t, target, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void AssertNoValidationErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning ||
                        (e.MessageTemplate.Text.Contains("[VK", StringComparison.Ordinal) &&
                         e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan validation logs:\n" + string.Join('\n', problems));
    }

    private static (NativeWindow Window, IGraphicsDevice Device, CaptureSink Sink) CreateDevice(
        GraphicsBackend backend, string title)
    {
        GLFWProvider.CheckForMainThread = false;
        var sink = new CaptureSink();
        var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var nws = new NativeWindowSettings
        {
            ClientSize = new Vector2i(64, 64),
            Title = title,
            StartVisible = false
        };
        backend.ConfigureWindow(nws);
        var window = new NativeWindow(nws);
        var device = backend.CreateDevice(window, logger);
        return (window, device, sink);
    }

    [Fact]
    public void DeviceCapabilities_ReflectsRayQueryAndRespectsDisableFeatures()
    {
        if (!HasDisplay()) return;
        GLFWProvider.CheckForMainThread = false;

        if (IsOpenGlForced())
        {
            var glBackend = new OpenGLBackend();
            var (glWin, glDev, _) = CreateDevice(glBackend, "RayQueryCapsGL");
            using (glWin)
            using (glDev)
            {
                Assert.False(glDev.Capabilities.SupportsRayQuery);
                Assert.False(glDev.Capabilities.SupportsAccelerationStructure);
                Assert.False(glDev.Capabilities.SupportsOpacityMicromap);
            }
            return;
        }

        var renderer3DBackend = new VulkanBackend(DeviceRequirements.Renderer3D);
        if (!renderer3DBackend.Probe(out _)) return;

        // 1. Verify current environment's capabilities match physical hardware / active disable flags.
        {
            var (win, dev, sink) = CreateDevice(renderer3DBackend, "RayQueryCapsCurrent");
            using (win)
            using (dev)
            {
                var caps = dev.Capabilities;
                _ = caps.SupportsOpacityMicromap;
                if (caps.SupportsOpacityMicromap)
                    Assert.True(caps.SupportsRayQuery);

                if (IsFeatureDisabled("acceleration-structure"))
                {
                    Assert.False(caps.SupportsAccelerationStructure);
                    Assert.False(caps.SupportsRayQuery);
                    Assert.False(caps.SupportsOpacityMicromap);
                }
                else if (IsFeatureDisabled("ray-query"))
                {
                    Assert.False(caps.SupportsRayQuery);
                    Assert.False(caps.SupportsOpacityMicromap);
                    Assert.False(new VulkanBackend(DeviceRequirements.RayQuery).Probe(out _));
                }
                else
                {
                    var hwSupportsRayQuery = new VulkanBackend(DeviceRequirements.RayQuery).Probe(out _);
                    Assert.Equal(hwSupportsRayQuery, caps.SupportsRayQuery);
                    if (hwSupportsRayQuery)
                        Assert.True(caps.SupportsAccelerationStructure);
                }
            }
            AssertNoValidationErrors(sink);
        }

        // 2. Verify SUNDEX_DISABLE_FEATURES=ray-query and acceleration-structure turn capabilities off cleanly.
        var prevDisableFeatures = Environment.GetEnvironmentVariable("SUNDEX_DISABLE_FEATURES");
        var prevVkDisable = Environment.GetEnvironmentVariable("SUNDEX_VULKAN_DISABLE");
        try
        {
            Environment.SetEnvironmentVariable("SUNDEX_VULKAN_DISABLE", null);
            Environment.SetEnvironmentVariable("SUNDEX_DISABLE_FEATURES", "ray-query");

            Assert.False(new VulkanBackend(DeviceRequirements.RayQuery).Probe(out var rqFailReason));
            Assert.Contains("ray query", rqFailReason, StringComparison.OrdinalIgnoreCase);

            {
                var (win, dev, sink) = CreateDevice(new VulkanBackend(DeviceRequirements.Renderer3D), "RayQueryDisabled");
                using (win)
                using (dev)
                {
                    Assert.False(dev.Capabilities.SupportsRayQuery);
                    Assert.False(dev.Capabilities.SupportsOpacityMicromap);
                }
                AssertNoValidationErrors(sink);
            }

            Environment.SetEnvironmentVariable("SUNDEX_DISABLE_FEATURES", "acceleration-structure");
            {
                var (win, dev, sink) = CreateDevice(new VulkanBackend(DeviceRequirements.Renderer3D), "AsDisabled");
                using (win)
                using (dev)
                {
                    Assert.False(dev.Capabilities.SupportsAccelerationStructure);
                    Assert.False(dev.Capabilities.SupportsRayQuery);
                    Assert.False(dev.Capabilities.SupportsOpacityMicromap);
                }
                AssertNoValidationErrors(sink);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SUNDEX_DISABLE_FEATURES", prevDisableFeatures);
            Environment.SetEnvironmentVariable("SUNDEX_VULKAN_DISABLE", prevVkDisable);
        }
    }

    [Fact]
    public void ShaderBundleCompiler_CompilesRayQueryComputeShader_AndCreatesVulkanComputePipeline()
    {
        var tempDir = Directory.CreateTempSubdirectory("sundex-rq-phase0-");
        try
        {
            var slangPath = Path.Combine(tempDir.FullName, "ray_query_probe.slang");
            File.WriteAllText(slangPath, """
                [[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
                [[vk::binding(1, 0)]] RWStructuredBuffer<float4> OutHit;

                [shader("compute")]
                [numthreads(1, 1, 1)]
                void computeMain(uint3 tid : SV_DispatchThreadID)
                {
                    RayDesc ray;
                    ray.Origin = float3(0.0, 0.0, -2.0);
                    ray.Direction = float3(0.0, 0.0, 1.0);
                    ray.TMin = 0.001;
                    ray.TMax = 100.0;

                    RayQuery<RAY_FLAG_NONE> q;
                    q.TraceRayInline(SceneTlas, RAY_FLAG_NONE, 0xFF, ray);
                    while (q.Proceed()) {}

                    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                        OutHit[0] = float4(1.0, q.CommittedRayT(), q.CommittedTriangleBarycentrics());
                    else
                        OutHit[0] = float4(0.0, 0.0, 0.0, 0.0);
                }
                """);

            // Compile with VulkanOnly = false to also verify GLSL generation is skipped automatically for AS bindings.
            var bundle = ShaderBundleCompiler.Compile(slangPath);
            var comp = bundle.FindEntryPoint(ShaderStage.Compute);
            Assert.NotNull(comp);
            Assert.NotEmpty(comp.Spirv);
            Assert.Equal(string.Empty, comp.GlslDesktop);
            Assert.Equal(string.Empty, comp.GlslEs);

            // Verify SPIR-V explicitly passes spirv-val --target-env vulkan1.3 when available.
            var tools = ShaderBundleCompiler.ResolveTools();
            if (!string.IsNullOrEmpty(tools.SpirvVal))
            {
                var spvPath = Path.Combine(tempDir.FullName, "probe.spv");
                File.WriteAllBytes(spvPath, comp.Spirv);
                var psi = new ProcessStartInfo(tools.SpirvVal)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add("--target-env");
                psi.ArgumentList.Add("vulkan1.3");
                psi.ArgumentList.Add(spvPath);
                using var proc = Process.Start(psi)!;
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                Assert.True(proc.ExitCode == 0, $"spirv-val failed:\n{stderr}");
            }

            // Verify Slang + SPIRV-Cross reflection for binding 0 (AS) and binding 1 (SSBO).
            Assert.True(bundle.Reflection.TryGetBinding(0, 0, out var tlasBinding));
            Assert.Equal("SceneTlas", tlasBinding.Name);
            Assert.Equal(ShaderBindingType.AccelerationStructure, tlasBinding.Type);
            Assert.True(tlasBinding.Stages.HasFlag(ShaderStageFlags.Compute));

            Assert.True(bundle.Reflection.TryGetBinding(0, 1, out var outBinding));
            Assert.Equal(ShaderBindingType.StorageBuffer, outBinding.Type);
            Assert.True(outBinding.Stages.HasFlag(ShaderStageFlags.Compute));

            // Verify binary serialization round-trips ShaderBindingType.AccelerationStructure cleanly.
            using var ms = new MemoryStream();
            bundle.Write(ms);
            ms.Position = 0;
            var roundTripped = ShaderBundle.Read(ms);
            Assert.True(roundTripped.Reflection.TryGetBinding(0, 0, out var rtBinding));
            Assert.Equal(ShaderBindingType.AccelerationStructure, rtBinding.Type);
            Assert.True(rtBinding.Stages.HasFlag(ShaderStageFlags.Compute));

            // Verify Vulkan ComputePipeline creation with zero validation errors when RayQuery is enabled.
            if (!HasDisplay() || IsOpenGlForced()) return;
            GLFWProvider.CheckForMainThread = false;

            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            if (!backend.Probe(out _)) return;

            var (win, dev, sink) = CreateDevice(backend, "RayQueryComputePipeline");
            using (win)
            using (dev)
            {
                if (dev.Capabilities.SupportsRayQuery)
                {
                    using var shader = new Shader(null, "ray_query_probe", roundTripped);
                    var pipe = new ComputePipeline(shader);
                    var cmd = dev.BeginFrame();
                    cmd.SetComputePipeline(pipe);
                    dev.EndFrame();
                }
            }
            AssertNoValidationErrors(sink);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { /* best-effort */ }
        }
    }
}
