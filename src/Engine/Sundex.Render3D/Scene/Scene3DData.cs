using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>One animated skinned character/prop instance registered with a <see cref="Scene3DData" />.</summary>
public sealed class SkinnedInstanceEntry
{
    private readonly SkinMatrix3x4[] _jointPalette;

    public SkinnedInstanceEntry(
        SkinnedAssetBuffers asset,
        SkinnedInstanceAllocation allocation,
        int[] opaqueInstanceIds)
    {
        Asset = asset;
        DstFirstVertex = allocation.DstFirstVertex;
        VertexCount = allocation.VertexCount;
        SubmeshHandles = new MeshHandle[allocation.Lod0.Length];
        for (var i = 0; i < allocation.Lod0.Length; i++) SubmeshHandles[i] = allocation.Lod0[i].Mesh;
        OpaqueInstanceIds = opaqueInstanceIds;
        _jointPalette = new SkinMatrix3x4[asset.JointCount];
        for (var i = 0; i < _jointPalette.Length; i++) _jointPalette[i] = SkinMatrix3x4.Identity;
        NeedsSkinning = true;
    }

    public SkinnedAssetBuffers Asset { get; }
    public uint DstFirstVertex { get; }
    public uint VertexCount { get; }
    public MeshHandle[] SubmeshHandles { get; }
    public int[] OpaqueInstanceIds { get; }
    public ReadOnlySpan<SkinMatrix3x4> JointPalette => _jointPalette;
    public bool NeedsSkinning { get; set; }
    public bool HasSkinnedOnce { get; internal set; }
    internal bool PrevPositionStale { get; set; }

    /// <summary>Copies the current frame's 3x4 skinning matrices and marks this instance for GPU compute skinning.</summary>
    public void SetJointPalette(ReadOnlySpan<SkinMatrix3x4> matrices)
    {
        var count = Math.Min(matrices.Length, _jointPalette.Length);
        matrices[..count].CopyTo(_jointPalette);
        NeedsSkinning = true;
    }

    /// <summary>Converts row-vector <see cref="Matrix4" /> skin matrices into the compact 3x4 GPU palette.</summary>
    public void SetJointMatrices(ReadOnlySpan<Matrix4> skinMatrices)
    {
        var count = Math.Min(skinMatrices.Length, _jointPalette.Length);
        for (var i = 0; i < count; i++)
            _jointPalette[i] = SkinMatrix3x4.FromMatrix4(in skinMatrices[i]);
        NeedsSkinning = true;
    }

    /// <summary>
    ///     Refits the opaque scene bounding spheres from animated joint model matrices (+ padding radius) so
    ///     frustum and Hi-Z culling never clip animated limbs.
    /// </summary>
    public void UpdateBoundsFromModelMatrices(GpuScene opaqueScene, ReadOnlySpan<Matrix4> modelMatrices, float jointPadding = 0.5f)
    {
        var count = Math.Min(modelMatrices.Length, Asset.JointCount);
        if (count == 0) return;

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (var i = 0; i < count; i++)
        {
            var p = modelMatrices[i].Row3.Xyz;
            min = Vector3.ComponentMin(min, p);
            max = Vector3.ComponentMax(max, p);
        }
        var center = (min + max) * 0.5f;
        var radius = (max - center).Length + MathF.Max(jointPadding, 0.25f);
        foreach (var instId in OpaqueInstanceIds)
            opaqueScene.UpdateBounds(instId, center, radius);
    }

    /// <summary>Updates the world transform of every submesh instance belonging to this skinned character.</summary>
    public void UpdateTransform(GpuScene opaqueScene, in Matrix4 worldTransform)
    {
        foreach (var instId in OpaqueInstanceIds)
            opaqueScene.UpdateTransform(instId, in worldTransform);
    }
}

/// <summary>Everything <see cref="ReferenceRenderer3D" /> draws: meshes, instances, materials, lights, textures and particles.</summary>
public sealed class Scene3DData : IDisposable
{
    public required MeshPool MeshPool { get; init; }
    public required GpuScene OpaqueScene { get; init; }
    public required GpuScene TransparentScene { get; init; }
    public required MaterialTable Materials { get; init; }
    public required LightTable Lights { get; init; }
    public DecalTable Decals { get; init; } = new();
    public ProbeTable Probes { get; init; } = new();
    public required List<GPUTexture> Textures { get; init; }
    public ParticleSystem3D? Particles { get; init; }

