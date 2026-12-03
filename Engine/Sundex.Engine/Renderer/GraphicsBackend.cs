using OpenTK.Windowing.Desktop;
using Serilog;

namespace Sundex.Engine.Renderer;

[Flags]
public enum DeviceRequirements
{
    None = 0,
    Renderer3D = 1,
    MeshShaders = 2,
    RayQuery = 4,
    AsyncCompute = 8
}

/// <summary>
///     A graphics API that a <see cref="Game" /> window can run on. Backend packages provide these, and an app
///     lists them in order of preference.
/// </summary>
public abstract class GraphicsBackend
{
    /// <summary>The environment variable that forces a backend by its <see cref="Name" />.</summary>
    public const string ForceVariable = "SUNDEX_RENDER_BACKEND";

    public abstract string Name { get; }

    /// <summary>Whether this machine can run the backend, checked before the game's window opens.</summary>
    public abstract bool Probe(out string reason);

    /// <summary>Sets the window's client API, version and context flags before it opens.</summary>
    public abstract void ConfigureWindow(NativeWindowSettings settings);

    /// <summary>Creates the device for an open window, on the window's thread.</summary>
    public abstract IGraphicsDevice CreateDevice(NativeWindow window, ILogger logger);

    /// <summary>
    ///     Picks the backend the window opens with: the one <paramref name="forced" /> names, otherwise the first
    ///     that passes its probe. The last one isn't probed, since nothing is left to fall back to.
    /// </summary>
    internal static GraphicsBackend Select(IReadOnlyList<GraphicsBackend> backends, string? forced, ILogger logger)
    {
        if (backends.Count == 0)
            throw new ArgumentException("List at least one graphics backend.", nameof(backends));

        var chosen = string.IsNullOrEmpty(forced) ? FirstSupported(backends, logger) : Named(backends, forced);
        logger.Information("Graphics backend: {Backend}", chosen.Name);
        return chosen;
    }

    private static GraphicsBackend FirstSupported(IReadOnlyList<GraphicsBackend> backends, ILogger logger)
    {
        for (var index = 0; index < backends.Count - 1; index++)
        {
            var backend = backends[index];
            if (backend.Probe(out var reason)) return backend;
            logger.Warning("Skipping the {Backend} graphics backend: {Reason}", backend.Name, reason);
        }

        return backends[^1];
    }

    private static GraphicsBackend Named(IReadOnlyList<GraphicsBackend> backends, string name)
    {
        foreach (var backend in backends)
            if (string.Equals(backend.Name, name, StringComparison.OrdinalIgnoreCase))
                return backend;

        throw new ArgumentException(
            $"{ForceVariable} is '{name}', but the app lists only {string.Join(", ", backends.Select(backend => backend.Name))}.");
    }
}
