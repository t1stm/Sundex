using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>An externally owned sun horizon texture. RGBA stores terrain height, terrain penumbra
/// half-width, canopy height and canopy opacity. Heights and widths are in world meters.</summary>
/// <param name="Texture">The sampled 2D horizon texture.</param>
/// <param name="OriginXZ">World position of the UV origin.</param>
/// <param name="WorldToU">World-space UV basis for the texture columns, scaled by the reciprocal extent.</param>
/// <param name="WorldToV">World-space UV basis for the texture rows, scaled by the reciprocal extent.</param>
/// <param name="UpdateTarget">What <paramref name="Update" /> writes: the texture itself, or the one of a later frame.</param>
/// <param name="Update">Optional compute producer, recorded after custom geometry preparation.</param>
public readonly record struct SunShadowHeightMap(
    GPUTexture Texture, Vector2 OriginXZ, Vector2 WorldToU, Vector2 WorldToV,
    GPUTexture? UpdateTarget = null, Action<ICommandList>? Update = null);
