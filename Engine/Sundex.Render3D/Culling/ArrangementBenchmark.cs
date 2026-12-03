using System.Runtime.InteropServices;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D;

public static class ArrangementBenchmark
{
    public readonly record struct Result(string Arrangement, double GpuMs);

    [StructLayout(LayoutKind.Sequential)]
    private struct BenchPush
    {
        public ulong BufferAddr;
        public uint Count;
        public uint Arrangement; // 0=AoS, 1=SoA, 2=AoSoA(64)
    }

    public static IReadOnlyList<Result> Run(IGraphicsDevice device, string? markdownOutPath = null, int instanceCount = 1_000_000)
    {
        using var shader = Render3DShaders.LoadOwned("cull_bench");
        var pipe = new ComputePipeline(shader);

        // 1M * 80 bytes = 80 MB
        using var dataBuf = new GpuOnlyBuffer(BufferUsage.Storage, instanceCount * 80);
        using var outBuf = new GpuOnlyBuffer(BufferUsage.Storage, 16);
        using var timer = device.CreateGpuTimer();

        var results = new List<Result>(3);
        (string Name, uint Mode)[] modes = [("AoS", 0u), ("SoA", 1u), ("AoSoA(64)", 2u)];

        // Warmup frame
        {
            var cmd = device.BeginFrame();
            cmd.SetStorageBuffer(2, outBuf, writable: true);
            cmd.SetStorageBuffer(3, dataBuf, writable: false);
            cmd.FillBuffer(outBuf, 0, 4, 0);
            cmd.SetComputePipeline(pipe);
            cmd.PushConstants(new BenchPush { BufferAddr = dataBuf.DeviceAddress, Count = (uint)instanceCount, Arrangement = 0u });
            cmd.Dispatch((instanceCount + 63) / 64);
            device.EndFrame();
        }

        foreach (var (name, mode) in modes)
        {
            const int iters = 3;
            timer.Samples.Clear();
            for (var it = 0; it < iters + 2; it++)
            {
                var cmd = device.BeginFrame();
                timer.Collect();
                cmd.SetStorageBuffer(2, outBuf, writable: true);
                cmd.SetStorageBuffer(3, dataBuf, writable: false);
                cmd.FillBuffer(outBuf, 0, 4, 0);
                timer.Begin(cmd);
                cmd.SetComputePipeline(pipe);
                cmd.PushConstants(new BenchPush { BufferAddr = dataBuf.DeviceAddress, Count = (uint)instanceCount, Arrangement = mode });
                cmd.Dispatch((instanceCount + 63) / 64);
                timer.End(cmd);
                device.EndFrame();
            }
            // Drain remaining samples
            for (var d = 0; d < 2; d++)
            {
                device.BeginFrame();
                timer.Collect();
                device.EndFrame();
            }
            var avg = timer.Samples.Count > 0 ? timer.Samples.Average() : 0.0;
            results.Add(new Result(name, avg));
        }

        if (string.IsNullOrEmpty(markdownOutPath)) return results;
        var dir = Path.GetDirectoryName(markdownOutPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var lines = new List<string>
        {
            $"# D7 Instance Arrangement Benchmark ({instanceCount:N0} instances)",
            "",
            $"Device: {device.Capabilities.Renderer} ({device.Capabilities.Version})",
            "",
            "| Arrangement | Avg Compute Culling Time (ms) |",
            "|---|---|"
        };
        foreach (var r in results)
            lines.Add($"| {r.Arrangement} | {r.GpuMs:F4} |");
        File.WriteAllLines(markdownOutPath, lines);
        return results;
    }
}
