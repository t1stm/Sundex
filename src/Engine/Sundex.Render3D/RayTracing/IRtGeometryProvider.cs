using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.RayTracing;

namespace Sundex.Render3D;

/// <summary>Per-frame BLAS build budget shared across <see cref="RtSceneManager" /> and all <see cref="IRtGeometryProvider" />s.</summary>
public struct RtBuildBudget
{
    public int MaxBlasBuildsPerFrame;
    public ulong MaxScratchBytesPerFrame;
    public int BuildsUsed;
    public ulong ScratchBytesUsed;

    public RtBuildBudget(int maxBlasBuildsPerFrame = 4, ulong maxScratchBytesPerFrame = 8UL * 1024UL * 1024UL)
    {
        MaxBlasBuildsPerFrame = maxBlasBuildsPerFrame;
        MaxScratchBytesPerFrame = maxScratchBytesPerFrame;
    }

    public readonly int RemainingBuilds => Math.Max(0, MaxBlasBuildsPerFrame - BuildsUsed);

    public readonly ulong RemainingScratchBytes =>
        MaxScratchBytesPerFrame > ScratchBytesUsed ? MaxScratchBytesPerFrame - ScratchBytesUsed : 0UL;

    /// <summary>
    ///     Returns true if another BLAS build fits inside this frame's budget.
    ///     Always allows the first build of the frame when <see cref="BuildsUsed" /> is 0 and
    ///     <see cref="MaxBlasBuildsPerFrame" /> &gt; 0 so a large mesh never starves.
    /// </summary>
    public readonly bool CanBuild(ulong estimatedScratchBytes = 0)
    {
        if (BuildsUsed >= MaxBlasBuildsPerFrame) return false;
        if (BuildsUsed > 0 && ScratchBytesUsed + estimatedScratchBytes > MaxScratchBytesPerFrame) return false;
        return true;
    }

    public void RecordBuild(ulong estimatedScratchBytes = 0)
    {
        BuildsUsed++;
        ScratchBytesUsed += estimatedScratchBytes;
    }
}

/// <summary>
///     Collects per-frame TLAS instances and matching <see cref="RtGeometryRecord" /> entries while enforcing the global
///     indexing invariant: <c>q.CommittedInstanceID() + q.CommittedGeometryIndex()</c> always indexes the exact record.
/// </summary>
public sealed class RtInstanceCollector
{
    private const uint MaxCustomIndex = 0x00FF_FFFFu;

    private readonly List<TlasInstanceData> _instances = [];
    private readonly List<TlasInstanceData> _lightInstances = [];
    private readonly List<RtGeometryRecord> _records = [];

    public int InstanceCount => _instances.Count;
    public int RecordCount => _records.Count;

    /// <summary>The instances that bounced light sees.</summary>
    public ReadOnlySpan<TlasInstanceData> Instances => CollectionsMarshal.AsSpan(_instances);

    /// <summary>The instances that the point and spot lights' shadow rays see.</summary>
    public ReadOnlySpan<TlasInstanceData> LightInstances => CollectionsMarshal.AsSpan(_lightInstances);

    public ReadOnlySpan<RtGeometryRecord> Records => CollectionsMarshal.AsSpan(_records);

    public void Clear()
    {
        _instances.Clear();
        _lightInstances.Clear();
        _records.Clear();
    }

    /// <summary>Appends a single-geometry TLAS instance and its corresponding <see cref="RtGeometryRecord" />.</summary>
    public void AddInstance(TlasInstanceData instance, in RtGeometryRecord record, Vector2 lightLean = default,
        bool includeInLightTlas = true)
    {
        ReadOnlySpan<RtGeometryRecord> single = MemoryMarshal.CreateReadOnlySpan(in record, 1);
        AddInstance(instance, single, lightLean, includeInLightTlas);
    }

    /// <summary>
    ///     Appends a TLAS instance and its <paramref name="records" /> (one per BLAS geometry index).
    ///     Overwrites the low 24-bit <c>customIndex</c> on <paramref name="instance" /> with the base record index while
    ///     preserving its high 8-bit ray mask, which also decides whether bounced light, the lights' shadow rays or both see it.
    ///     <paramref name="lightLean" /> is how far the lights' shadow rays see it lean along x and z, per meter of height.
    ///     Bounced light keeps it upright, as its cache would pulse along with a swaying scene.
    /// </summary>
    public void AddInstance(TlasInstanceData instance, ReadOnlySpan<RtGeometryRecord> records, Vector2 lightLean = default,
        bool includeInLightTlas = true)
    {
        if (records.IsEmpty)
            throw new ArgumentException("At least one RtGeometryRecord is required per TLAS instance.", nameof(records));
        if (instance.BlasDeviceAddress == 0)
            throw new ArgumentException("TLAS instance must reference a built BLAS with a non-zero device address.", nameof(instance));

        var recordBase = (uint)_records.Count;
        if (recordBase > MaxCustomIndex || recordBase + (uint)records.Length - 1u > MaxCustomIndex)
            throw new InvalidOperationException("RtGeometryRecord count exceeds the 24-bit Vulkan instanceCustomIndex limit.");

        var mask = (byte)(instance.CustomIndexAndMask >> 24);
        instance.CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(recordBase, mask);

        if ((mask & RtRayMask.Bounces) != 0) _instances.Add(instance);
        if (includeInLightTlas && (mask & RtRayMask.LightShadows) != 0)
        {
            instance.Row0 += lightLean.X * (instance.Row1 with { W = 0f });
            instance.Row2 += lightLean.Y * (instance.Row1 with { W = 0f });
            _lightInstances.Add(instance);
        }
        foreach (ref readonly var rec in records)
            _records.Add(rec);
    }
}

/// <summary>
///     Optional interface implemented by <see cref="ICustomGeometry3D" /> producers that participate in ray tracing.
///     Existing <see cref="ICustomGeometry3D" /> implementations require zero changes unless they opt in.
/// </summary>
public interface IRtGeometryProvider
{
    /// <summary>Builds or updates BLASes up to <paramref name="budget" /> before TLAS assembly.</summary>
    void PrepareRtGeometry(ICommandList commands, in Render3DContext context, ref RtBuildBudget budget);

    /// <summary>Appends active TLAS instances and matching <see cref="RtGeometryRecord" /> entries for this frame.</summary>
    void CollectRtInstances(in Render3DContext context, RtInstanceCollector collector);
}
