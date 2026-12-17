namespace Sundex.Engine.Renderer.RayTracing;

/// <summary>A bottom-level (BLAS) or top-level (TLAS) ray-tracing acceleration structure.</summary>
public sealed class GpuAccelerationStructure : IDisposable
{
    private bool _disposed;

    public GpuAccelerationStructure(bool topLevel) => IsTopLevel = topLevel;

    internal ResourceBacking Backing { get; } = new();
    public bool IsTopLevel { get; }
    public ulong DeviceAddress { get; internal set; }
    public ulong SizeBytes { get; internal set; }
    public ulong CompactedSizeBytes { get; internal set; }
    public bool IsCompacted { get; internal set; }
    public bool IsDisposed => Volatile.Read(ref _disposed);

    public void Dispose()
    {
        lock (Backing)
        {
            if (_disposed) return;
            _disposed = true;
            DeviceAddress = 0;
            Backing.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
