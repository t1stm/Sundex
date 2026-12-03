using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>Everything <see cref="ReferenceRenderer3D" /> draws: meshes, instances, materials, lights, textures and particles.</summary>
public sealed class Scene3DData : IDisposable
{
    public required MeshPool MeshPool { get; init; }
    public required GpuScene OpaqueScene { get; init; }
    public required GpuScene TransparentScene { get; init; }
    public required MaterialTable Materials { get; init; }
    public required LightTable Lights { get; init; }
    public required List<GPUTexture> Textures { get; init; }
    public ParticleSystem3D? Particles { get; init; }

    public void Dispose()
    {
        OpaqueScene.Dispose();
        TransparentScene.Dispose();
        MeshPool.Dispose();
        Materials.Dispose();
        Lights.Dispose();
        Particles?.Dispose();
        foreach (var t in Textures) t.Dispose();
    }
}
