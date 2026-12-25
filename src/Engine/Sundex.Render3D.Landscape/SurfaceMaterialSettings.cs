using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Sundex.Render3D.Landscape;

[StructLayout(LayoutKind.Sequential, Size = 32)]
[method: JsonConstructor]
public readonly struct SurfaceMaterialSettings(
    float scale, uint noiseOctaves, float warpStrength, float displacementHeight, float normalIntensity)
{
    [JsonInclude] public readonly float Scale = scale;
    [JsonInclude] public readonly float WarpStrength = warpStrength;
    [JsonInclude] public readonly float DisplacementHeight = displacementHeight;
    [JsonInclude] public readonly float NormalIntensity = normalIntensity;
    [JsonInclude] public readonly uint NoiseOctaves = noiseOctaves;
}
