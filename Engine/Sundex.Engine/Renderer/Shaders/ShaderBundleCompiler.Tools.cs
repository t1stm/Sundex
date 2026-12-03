using System.Diagnostics;

namespace Sundex.Engine.Renderer.Shaders;

public static partial class ShaderBundleCompiler
{
    public static (string Slangc, string SpirvCross, string? SpirvVal, string Fingerprint) ResolveTools(
        ShaderCompileOptions? options = null)
    {
        var slangc = ResolveExecutable(options?.SlangcPath, "SUNDEX_SLANGC", "slangc")
            ?? throw new ShaderCompileException(
                "Could not find 'slangc'. Set the SundexSlangc MSBuild property or SUNDEX_SLANGC, or add slangc to PATH.");
        var spirvCross = ResolveExecutable(options?.SpirvCrossPath, "SUNDEX_SPIRV_CROSS", "spirv-cross")
            ?? throw new ShaderCompileException(
                "Could not find 'spirv-cross'. Set the SundexSpirvCross MSBuild property or SUNDEX_SPIRV_CROSS, or add spirv-cross to PATH.");
        var spirvVal = ResolveExecutable(options?.SpirvValPath, "SUNDEX_SPIRV_VAL", "spirv-val");

        var slangVersion = RunCapture(slangc, ["-v"]).Trim();
        var crossHelp = RunCapture(spirvCross, ["--version"], allowNonZero: true).Trim();
        var crossVersion = crossHelp.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "unknown";
        return (slangc, spirvCross, spirvVal, $"slangc={slangVersion};spirv-cross={crossVersion};pulled=v1");
    }

    private static string? ResolveExecutable(string? explicitPath, string envVar, string defaultName)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return File.Exists(explicitPath) ? explicitPath : null;

        var fromEnv = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return File.Exists(fromEnv) ? fromEnv : null;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var sep = OperatingSystem.IsWindows() ? ';' : ':';
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (var dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, defaultName + ext);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private static string RunChecked(string exe, IReadOnlyList<string> args, string errorContext)
    {
        var (exitCode, stdout, stderr) = Run(exe, args, $"{errorContext}: failed to start '{exe}'.");
        if (exitCode != 0)
            throw new ShaderCompileException($"{errorContext} (exit {exitCode}):\n{stderr.Trim()}");

        return stdout;
    }

    private static string RunCapture(string exe, IReadOnlyList<string> args, bool allowNonZero = false)
    {
        var (exitCode, stdout, stderr) = Run(exe, args, $"Failed to start '{exe}'.");
        if (!allowNonZero && exitCode != 0)
            throw new ShaderCompileException($"'{exe}' exited with {exitCode}: {stderr.Trim()}");

        return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
    }

    private static (int ExitCode, string Stdout, string Stderr) Run(string exe, IReadOnlyList<string> args, string startError)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new ShaderCompileException(startError);
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }
}
