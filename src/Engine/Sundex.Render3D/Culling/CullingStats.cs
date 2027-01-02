using System.Runtime.InteropServices;

namespace Sundex.Render3D;

[StructLayout(LayoutKind.Sequential)]
public struct CullingStats
{
    public uint Tested;
    public uint FrustumCulled;
    public uint OcclusionCulled;
    public uint PrevVisibleDrawn;
    public uint NewlyVisibleDrawn;
}
