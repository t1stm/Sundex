namespace Sundex.Engine.Renderer.RayTracing;

/// <summary>Optional hardware opacity micromap (VK_EXT_opacity_micromap) attached to BLAS triangle geometries.</summary>
public sealed class GpuOpacityMicromap : IDisposable
{
    private bool _disposed;

    internal ResourceBacking Backing { get; } = new();
    public ulong SizeBytes { get; internal set; }
    public bool IsDisposed => Volatile.Read(ref _disposed);

    public void Dispose()
    {
        lock (Backing)
        {
            if (_disposed) return;
            _disposed = true;
            Backing.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
