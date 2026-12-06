using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkBufferResource
{
    private readonly struct BufferUploadSink(VkBufferResource resource, GpuBuffer buffer, VkCommandList commands) : IUploadSink
    {
        public void Replace(ReadOnlySpan<byte> data, int byteCapacity)
        {
            var slot = resource.AcquireWritableSlot();
            resource.EnsureCapacity(slot, Math.Max(byteCapacity, data.Length));
            if (!data.IsEmpty)
                WriteRange(slot, 0, data);

            ref var copy = ref resource._copies[slot];
            copy.NeedsFullSync = false;
            copy.PendingFrom = int.MaxValue;
            copy.PendingTo = 0;

            if (resource._multiCopy)
            {
                for (var i = 0; i < resource._copies.Length; i++)
                {
                    if (i == slot) continue;
                    resource._copies[i].NeedsFullSync = true;
                    resource._copies[i].PendingFrom = int.MaxValue;
                    resource._copies[i].PendingTo = 0;
                }
            }

            resource._activeSlot = slot;
        }

        public void Update(int byteOffset, ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            var slot = resource.AcquireWritableSlot();

            if (resource._multiCopy)
            {
                ref var copy = ref resource._copies[slot];
                var raw = buffer.RawBytes;
                if (copy.NeedsFullSync || copy.Buffer == VkBuffer.Zero)
                {
                    if (!raw.IsEmpty)
                    {
                        resource.EnsureCapacity(slot, raw.Length);
                        WriteRange(slot, 0, raw);
                    }
                    else
                    {
                        resource.EnsureCapacity(slot, byteOffset + data.Length);
                        WriteRange(slot, byteOffset, data);
                    }
                }
                else
                {
                    var start = byteOffset;
                    var end = byteOffset + data.Length;
                    if (copy.PendingFrom < copy.PendingTo)
                    {
                        start = Math.Min(start, copy.PendingFrom);
                        end = Math.Max(end, copy.PendingTo);
                    }

                    resource.EnsureCapacity(slot, end);
                    if (end <= raw.Length)
                        WriteRange(slot, start, raw.Slice(start, end - start));
                    else
                        WriteRange(slot, byteOffset, data);
                }

                copy.NeedsFullSync = false;
                copy.PendingFrom = int.MaxValue;
                copy.PendingTo = 0;

                for (var i = 0; i < resource._copies.Length; i++)
                {
                    if (i == slot || resource._copies[i].NeedsFullSync) continue;
                    resource._copies[i].PendingFrom = resource._copies[i].PendingFrom < resource._copies[i].PendingTo
                        ? Math.Min(resource._copies[i].PendingFrom, byteOffset)
                        : byteOffset;
                    resource._copies[i].PendingTo = Math.Max(resource._copies[i].PendingTo, byteOffset + data.Length);
                }
            }
            else
            {
                resource.EnsureCapacity(0, byteOffset + data.Length);
                WriteRange(0, byteOffset, data);
            }

            resource._activeSlot = slot;
        }

        private void WriteRange(int slot, int dstOffset, ReadOnlySpan<byte> data)
        {
            ref var copy = ref resource._copies[slot];
            var alloc = copy.Allocation!;
            if (alloc.MappedPtr != null)
            {
                fixed (byte* pSrc = data)
                    Buffer.MemoryCopy(pSrc, alloc.MappedPtr + dstOffset, (long)alloc.Size - dstOffset, data.Length);
                return;
            }

            var slice = resource._vk.CurrentFrame.HostRing!.Allocate(data.Length);
            fixed (byte* pSrc = data)
                Buffer.MemoryCopy(pSrc, slice.MappedPtr, data.Length, data.Length);

            var region = new VkBufferCopy
            {
                srcOffset = slice.Offset,
                dstOffset = (ulong)dstOffset,
                size = (ulong)data.Length
            };
            Vk.CmdCopyBuffer(commands.UploadCommandBuffer, slice.Buffer, copy.Buffer, 1, &region);
            if (commands.IsSubCommandBuffer)
            {
                resource.LastWriteStage = VkPipelineStageFlagBits2.PipelineStage2TransferBit;
                resource.LastWriteAccess = VkAccessFlagBits2.Access2TransferWriteBit;
            }
        }
    }
}
