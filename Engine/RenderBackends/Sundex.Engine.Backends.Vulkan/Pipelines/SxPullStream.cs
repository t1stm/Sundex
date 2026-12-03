using System.Runtime.InteropServices;

namespace Sundex.Engine.Backends.Vulkan;

[StructLayout(LayoutKind.Sequential)]
internal struct SxPullStream
{
    public ulong Address;
    public uint Capacity;
    public uint Pad;
}