    /// <summary>Optional sun horizon for forward and ray-traced direct lighting.</summary>
    public SunShadowHeightMap? SunShadowHeight { get; set; }

    /// <summary>The opaque meshes' levels of detail. Link them before the scene's first frame.</summary>
    public MeshLods Lods { get; init; } = new();

    /// <summary>
    ///     Joins the submeshes of meshes that are loaded from now on, for GPUs without mesh shaders, where every draw counts. Walls that
    ///     are joined have no relief.
    /// </summary>
    public bool MergeSubmeshes
    {
        get;
        set => field = MeshPool.SeparateDepthIndices = value;
    }

    /// <summary>The opaque meshes with height textures.</summary>
    public MeshReliefs Reliefs { get; init; } = new();

    /// <summary>Custom GPU-driven geometry hooks drawn alongside the opaque scene. Disposable entries are disposed with the scene.</summary>
    public List<ICustomGeometry3D> CustomGeometry { get; } = [];

    /// <summary>Shared bind-pose skinned asset buffers owned by this scene and disposed with it.</summary>
    public List<SkinnedAssetBuffers> SkinnedAssets { get; } = [];

    /// <summary>Active skinned mesh instances updated by the GPU compute skinning pass.</summary>
    public List<SkinnedInstanceEntry> SkinnedInstances { get; } = [];

    /// <summary>
    ///     Allocates a dynamic skinned vertex region in <see cref="MeshPool" />, registers every LOD0 submesh
    ///     in <see cref="OpaqueScene" /> (linking extra LODs into <see cref="Lods" />), and tracks the instance
    ///     for GPU compute skinning and RT BLAS refit.
    /// </summary>
    public SkinnedInstanceEntry AddSkinnedInstance(
        SkinnedAssetBuffers asset,
        in Matrix4 worldTransform,
        ReadOnlySpan<uint> materialIndices,
        byte rayMask = 0xFF,
        bool castShadows = true)
    {
        if (!SkinnedAssets.Contains(asset))
            SkinnedAssets.Add(asset);

        var alloc = MeshPool.AllocateSkinnedInstance(asset);
        var instIds = new int[alloc.Lod0.Length];
        for (var i = 0; i < alloc.Lod0.Length; i++)
        {
            var (handle, subMatIdx) = alloc.Lod0[i];
            var matId = (uint)subMatIdx < (uint)materialIndices.Length
                ? materialIndices[subMatIdx]
                : (materialIndices.Length > 0 ? materialIndices[0] : 0u);
            instIds[i] = OpaqueScene.AddInstance(in worldTransform, in handle, matId, rayMask, castShadows);
        }

        // Link extra LODs if present.
        if (alloc.ExtraLods.Length > 0)
        {
            for (var s = 0; s < alloc.Lod0.Length; s++)
            {
                var prevHandle = alloc.Lod0[s].Mesh;
                var minSize = float.MaxValue;
                for (var l = 0; l < alloc.ExtraLods.Length; l++)
                {
                    if (s >= alloc.ExtraLods[l].Submeshes.Length) break;
                    var nextHandle = alloc.ExtraLods[l].Submeshes[s];
                    minSize = MeshLods.ScreenSize(alloc.ExtraLods[l].ScreenError, l, minSize);
                    Lods.Link(prevHandle, nextHandle, minSize);
                    prevHandle = nextHandle;
                }
            }
        }

        var entry = new SkinnedInstanceEntry(asset, alloc, instIds);
        SkinnedInstances.Add(entry);
        return entry;
    }

    public void Dispose()
    {
        foreach (var custom in CustomGeometry)
            (custom as IDisposable)?.Dispose();
        foreach (var asset in SkinnedAssets)
            asset.Dispose();
        SkinnedAssets.Clear();
        SkinnedInstances.Clear();
        OpaqueScene.Dispose();
        TransparentScene.Dispose();
        MeshPool.Dispose();
        Materials.Dispose();
        Lights.Dispose();
        Decals.Dispose();
        Probes.Dispose();
        Particles?.Dispose();
        foreach (var t in Textures) t.Dispose();
    }
}
