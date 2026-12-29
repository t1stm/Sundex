using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Backends.Vulkan.RayTracing;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Shaders;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    private const VkPipelineStageFlagBits2 AsStages =
        VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr;

    private bool _hasPendingAsWrite;

    internal void MarkAccelerationStructureWritten() => _hasPendingAsWrite = true;

    public void BuildBlas(
        GpuAccelerationStructure blas,
        ReadOnlySpan<BlasTriangleGeometry> geometries,
        AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace,
        bool update = false)
    {
        RequireOutsidePass();
        RequireAccelerationStructureSupport();
        ArgumentNullException.ThrowIfNull(blas);
        if (blas.IsTopLevel)
            throw new ArgumentException("BuildBlas requires a bottom-level acceleration structure.", nameof(blas));
        if (geometries.IsEmpty)
            throw new ArgumentException("At least one triangle geometry is required to build a BLAS.", nameof(geometries));

        var count = geometries.Length;
        var vkGeoms = new VkAccelerationStructureGeometryKHR[count];
        var maxPrims = new uint[count];
        var ranges = new VkAccelerationStructureBuildRangeInfoKHR[count];
        VkAccelerationStructureTrianglesOpacityMicromapEXT[]? ommLinks = null;

        for (var i = 0; i < count; i++)
        {
            ref readonly var g = ref geometries[i];
            ArgumentNullException.ThrowIfNull(g.VertexBuffer);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(g.VertexStride);
            ArgumentOutOfRangeException.ThrowIfNegative(g.MaxVertexIndex);
            ArgumentOutOfRangeException.ThrowIfNegative(g.PrimitiveCount);

            var vRes = PrepareBuffer(g.VertexBuffer, BufferUsage.AccelerationStructureBuildInput);
            if (vRes.ActiveDeviceAddress == 0)
                throw new InvalidOperationException("BLAS vertex buffer does not have a valid GPU device address.");
            EnsureBufferReadable(vRes,
                VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
                VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr | VkAccessFlagBits2.Access2ShaderReadBit);

            ulong indexAddr = 0;
            var indexType = VkIndexType.IndexTypeNoneKhr;
            if (g.IndexBuffer is not null)
            {
                var iRes = PrepareBuffer(g.IndexBuffer, BufferUsage.AccelerationStructureBuildInput);
                if (iRes.ActiveDeviceAddress == 0)
                    throw new InvalidOperationException("BLAS index buffer does not have a valid GPU device address.");
                EnsureBufferReadable(iRes,
                    VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
                    VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr | VkAccessFlagBits2.Access2ShaderReadBit);
                indexAddr = iRes.ActiveDeviceAddress + g.IndexByteOffset;
                indexType = g.Index16 ? VkIndexType.IndexTypeUint16 : VkIndexType.IndexTypeUint32;
            }

            ulong transformAddr = 0;
            if (g.TransformBuffer is not null)
            {
                var tRes = PrepareBuffer(g.TransformBuffer, BufferUsage.AccelerationStructureBuildInput);
                if (tRes.ActiveDeviceAddress == 0)
                    throw new InvalidOperationException("BLAS transform buffer does not have a valid GPU device address.");
                EnsureBufferReadable(tRes,
                    VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
                    VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr | VkAccessFlagBits2.Access2ShaderReadBit);
                transformAddr = tRes.ActiveDeviceAddress + g.TransformByteOffset;
            }

            if (g.OpacityMicromap is not null && device.OpacityMicromapEnabled)
            {
                VkOpacityMicromapResource? ommRes;
                lock (g.OpacityMicromap.Backing)
                    ommRes = g.OpacityMicromap.Backing.Get<VkOpacityMicromapResource>(device);

                if (ommRes is not null && ommRes.Handle != VkMicromapEXT.Zero)
                {
                    ulong ommIdxAddr = 0;
                    var ommIdxType = VkIndexType.IndexTypeNoneKhr;
                    ulong ommIdxStride = 0;
                    if (g.MicromapIndexBuffer is not null)
                    {
                        var mRes = PrepareBuffer(g.MicromapIndexBuffer, BufferUsage.AccelerationStructureBuildInput);
                        EnsureBufferReadable(mRes,
                            VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
                            VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr | VkAccessFlagBits2.Access2ShaderReadBit);
                        ommIdxAddr = mRes.ActiveDeviceAddress + g.MicromapIndexOffset;
                        ommIdxType = g.MicromapIndex16 ? VkIndexType.IndexTypeUint16 : VkIndexType.IndexTypeUint32;
                        ommIdxStride = g.MicromapIndex16 ? 2UL : 4UL;
                    }

                    ommLinks ??= new VkAccelerationStructureTrianglesOpacityMicromapEXT[count];
                    ommLinks[i] = new VkAccelerationStructureTrianglesOpacityMicromapEXT
                    {
                        sType = VkStructureType.StructureTypeAccelerationStructureTrianglesOpacityMicromapExt,
                        indexType = ommIdxType,
                        indexBuffer = new VkDeviceOrHostAddressConstKHR { deviceAddress = ommIdxAddr },
                        indexStride = ommIdxStride,
                        micromap = ommRes.Handle
                    };
                }
            }

            var vertexFormat = g.VertexFormat == BlasVertexFormat.Snorm16x4
                ? VkFormat.FormatR16g16b16a16Snorm
                : VkFormat.FormatR32g32b32Sfloat;

            var triangles = new VkAccelerationStructureGeometryTrianglesDataKHR
            {
                sType = VkStructureType.StructureTypeAccelerationStructureGeometryTrianglesDataKhr,
                vertexFormat = vertexFormat,
                vertexData = new VkDeviceOrHostAddressConstKHR { deviceAddress = vRes.ActiveDeviceAddress + g.VertexByteOffset },
                vertexStride = (ulong)g.VertexStride,
                maxVertex = (uint)g.MaxVertexIndex,
                indexType = indexType,
                indexData = new VkDeviceOrHostAddressConstKHR { deviceAddress = indexAddr },
                transformData = new VkDeviceOrHostAddressConstKHR { deviceAddress = transformAddr }
            };

            vkGeoms[i] = new VkAccelerationStructureGeometryKHR
            {
                sType = VkStructureType.StructureTypeAccelerationStructureGeometryKhr,
                geometryType = VkGeometryTypeKHR.GeometryTypeTrianglesKhr,
                flags = g.Opaque ? VkGeometryFlagBitsKHR.GeometryOpaqueBitKhr : 0,
                geometry = new VkAccelerationStructureGeometryDataKHR { triangles = triangles }
            };

            maxPrims[i] = (uint)g.PrimitiveCount;
            ranges[i] = new VkAccelerationStructureBuildRangeInfoKHR
            {
                primitiveCount = (uint)g.PrimitiveCount,
                primitiveOffset = 0,
                firstVertex = 0,
                transformOffset = 0
            };
        }

        if (device.BlasCompactor is null)
            flags &= ~AccelerationStructureFlags.AllowCompaction;

        var rt = device.RayTracing!;
        fixed (VkAccelerationStructureGeometryKHR* pGeoms = vkGeoms)
        fixed (uint* pMaxPrims = maxPrims)
        fixed (VkAccelerationStructureBuildRangeInfoKHR* pRanges = ranges)
        fixed (VkAccelerationStructureTrianglesOpacityMicromapEXT* pOmms = ommLinks)
        {
            if (pOmms != null)
            {
                for (var i = 0; i < count; i++)
                {
                    if (pOmms[i].sType == VkStructureType.StructureTypeAccelerationStructureTrianglesOpacityMicromapExt)
                        pGeoms[i].geometry.triangles.pNext = &pOmms[i];
                }
            }

            var buildInfo = new VkAccelerationStructureBuildGeometryInfoKHR
            {
                sType = VkStructureType.StructureTypeAccelerationStructureBuildGeometryInfoKhr,
                type = VkAccelerationStructureTypeKHR.AccelerationStructureTypeBottomLevelKhr,
                flags = MapBuildFlags(flags),
                mode = VkBuildAccelerationStructureModeKHR.BuildAccelerationStructureModeBuildKhr,
                geometryCount = (uint)count,
                pGeometries = pGeoms
            };

            var sizeInfo = new VkAccelerationStructureBuildSizesInfoKHR
            {
                sType = VkStructureType.StructureTypeAccelerationStructureBuildSizesInfoKhr
            };
            rt.GetBuildSizes(device.Device, VkAccelerationStructureBuildTypeKHR.AccelerationStructureBuildTypeDeviceKhr,
                &buildInfo, pMaxPrims, &sizeInfo);

            VkAccelerationStructureResource asRes;
            bool doUpdate;
            bool wasBuilt;
            lock (blas.Backing)
            {
                asRes = blas.Backing.Get<VkAccelerationStructureResource>(device)
                        ?? blas.Backing.Set(device, new VkAccelerationStructureResource(device, isTopLevel: false));

                wasBuilt = asRes.HasBeenBuilt;
                doUpdate = update
                           && wasBuilt
                           && !asRes.IsCompacted
                           && asRes.Handle != VkAccelerationStructureKHR.Zero
                           && asRes.SizeBytes >= sizeInfo.accelerationStructureSize
                           && asRes.BuildFlags.HasFlag(AccelerationStructureFlags.AllowUpdate)
                           && flags.HasFlag(AccelerationStructureFlags.AllowUpdate);

                if (!doUpdate)
                    asRes.EnsureAllocated(sizeInfo.accelerationStructureSize, forceReallocate: wasBuilt);

                asRes.BuildFlags = flags;
                asRes.MarkBuilt();
                blas.DeviceAddress = asRes.DeviceAddress;
                blas.SizeBytes = asRes.SizeBytes;
                blas.IsCompacted = asRes.IsCompacted;
                if (!asRes.IsCompacted) blas.CompactedSizeBytes = 0;
            }

            if ((doUpdate || wasBuilt) && _hasPendingAsWrite)
                EmitAsBuildToAsBuildBarrier();

            var requiredScratch = doUpdate ? sizeInfo.updateScratchSize : sizeInfo.buildScratchSize;
            var scratchAddr = device.AsScratchPool!.Allocate(MainCommandBuffer, requiredScratch);
            buildInfo.mode = doUpdate
                ? VkBuildAccelerationStructureModeKHR.BuildAccelerationStructureModeUpdateKhr
                : VkBuildAccelerationStructureModeKHR.BuildAccelerationStructureModeBuildKhr;
            buildInfo.srcAccelerationStructure = doUpdate ? asRes.Handle : VkAccelerationStructureKHR.Zero;
            buildInfo.dstAccelerationStructure = asRes.Handle;
            buildInfo.scratchData = new VkDeviceOrHostAddressKHR { deviceAddress = scratchAddr };

            var pRangePtr = pRanges;
            rt.CmdBuildAccelerationStructures(MainCommandBuffer, 1, &buildInfo, &pRangePtr);
            _hasPendingAsWrite = true;
        }
    }

    public void RequestBlasCompaction(GpuAccelerationStructure blas)
    {
        RequireOutsidePass();
        RequireAccelerationStructureSupport();
        ArgumentNullException.ThrowIfNull(blas);
        if (device.BlasCompactor is null) return;
        device.BlasCompactor.RequestCompaction(this, blas);
    }

    public void CompactPendingBlases()
    {
        RequireOutsidePass();
        if (!device.SupportsAccelerationStructure || device.BlasCompactor is null) return;
        device.BlasCompactor.CompactPending(this);
    }

    public void BuildTlas(
        GpuAccelerationStructure tlas,
        GpuBuffer instanceBuffer,
        int instanceCount,
        AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace,
        bool update = false)
    {
        RequireOutsidePass();
        RequireAccelerationStructureSupport();
        ArgumentNullException.ThrowIfNull(tlas);
        ArgumentNullException.ThrowIfNull(instanceBuffer);
        if (!tlas.IsTopLevel)
            throw new ArgumentException("BuildTlas requires a top-level acceleration structure.", nameof(tlas));
        ArgumentOutOfRangeException.ThrowIfNegative(instanceCount);

        var instRes = PrepareBuffer(instanceBuffer, BufferUsage.AccelerationStructureBuildInput);
        if (instRes.ActiveDeviceAddress == 0)
            throw new InvalidOperationException("TLAS instance buffer does not have a valid GPU device address.");

        EnsureBufferReadable(instRes,
            VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
            VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr | VkAccessFlagBits2.Access2ShaderReadBit);

        var instancesData = new VkAccelerationStructureGeometryInstancesDataKHR
        {
            sType = VkStructureType.StructureTypeAccelerationStructureGeometryInstancesDataKhr,
            arrayOfPointers = 0,
            data = new VkDeviceOrHostAddressConstKHR { deviceAddress = instRes.ActiveDeviceAddress }
        };

        var geometry = new VkAccelerationStructureGeometryKHR
        {
            sType = VkStructureType.StructureTypeAccelerationStructureGeometryKhr,
            geometryType = VkGeometryTypeKHR.GeometryTypeInstancesKhr,
            geometry = new VkAccelerationStructureGeometryDataKHR { instances = instancesData }
        };

        var primCount = (uint)instanceCount;
        var buildFlags = MapBuildFlags(flags);
        var buildInfo = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            sType = VkStructureType.StructureTypeAccelerationStructureBuildGeometryInfoKhr,
            type = VkAccelerationStructureTypeKHR.AccelerationStructureTypeTopLevelKhr,
            flags = buildFlags,
            mode = VkBuildAccelerationStructureModeKHR.BuildAccelerationStructureModeBuildKhr,
            geometryCount = 1,
            pGeometries = &geometry
        };

        var sizeInfo = new VkAccelerationStructureBuildSizesInfoKHR
        {
            sType = VkStructureType.StructureTypeAccelerationStructureBuildSizesInfoKhr
        };
        var rt = device.RayTracing!;
        rt.GetBuildSizes(device.Device, VkAccelerationStructureBuildTypeKHR.AccelerationStructureBuildTypeDeviceKhr,
            &buildInfo, &primCount, &sizeInfo);

        VkAccelerationStructureResource asRes;
        VkAccelerationStructureKHR srcHandle;
        VkAccelerationStructureKHR dstHandle;
        bool doUpdate;
        bool needAsBarrier;
        lock (tlas.Backing)
        {
            asRes = tlas.Backing.Get<VkAccelerationStructureResource>(device)
                    ?? tlas.Backing.Set(device, new VkAccelerationStructureResource(device, isTopLevel: true));

            srcHandle = asRes.Handle;
            doUpdate = update
                       && instanceCount > 0
                       && asRes.HasBeenBuilt
                       && srcHandle != VkAccelerationStructureKHR.Zero
                       && asRes.BuildFlags == flags
                       && flags.HasFlag(AccelerationStructureFlags.AllowUpdate)
                       && asRes.LastInstanceCount == instanceCount;

            // Rotate to the next free per-frame TLAS slot so updates never overwrite a slot that an in-flight frame
            // is still tracing rays against.
            asRes.EnsureAllocated(sizeInfo.accelerationStructureSize);
            dstHandle = asRes.Handle;
            if (doUpdate && (dstHandle == srcHandle || asRes.SizeBytes < sizeInfo.accelerationStructureSize))
                doUpdate = false;

            needAsBarrier = _hasPendingAsWrite
                            || doUpdate
                            || asRes.LastUpdateFrame >= device.FrameCounter - VkGraphicsDevice.FramesInFlight;
            if (doUpdate)
                asRes.LastUpdateFrame = device.FrameCounter;

            asRes.BuildFlags = flags;
            asRes.LastInstanceCount = instanceCount;
            asRes.HasBeenBuilt = true;
            tlas.DeviceAddress = asRes.DeviceAddress;
            tlas.SizeBytes = asRes.SizeBytes;
        }

        // Synchronize any preceding BLAS builds/compactions, prior TLAS writes, or cross-frame TLAS update reads/writes.
        if (needAsBarrier)
            EmitAsBuildToAsBuildBarrier();

        var requiredScratch = doUpdate ? sizeInfo.updateScratchSize : sizeInfo.buildScratchSize;
        var scratchAddr = device.AsScratchPool!.Allocate(MainCommandBuffer, requiredScratch);

        buildInfo.mode = doUpdate
            ? VkBuildAccelerationStructureModeKHR.BuildAccelerationStructureModeUpdateKhr
            : VkBuildAccelerationStructureModeKHR.BuildAccelerationStructureModeBuildKhr;
        buildInfo.srcAccelerationStructure = doUpdate ? srcHandle : VkAccelerationStructureKHR.Zero;
        buildInfo.dstAccelerationStructure = dstHandle;
        buildInfo.scratchData = new VkDeviceOrHostAddressKHR { deviceAddress = scratchAddr };

        var range = new VkAccelerationStructureBuildRangeInfoKHR
        {
            primitiveCount = primCount,
            primitiveOffset = 0,
            firstVertex = 0,
            transformOffset = 0
        };
        var pRange = &range;
        rt.CmdBuildAccelerationStructures(MainCommandBuffer, 1, &buildInfo, &pRange);
        _hasPendingAsWrite = true;
    }

    public void SetAccelerationStructure(int binding, GpuAccelerationStructure tlas)
    {
        RequireAccelerationStructureSupport();
        ArgumentNullException.ThrowIfNull(tlas);
        ValidateBinding(binding, ShaderBindingType.AccelerationStructure);

        VkAccelerationStructureKHR handle;
        lock (tlas.Backing)
        {
            var res = tlas.Backing.Get<VkAccelerationStructureResource>(device);
            if (res is null || res.Handle == VkAccelerationStructureKHR.Zero || !res.HasBeenBuilt)
                throw new InvalidOperationException("Acceleration structure must be built before binding.");
            res.MarkUsed();
            handle = res.Handle;
        }

        _accelerationStructures[binding] = handle;
        _computeDescriptorsDirty = true;
        _descriptorsDirty = true;
    }

    public void EmitAccelerationStructureBarrier()
    {
        RequireOutsidePass();
        if (!device.SupportsAccelerationStructure) return;

        var barrier = new VkMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeMemoryBarrier2,
            srcStageMask = AsStages,
            srcAccessMask = VkAccessFlagBits2.Access2AccelerationStructureWriteBitKhr,
            dstStageMask = AsStages
                           | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit
                           | VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit,
            dstAccessMask = VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr
                            | VkAccessFlagBits2.Access2AccelerationStructureWriteBitKhr
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            memoryBarrierCount = 1,
            pMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(MainCommandBuffer, &dep);
        _hasPendingAsWrite = false;
    }

    internal void EmitAsToComputeBarrierIfNeeded()
    {
        if (!_hasPendingAsWrite || !device.SupportsAccelerationStructure) return;

        var barrier = new VkMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeMemoryBarrier2,
            srcStageMask = AsStages,
            srcAccessMask = VkAccessFlagBits2.Access2AccelerationStructureWriteBitKhr,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit
                           | VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit,
            dstAccessMask = VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            memoryBarrierCount = 1,
            pMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(MainCommandBuffer, &dep);
        _hasPendingAsWrite = false;
    }

    private void EmitAsBuildToAsBuildBarrier()
    {
        var barrier = new VkMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeMemoryBarrier2,
            srcStageMask = AsStages,
            srcAccessMask = VkAccessFlagBits2.Access2AccelerationStructureWriteBitKhr,
            dstStageMask = AsStages,
            dstAccessMask = VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr
                            | VkAccessFlagBits2.Access2AccelerationStructureWriteBitKhr
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            memoryBarrierCount = 1,
            pMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(MainCommandBuffer, &dep);
    }

    private void RequireAccelerationStructureSupport()
    {
        if (!device.SupportsAccelerationStructure || device.RayTracing is null)
            throw new NotSupportedException("Acceleration structures are not enabled on this Vulkan device.");
    }

    private static VkBuildAccelerationStructureFlagBitsKHR MapBuildFlags(AccelerationStructureFlags flags)
    {
        VkBuildAccelerationStructureFlagBitsKHR vkFlags = 0;
        if (flags.HasFlag(AccelerationStructureFlags.PreferFastTrace))
            vkFlags |= VkBuildAccelerationStructureFlagBitsKHR.BuildAccelerationStructurePreferFastTraceBitKhr;
        if (flags.HasFlag(AccelerationStructureFlags.PreferFastBuild))
            vkFlags |= VkBuildAccelerationStructureFlagBitsKHR.BuildAccelerationStructurePreferFastBuildBitKhr;
        if (flags.HasFlag(AccelerationStructureFlags.AllowUpdate))
            vkFlags |= VkBuildAccelerationStructureFlagBitsKHR.BuildAccelerationStructureAllowUpdateBitKhr;
        if (flags.HasFlag(AccelerationStructureFlags.AllowCompaction))
            vkFlags |= VkBuildAccelerationStructureFlagBitsKHR.BuildAccelerationStructureAllowCompactionBitKhr;
        return vkFlags;
    }
}
