namespace Sundex.Render3D.Landscape;

// Keep in sync with foliage_features.slang.
[Flags]
public enum VegetationFeatures : uint
{
    None = 0,
    Transmission = 1u << 0,
    CuticleSpecular = 1u << 1,
    EllipsoidCrownNormals = 1u << 2,
    GrassClumping = 1u << 3,
    GrassRootAo = 1u << 4,
    All = Transmission | CuticleSpecular | EllipsoidCrownNormals | GrassClumping | GrassRootAo
}
