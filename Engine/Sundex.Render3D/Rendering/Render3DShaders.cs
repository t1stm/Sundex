using System.Reflection;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Render3D;

/// <summary>The renderer's shaders, compiled to bundles at build time and embedded in the assembly.</summary>
internal sealed class Render3DShaders : IDisposable
{
    private readonly List<Shader> _loaded = [];

    public Shader Depth { get; }
    public Shader DepthMesh { get; }
    public Shader Forward { get; }
    public Shader ForwardMesh { get; }
    public Shader Transparent { get; }
    public Shader Sky { get; }
    public Shader SkyLut { get; }
    public Shader Clouds { get; }
    public Shader Cull { get; }
    public Shader CullFinalize { get; }
    public Shader HiZDepth { get; }
    public Shader HiZReduce { get; }
    public Shader Cluster { get; }
    public Shader ParticleSim { get; }
    public Shader ParticleDraw { get; }
    public Shader BloomPrefilter { get; }
    public Shader Kawase { get; }
    public Shader Tonemap { get; }

    public Render3DShaders()
    {
        Depth = Load("depth");
        DepthMesh = Load("depth_mesh");
        Forward = Load("forward");
        ForwardMesh = Load("forward_mesh");
        Transparent = Load("transparent");
        Sky = Load("sky");
        SkyLut = Load("sky_lut");
        Clouds = Load("clouds");
        Cull = Load("cull");
        CullFinalize = Load("cull_finalize");
        HiZDepth = Load("hiz_depth");
        HiZReduce = Load("hiz_reduce");
        Cluster = Load("cluster");
        ParticleSim = Load("particle_sim");
        ParticleDraw = Load("particle_draw");
        BloomPrefilter = Load("bloom_prefilter");
        Tonemap = Load("tonemap");
        // The 2D path's dual Kawase pass, from Sundex.Core.
        Kawase = Load(typeof(Core.Renderable).Assembly, "Sundex.Core.Assets.Shaders.Blur.kawase.sxshader", "kawase");
    }

    /// <summary>Loads one of this assembly's shader bundles by file name.</summary>
    public static Shader LoadOwned(string name) =>
        LoadBundle(typeof(Render3DShaders).Assembly, $"Sundex.Render3D.Assets.Shaders.{name}.sxshader", name);

    private Shader Load(string name) => Track(LoadOwned(name));
    private Shader Load(Assembly assembly, string resource, string name) => Track(LoadBundle(assembly, resource, name));

    private Shader Track(Shader shader)
    {
        _loaded.Add(shader);
        return shader;
    }

    private static Shader LoadBundle(Assembly assembly, string resource, string name)
    {
        using var stream = assembly.GetManifestResourceStream(resource)
                           ?? throw new InvalidOperationException($"Shader bundle '{resource}' isn't embedded in {assembly.GetName().Name}.");
        return new Shader(null, name, ShaderBundle.Read(stream));
    }

    public void Dispose()
    {
        foreach (var shader in _loaded) shader.Dispose();
    }
}
