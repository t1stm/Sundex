using System.Reflection;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     Draws a running level from a second camera, while the first one goes on undisturbed. The level, its meshes,
///     materials, textures and lights are the runtime's own. The ground, trees, grass and image history around the camera
///     are the view's, so it costs GPU memory for as long as it's there. Call it from the render thread.
/// </summary>
// ponytail: one view for a level at a time, since it reads the level's changes as reader 1. Hand out reader numbers for more.
public sealed class LevelView : IDisposable
{
    private readonly LevelRuntime _runtime;
    private readonly ReferenceRenderer3D _source;
    private readonly ReferenceRenderer3D _renderer;
    private readonly World _world;
    private readonly Scene3DData _scene;
    private Level _level;
    private bool _hadExposureOverride;
    private float _savedExposure;

    /// <summary>Draws with the settings that <paramref name="source" /> has at each frame.</summary>
    public LevelView(IGraphicsDevice device, ShaderPool shaders, LevelRuntime runtime, ReferenceRenderer3D source)
    {
        (_runtime, _source, _level) = (runtime, source, runtime.Level);
        _renderer = LandscapeRenderer.Create(device, source);
        _renderer.Logger = source.Logger;
        _world = new World(_level, runtime.VistaFeatures) { ViewIndex = 1 };
        var own = _world.CreateSceneData(device, shaders);
        if (_world.GpuTerrain is { } terrain) terrain.LevelGpu.MaterialTextureResolver = runtime.ResolveMaterialTextures;
        if (_world.GpuRoads is { } roads) roads.MaterialTextureResolver = runtime.ResolveMaterialTextures;

        var shared = runtime.Scene;
        _scene = new Scene3DData
        {
            MeshPool = shared.MeshPool,
            OpaqueScene = shared.OpaqueScene,
            TransparentScene = shared.TransparentScene,
            Materials = shared.Materials,
            Lights = shared.Lights,
            Decals = shared.Decals,
            Probes = shared.Probes,
            Textures = shared.Textures,
            Particles = shared.Particles,
            Lods = shared.Lods,
            Reliefs = shared.Reliefs
        };
        _scene.CustomGeometry.AddRange(own.CustomGeometry);
        own.CustomGeometry.Clear();
        own.Dispose();
    }

    /// <summary>What the view draws besides the level, such as debug lines. Disposed with the view.</summary>
    public List<ICustomGeometry3D> CustomGeometry => _scene.CustomGeometry;

    public ReferenceRenderer3D Renderer => _renderer;

    /// <summary>Forgets the image history and cached light, for a camera that jumped or a level that changed meanwhile.</summary>
    public void ResetHistory()
    {
        _renderer.ResetTemporalHistory();
        _renderer.RtCache?.RequestClear();
    }

    /// <summary>
    ///     Draws one frame. <paramref name="tune" /> changes the renderer's settings for it after they're copied from the
    ///     source renderer.
    /// </summary>
    public void Render(ICommandList commands, PerspectiveCamera camera, GPUTexture target, float dt,
        Action<ReferenceRenderer3D>? tune = null, float exposureStops = 0f)
    {
        if (!ReferenceEquals(_level, _runtime.Level))
        {
            _level.ForgetSecondView();
            _level = _runtime.Level;
            _world.SetLevel(_level);
            _renderer.ResetTemporalHistory();
        }
        CopySettings(_runtime.World, _world);
        if (_runtime.World.WindField is { } from && _world.WindField is { } to) CopySettings(from, to);
        CopySettings(_source, _renderer);
        CopySettings(_source.Atmosphere, _renderer.Atmosphere);
        // The source's is that of the volume its camera is in.
        _renderer.Exposure = MathF.Pow(2f, Math.Clamp(_level.Environment.ExposureEv, -8f, 8f));
        tune?.Invoke(_renderer);

        _world.Roads.Sync(_level);
        _world.BeginVistaFrame(_runtime.VistaFeatures, camera.Position);
        // The horizon belongs to the scene, so the runtime's own isn't touched.
        _runtime.PrepareCamera(camera.Position, _world, _renderer, _scene, ref _hadExposureOverride, ref _savedExposure);
        // On top of what a volume there sets.
        _renderer.Exposure *= MathF.Pow(2f, exposureStops);
        _renderer.RenderFrame(commands, _scene, camera, target.Width, target.Height, dt, target);
    }

    public void Dispose()
    {
        _level.ForgetSecondView();
        foreach (var custom in _scene.CustomGeometry) (custom as IDisposable)?.Dispose();
        _renderer.Dispose();
    }

    private static void CopySettings<T>(T from, T to) where T : class
    {
        foreach (var property in Settings<T>.All) property.SetValue(to, property.GetValue(from));
    }

    private static class Settings<T>
    {
        // Every property that others can set is a setting, so new ones are copied too.
        public static readonly PropertyInfo[] All = [.. typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetMethod is { IsPublic: true } && p.SetMethod is { IsPublic: true })];
    }
}
