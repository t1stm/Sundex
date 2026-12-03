namespace Sundex.Engine.Renderer.Shaders;

public sealed class ShaderCompileException(string message) : Exception(message);

public sealed class ShaderCompileOptions
{
    public IReadOnlyList<string> IncludeDirectories { get; init; } = [];
    public string? SlangcPath { get; init; }
    public string? SpirvCrossPath { get; init; }
    public string? SpirvValPath { get; init; }
    public bool VulkanOnly { get; init; }
}
