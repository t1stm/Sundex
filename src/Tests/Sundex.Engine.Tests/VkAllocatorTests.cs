using Sundex.Engine.Backends.Vulkan;

namespace Sundex.Engine.Tests;

public class VkAllocatorTests
{
    [Fact]
    public void FreeList_AllocatesWithAlignmentAndSplits()
    {
        var list = new VkBlockFreeList(1024);

        Assert.True(list.TryAllocate(100, 16, out var a));
        Assert.Equal(0UL, a);

        Assert.True(list.TryAllocate(64, 256, out var b));
        Assert.Equal(256UL, b);

        // Padding between 100 and 256 is 156 bytes; a 128-byte 16-aligned alloc should fit there.
        Assert.True(list.TryAllocate(128, 16, out var c));
        Assert.Equal(112UL, c);
    }

    [Fact]
    public void FreeList_CoalescesNeighborsInAnyOrder()
    {
        var list = new VkBlockFreeList(512);

        Assert.True(list.TryAllocate(128, 1, out var a));
        Assert.True(list.TryAllocate(128, 1, out var b));
        Assert.True(list.TryAllocate(128, 1, out var c));
        Assert.True(list.TryAllocate(128, 1, out var d));
        Assert.False(list.TryAllocate(1, 1, out _));

        // Free middle two, then outer two -> should coalesce back to 1 region of 512 bytes.
        list.Free(b, 128);
        list.Free(c, 128);
        Assert.Equal(1, list.FreeRegionCount);

        list.Free(a, 128);
        list.Free(d, 128);
        Assert.Equal(1, list.FreeRegionCount);

        Assert.True(list.TryAllocate(512, 1, out var full));
        Assert.Equal(0UL, full);
    }
}
