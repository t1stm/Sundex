using System.Diagnostics;

namespace Sundex.Engine.Renderer.Shaders;

public static partial class ShaderBundleCompiler
{
    public static ShaderBundle Compile(string sourcePath, ShaderCompileOptions? options = null)
    {
        var tools = ResolveTools(options);
        return Compile(sourcePath, tools.Slangc, tools.SpirvCross, tools.SpirvVal, tools.Fingerprint,
            options?.IncludeDirectories ?? [], options?.VulkanOnly ?? false);
    }

    public static ShaderBundle Compile(
        string sourcePath,
        string slangc,
        string spirvCross,
        string? spirvVal,
        string toolFingerprint,
        IReadOnlyList<string> includeDirectories,
        bool vulkanOnly = false)
    {
        var fullSource = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullSource))
            throw new ShaderCompileException($"Shader source not found: {fullSource}");

        var tempDir = Directory.CreateTempSubdirectory("sundex-slang-");
        try
        {
            var allSpv = Path.Combine(tempDir.FullName, "all.spv");
            var reflJson = Path.Combine(tempDir.FullName, "reflection.json");
            var sourceDir = Path.GetDirectoryName(fullSource);
            var baseArgs = SlangArgs(fullSource, sourceDir, includeDirectories);

            var allArgs = new List<string>(baseArgs)
            {
                "-reflection-json", reflJson,
                "-o", allSpv
            };
            RunChecked(slangc, allArgs, $"slangc failed on {fullSource}");

            var parsed = ParseSlangReflection(File.ReadAllText(reflJson));
            if (parsed.EntryPoints.Count == 0)
                throw new ShaderCompileException($"No [shader(...)] entry points found in {fullSource}.");

            var bindingsByKey = new Dictionary<(int Set, int Binding), MutableBinding>();
            foreach (var b in parsed.Bindings)
                bindingsByKey[(b.Set, b.Binding)] = b;

            var compiledEntries = new List<ShaderEntryPoint>(parsed.EntryPoints.Count);
            foreach (var (name, stage) in parsed.EntryPoints)
            {
                var entrySpv = Path.Combine(tempDir.FullName, $"{name}.spv");
                var entryArgs = new List<string>(baseArgs)
                {
                    "-entry", name,
                    "-stage", SlangStageName(stage),
                    "-o", entrySpv
                };
                RunChecked(slangc, entryArgs, $"slangc failed on {fullSource} ({name})");

                if (!string.IsNullOrEmpty(spirvVal))
                    RunChecked(spirvVal, ["--target-env", "vulkan1.3", entrySpv],
                        $"spirv-val failed on {fullSource} ({name})");

                var spirvBytes = File.ReadAllBytes(entrySpv);
                var hasPulledVariant = stage == ShaderStage.Vertex &&
                                       parsed.VertexInputs.Count > 0 &&
                                       !string.IsNullOrEmpty(parsed.VertexInputStructName) &&
                                       !string.IsNullOrEmpty(parsed.VertexReturnTypeName) &&
                                       !parsed.HasUserPushConstants;
                var pulledSpirvBytes = hasPulledVariant
                    ? CompilePulledVariant(slangc, spirvVal, fullSource, sourceDir, includeDirectories,
                        tempDir.FullName, name, parsed)
                    : [];

                var crossReflectJson = RunChecked(spirvCross, [entrySpv, "--reflect"],
                    $"spirv-cross --reflect failed on {fullSource} ({name})");
                var crossReflect = ParseCrossReflection(crossReflectJson);
                var stageFlag = StageFlag(stage);
                MergeCrossBindings(bindingsByKey, crossReflect.Ubos, ShaderBindingType.UniformBuffer, stageFlag);
                MergeCrossBindings(bindingsByKey, crossReflect.Textures, ShaderBindingType.Texture, stageFlag);
                MergeCrossBindings(bindingsByKey, crossReflect.Ssbos, ShaderBindingType.StorageBuffer, stageFlag);
                MergeCrossBindings(bindingsByKey, crossReflect.Images, ShaderBindingType.StorageImage, stageFlag);
                MergeCrossBindings(bindingsByKey, crossReflect.AccelerationStructures, ShaderBindingType.AccelerationStructure, stageFlag);

                var hasAccelerationStructure = bindingsByKey.Values.Any(b => b.Type == ShaderBindingType.AccelerationStructure);
                var skipGlsl = vulkanOnly || hasAccelerationStructure || parsed.HasUserPushConstants || parsed.VertexInputs.Count == 0 ||
                               stage is ShaderStage.Task or ShaderStage.Mesh;
                var (glslDesktop, glslEs) = skipGlsl
                    ? (string.Empty, string.Empty)
                    : CrossCompileGlsl(spirvCross, entrySpv, fullSource, name, stage, crossReflect);

                compiledEntries.Add(new ShaderEntryPoint(name, stage, spirvBytes, pulledSpirvBytes, glslDesktop, glslEs));
            }

            var finalBindings = bindingsByKey.Values
                .OrderBy(b => b.Set)
                .ThenBy(b => b.Binding)
                .Select(b => new ShaderBindingInfo(b.Name, b.GlslName, b.Set, b.Binding, b.Type, b.Stages, b.BlockSize))
                .ToArray();

            var reflection = new ShaderReflection(
                finalBindings,
                parsed.VertexInputs,
                parsed.VertexInputStructName,
                parsed.Constants);

            return new ShaderBundle(toolFingerprint, reflection, compiledEntries);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { /* best-effort */ }
        }
    }

    private static List<string> SlangArgs(string input, string? sourceDir, IReadOnlyList<string> includeDirectories)
    {
        var args = new List<string> { input };
        if (!string.IsNullOrEmpty(sourceDir))
            args.AddRange(["-I", sourceDir]);
        foreach (var dir in includeDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            args.AddRange(["-I", dir]);
        }

        args.AddRange([
            "-target", "spirv",
            "-profile", "spirv_1_5",
            "-capability", "spvRayQueryKHR",
            "-fvk-use-entrypoint-name",
            "-matrix-layout-row-major"
        ]);
        return args;
    }

    private static string SlangStageName(ShaderStage stage) => stage switch
    {
        ShaderStage.Vertex => "vertex",
        ShaderStage.Fragment => "fragment",
        ShaderStage.Compute => "compute",
        ShaderStage.Task => "amplification",
        ShaderStage.Mesh => "mesh",
        _ => throw new UnreachableException()
    };

    private static ShaderStageFlags StageFlag(ShaderStage stage) => stage switch
    {
        ShaderStage.Vertex => ShaderStageFlags.Vertex,
        ShaderStage.Fragment => ShaderStageFlags.Fragment,
        ShaderStage.Compute => ShaderStageFlags.Compute,
        ShaderStage.Task => ShaderStageFlags.Task,
        ShaderStage.Mesh => ShaderStageFlags.Mesh,
        _ => ShaderStageFlags.None
    };

    private static byte[] CompilePulledVariant(
        string slangc,
        string? spirvVal,
        string fullSource,
        string? sourceDir,
        IReadOnlyList<string> includeDirectories,
        string tempDir,
        string entryName,
        ParsedSlangReflection parsed)
    {
        var pulledPath = Path.Combine(tempDir, $"{entryName}.pulled.slang");
        var pulledSpv = Path.Combine(tempDir, $"{entryName}.pulled.spv");
        File.WriteAllText(pulledPath, BuildPulledShaderSource(fullSource, entryName, parsed));

        var pulledArgs = SlangArgs(pulledPath, sourceDir, includeDirectories);
        pulledArgs.AddRange([
            "-entry", $"{entryName}Pulled",
            "-stage", "vertex",
            "-o", pulledSpv
        ]);
        RunChecked(slangc, pulledArgs, $"slangc failed on pulled variant of {fullSource} ({entryName})");
        if (!string.IsNullOrEmpty(spirvVal))
            RunChecked(spirvVal, ["--target-env", "vulkan1.3", pulledSpv],
                $"spirv-val failed on pulled variant of {fullSource} ({entryName})");
        return File.ReadAllBytes(pulledSpv);
    }

    /// <summary>GLSL 430 for compute; GLSL 330 and ES 300 for vertex and fragment stages.</summary>
    private static (string Desktop, string Es) CrossCompileGlsl(
        string spirvCross,
        string entrySpv,
        string fullSource,
        string entryName,
        ShaderStage stage,
        CrossReflection reflection)
    {
        if (stage == ShaderStage.Compute)
        {
            var compute = RunChecked(spirvCross,
                [entrySpv, "--version", "430", "--no-420pack-extension"],
                $"spirv-cross GLSL 430 failed on {fullSource} ({entryName})");
            return (compute, string.Empty);
        }

        var stageArgs = new List<string>();
        switch (stage)
        {
            case ShaderStage.Vertex:
                stageArgs.AddRange(["--flip-vert-y", "--fixup-clipspace"]);
                foreach (var loc in reflection.OutputLocations)
                    stageArgs.AddRange(["--rename-interface-variable", "out", loc.ToString(), $"sx_v{loc}"]);
                break;
            case ShaderStage.Fragment:
                foreach (var loc in reflection.InputLocations)
                    stageArgs.AddRange(["--rename-interface-variable", "in", loc.ToString(), $"sx_v{loc}"]);
                break;
        }

        var crossStage = stage == ShaderStage.Vertex ? "vert" : "frag";
        var desktop = RunChecked(spirvCross,
            [entrySpv, "--entry", entryName, "--stage", crossStage, "--version", "330", "--no-420pack-extension", .. stageArgs],
            $"spirv-cross GLSL 330 failed on {fullSource} ({entryName})");
        var es = RunChecked(spirvCross,
            [entrySpv, "--entry", entryName, "--stage", crossStage, "--es", "--version", "300", "--no-420pack-extension", .. stageArgs],
            $"spirv-cross ES 300 failed on {fullSource} ({entryName})");
        if (stage == ShaderStage.Fragment)
            es = es.Replace("precision mediump float;", "precision highp float;", StringComparison.Ordinal);
        return (desktop, es);
    }
}
