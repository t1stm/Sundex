using Sundex.Engine.AssetManagement;
using Sundex.Engine.AssetManagement.Types.Asset;
using Sundex.Reactive;

namespace Sundex.Engine.Renderer.Shaders;

public sealed class Shader(AssetProvider? assetProvider, string location, ShaderBundle bundle)
    : IDisposable
{
    internal ResourceBacking Backing { get; } = new();

    public static Shader Dummy { get; } = new(null, string.Empty, ShaderBundle.Empty);

    public string Location { get; } = location;
    public ShaderBundle Bundle { get; private set; } = bundle;
    public ShaderReflection Reflection => Bundle.Reflection;
    public int Version { get; private set; }

    public void ReloadShader()
    {
        if (assetProvider is null || string.IsNullOrEmpty(Location)) return;

        lock (Backing)
        {
            Backing.ThrowIfDisposed();

            if (SundexDevelopment.Enabled &&
                AssetLoader.FindInSourceRoots(Location + ".slang", assetProvider.SourceRoots) is { } sourcePath)
            {
                try
                {
                    var includes = CollectIncludeDirs(assetProvider.SourceRoots);
                    var replacement = ShaderBundleCompiler.Compile(sourcePath, new ShaderCompileOptions
                    {
                        IncludeDirectories = includes
                    });
                    Bundle = replacement;
                    Version++;
                    return;
                }
                catch (ShaderCompileException exception)
                {
                    assetProvider.Logger.Error(exception, "Shader hot reload failed for {Shader}. Keeping the previous shader", Location);
                    return;
                }
            }

            var asset = assetProvider.Load<AssetStream, AssetInfo>(
                new AssetInfo { Location = Location + ".sxshader" });
            using var stream = asset.Stream;
            Bundle = ShaderBundle.Read(stream);
            Version++;
        }
    }

    private static List<string> CollectIncludeDirs(string[] sourceRoots)
    {
        var dirs = new List<string>();
        foreach (var root in sourceRoots)
        {
            if (Directory.Exists(root)) dirs.Add(root);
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
