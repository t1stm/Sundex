using System.Runtime.InteropServices;

namespace Sundex.Render3D.Landscape;

[StructLayout(LayoutKind.Sequential, Size = 32)]
public readonly struct SurfaceMaterialSettings(
    float scale, uint noiseOctaves, float warpStrength, float displacementHeight, float normalIntensity)
{
    public readonly float Scale = scale;
    public readonly float WarpStrength = warpStrength;
    public readonly float DisplacementHeight = displacementHeight;
    public readonly float NormalIntensity = normalIntensity;
    public readonly uint NoiseOctaves = noiseOctaves;
}
