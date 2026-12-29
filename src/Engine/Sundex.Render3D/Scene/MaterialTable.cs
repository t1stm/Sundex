using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public enum MaterialAlphaMode : uint { Opaque, Mask, Blend }

/// <summary>
///     A glTF metallic-roughness material. Texture fields hold <see cref="MaterialRecord.Texture" /> references:
///     a texture's bindless index plus one, so zero means none.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct MaterialRecord
{
    public Vector4 BaseColorFactor;
    public Vector4 EmissiveAndRoughness; // xyz = emissive, w = roughness
    public uint BaseColorTex;
    public uint NormalTex;
    public uint MrTex;
    public uint EmissiveTex;
    public float MetallicFactor;
    public float AlphaCutoff;
    public MaterialAlphaMode AlphaMode;
    /// <summary>Screen-space IGN dither cross-fade in [0, 1] for Mask-mode HLOD transitions (0 = opaque, 1 = invisible).</summary>
    public float DitherFade;
    public uint HeightTex;
    public float HeightDepth;
    public uint Pad0;
    public uint Pad1;

    /// <summary>The field value for a texture registered with <see cref="IGraphicsDevice.RegisterBindless" />.</summary>
    public static uint Texture(GPUTexture? texture) =>
        texture is { BindlessIndex: >= 0 } ? (uint)texture.BindlessIndex + 1 : 0;
}

public sealed class MaterialTable : IDisposable
{
    private readonly List<MaterialRecord> _materials = [];
    private bool _dirty = true;

    public GpuBuffer<MaterialRecord> Buffer { get; } =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    public int Count => _materials.Count;

    public MaterialRecord this[int index] => _materials[index];

    public uint Add(in MaterialRecord record)
    {
        var idx = (uint)_materials.Count;
        _materials.Add(record);
        _dirty = true;
        return idx;
    }

    public void Set(uint index, in MaterialRecord record)
    {
        if (index >= (uint)_materials.Count) return;
        _materials[(int)index] = record;
        _dirty = true;
    }

    public void SetDitherFade(uint index, float ditherFade)
    {
        if (index >= (uint)_materials.Count) return;
        var clamped = Math.Clamp(ditherFade, 0f, 1f);
        var cur = _materials[(int)index];
        if (MathF.Abs(cur.DitherFade - clamped) <= 1e-4f) return;
        cur.DitherFade = clamped;
        _materials[(int)index] = cur;
        _dirty = true;
    }

    /// <summary>Drops every material from index <paramref name="count" /> on, so the next one added gets that index.</summary>
    public void Truncate(int count)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)count, (uint)_materials.Count, nameof(count));
        if (count == _materials.Count) return;
        _materials.RemoveRange(count, _materials.Count - count);
        _dirty = true;
    }

    public void SyncToGpu(ICommandList commands)
    {
        if (_materials.Count == 0)
            _materials.Add(new MaterialRecord
            {
                BaseColorFactor = Vector4.One,
                EmissiveAndRoughness = new Vector4(0, 0, 0, 0.5f),
                AlphaCutoff = 0.5f
            });

        if (_dirty)
        {
            Buffer.SetData(CollectionsMarshal.AsSpan(_materials));
            _dirty = false;
        }
        commands.SetStorageBuffer(2, Buffer, writable: false);
    }

    public void Dispose() => Buffer.Dispose();
}
