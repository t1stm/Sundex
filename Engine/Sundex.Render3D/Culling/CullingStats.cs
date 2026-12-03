using System.Runtime.InteropServices;

namespace Sundex.Render3D;

[StructLayout(LayoutKind.Sequential)]
public struct CullingStats
{
    public uint Tested;
    public uint FrustumCulled;
    public uint OcclusionCulled;
    public uint Phase1Drawn;
    public uint Phase2Drawn;
}
