using Sundex.Engine.AssetManagement;
using Sundex.Engine.AssetManagement.Types.Asset;
using Sundex.Reactive;

namespace Sundex.Engine.Renderer.Shaders;

public sealed class Shader(AssetProvider? assetProvider, string location, ShaderBundle bundle)
    : IDisposable
{
    private DateTime _compiledUtc = DateTime.UtcNow;

    internal ResourceBacking Backing { get; } = new();

    public static Shader Dummy { get; } = new(null, string.Empty, ShaderBundle.Empty);

    public string Location { get; } = location;
    public ShaderBundle Bundle { get; private set; } = bundle;
    public ShaderReflection Reflection => Bundle.Reflection;
    public int Version { get; private set; }

    /// <summary>
    ///     Recompiles the shader when its source, or a module it imports, has changed. It can run off
    ///     the render thread, but not twice at once.
    /// </summary>
    public void ReloadShader()
    {
        if (assetProvider is null || string.IsNullOrEmpty(Location)) return;
        // Compiling takes seconds, so it stays outside the lock that drawing takes.
        if (LoadReplacement(assetProvider) is not { } replacement) return;

        lock (Backing)
        {
            Backing.ThrowIfDisposed();
            Bundle = replacement;
            Version++;
        }
    }

    private ShaderBundle? LoadReplacement(AssetProvider assets)
    {
        if (SundexDevelopment.Enabled &&
            (AssetLoader.FindInSourceRoots(Location + ".snx.slang", assets.SourceRoots)
             ?? AssetLoader.FindInSourceRoots(Location + ".slang", assets.SourceRoots)) is { } sourcePath)
        {
            var started = DateTime.UtcNow;
            try
            {
                var includes = CollectIncludeDirs(assets.SourceRoots);
                if (ShaderBundleCompiler.LastWriteUtc(sourcePath, includes) <= _compiledUtc) return null;

                var replacement = ShaderBundleCompiler.Compile(sourcePath, new ShaderCompileOptions
                {
                    IncludeDirectories = includes
                });
                _compiledUtc = started;
                return replacement;
            }
            catch (Exception exception) when (exception is ShaderCompileException or IOException)
            {
                assets.Logger.Error(exception, "Shader hot reload failed for {Shader}. Keeping the previous shader", Location);
                return null;
            }
        }

        var asset = assets.Load<AssetStream, AssetInfo>(
            new AssetInfo { Location = Location + ".snx.shader" });
        using var stream = asset.Stream;
        return ShaderBundle.Read(stream);
    }

    private static List<string> CollectIncludeDirs(string[] sourceRoots)
    {
        var dirs = new List<string>();
        foreach (var root in sourceRoots)
        {
            if (Directory.Exists(root)) dirs.Add(root);
            var shaders = Path.Combine(root, "Assets", "Shaders");
            if (Directory.Exists(shaders)) dirs.Add(shaders);
            var bt = Path.Combine(root, "buildTransitive");
            if (Directory.Exists(bt)) dirs.Add(bt);
            var engineBt = Path.GetFullPath(Path.Combine(root, "..", "Sundex.Engine", "buildTransitive"));
            if (Directory.Exists(engineBt)) dirs.Add(engineBt);
        }
        if (Directory.Exists(AppContext.BaseDirectory)) dirs.Add(AppContext.BaseDirectory);
        return dirs;
    }

    public void Dispose()
    {
        lock (Backing) Backing.Dispose();
    }
}
