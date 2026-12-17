using Serilog;
using Sundex.Engine.AssetManagement.Types.Asset;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Reactive;

namespace Sundex.Engine.AssetManagement.Helpers;

/// <summary>
///     A pool of shaders.
/// </summary>
public class ShaderPool(ILogger logger, AssetProvider assetProvider)
{
    private readonly ILogger _logger = logger.ForContext<ShaderPool>();
    private readonly Dictionary<string, Shader> _namedShaders = new();
    private readonly SemaphoreSlim _preloadLock = new(1, 1);
    private readonly Lock _reloadLock = new();
    private readonly List<(string shaderName, Func<AssetProvider, Shader> createFunction)> _shadersToPreload = [];

    /// <summary>
    ///     Gets or loads a compiled <c>.snx.shader</c> bundle from <paramref name="shaderLocation" />.
    /// </summary>
    public Shader GetOrLoad(string shaderLocation)
    {
        return GetOrLoad(shaderLocation, provider =>
        {
            var asset = provider.Load<AssetStream, AssetInfo>(
                new AssetInfo { Location = shaderLocation + ".snx.shader" });
            using var stream = asset.Stream;
            return new Shader(provider, shaderLocation, ShaderBundle.Read(stream));
        });
    }

    /// <summary>
    ///     Retrieves a cached shader by name if available; otherwise, loads a new instance
    ///     of the shader using the provided function and caches it.
    /// </summary>
    public Shader GetOrLoad(string shaderLocation,
        Func<AssetProvider, Shader> missingFunction)
    {
        if (SundexDevelopment.Enabled)
            _logger.Debug("Searching for shader with name: '{ShaderName}'", shaderLocation);
        var alternativeLookup = _namedShaders.GetAlternateLookup<ReadOnlySpan<char>>();
        if (alternativeLookup.TryGetValue(shaderLocation, out var shader))
            return shader;

        if (SundexDevelopment.Enabled)
            _logger.Debug("Shader with name: '{ShaderName}' not found, invoking load function", shaderLocation);

        var result = missingFunction.Invoke(assetProvider);
        alternativeLookup[shaderLocation] = result;
        return result;
    }

    public void PreloadShader(string shaderName, Func<AssetProvider, Shader> function)
    {
        _preloadLock.Wait();
        try
        {
            _shadersToPreload.Add((shaderName, function));
        }
        finally
        {
            _preloadLock.Release();
        }
    }

    public Shader GetNamedShader(ReadOnlySpan<char> shaderName)
    {
        var alternativeLookup = _namedShaders.GetAlternateLookup<ReadOnlySpan<char>>();
        alternativeLookup.TryGetValue(shaderName, out var shader);
        ArgumentNullException.ThrowIfNull(shader);
        return shader;
    }

    /// <summary>Recompiles changed shaders in the background. Each one is used as soon as it's ready.</summary>
    public void Reload()
    {
        Shader[] shaders = [.. _namedShaders.Values];
        assetProvider.ThreadRunner.RunTask(() =>
        {
            lock (_reloadLock) Parallel.ForEach(shaders, static shader => shader.ReloadShader());
        });
    }

    public void UploadShadersToPreload()
    {
        var lookup = _namedShaders.GetAlternateLookup<ReadOnlySpan<char>>();
        _preloadLock.Wait();

        foreach (var (shaderName, createFunction) in _shadersToPreload)
        {
            if (lookup.ContainsKey(shaderName))
                continue;

            var result = createFunction.Invoke(assetProvider);
            lookup[shaderName] = result;
        }

        _preloadLock.Release();
    }
}
