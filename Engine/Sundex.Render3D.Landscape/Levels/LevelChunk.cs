using System.Runtime.CompilerServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     Immutable 32×32 m edited chunk snapshot (1 m sample grid, 8 KiB uncompressed: 1024 height deltas + 1024 packed surface words).
///     Once published to a <see cref="Level" />, its backing arrays are never mutated so background worker threads read lock-free
///     and undo stacks keep only references.
/// </summary>
public sealed class LevelChunk
{
    public const int Side = 32;
    public const int SampleCount = Side * Side;
    public const int ByteSize = SampleCount * (sizeof(float) + sizeof(uint)); // 8192 bytes

    private readonly float[] _heightDelta;
    private readonly uint[] _surface;

    public Vector2i Coord { get; }
    public long Revision { get; }
    public float MinHeightDelta { get; }
    public float MaxHeightDelta { get; }
    public bool HasHeightEdits { get; }
    public bool HasSurfaceEdits { get; }
    public bool IsEmpty => !HasHeightEdits && !HasSurfaceEdits;

    public ReadOnlySpan<float> HeightDelta => _heightDelta;
    public ReadOnlySpan<uint> Surface => _surface;

    public LevelChunk(Vector2i coord, float[] heightDelta, uint[] surface, long revision)
    {
        if (heightDelta.Length != SampleCount)
            throw new ArgumentException($"HeightDelta must have {SampleCount} elements.", nameof(heightDelta));
        if (surface.Length != SampleCount)
            throw new ArgumentException($"Surface must have {SampleCount} elements.", nameof(surface));

        Coord = coord;
        Revision = revision;
        _heightDelta = heightDelta;
        _surface = surface;

        var minH = 0f;
        var maxH = 0f;
        var hasH = false;
        var hasS = false;
        for (var i = 0; i < SampleCount; i++)
        {
            var dh = heightDelta[i];
            if (dh != 0f)
            {
                hasH = true;
                if (dh < minH) minH = dh;
                if (dh > maxH) maxH = dh;
            }
            if (surface[i] != 0u)
                hasS = true;
        }
        MinHeightDelta = minH;
        MaxHeightDelta = maxH;
        HasHeightEdits = hasH;
        HasSurfaceEdits = hasS;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float GetHeightDelta(int lx, int lz) => _heightDelta[(lz << 5) | lx];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint GetSurface(int lx, int lz) => _surface[(lz << 5) | lx];

    /// <summary>Creates mutable copies of this chunk's arrays for building a new immutable revision.</summary>
    public (float[] HeightDelta, uint[] Surface) CloneBuffers() =>
        ((float[])_heightDelta.Clone(), (uint[])_surface.Clone());

    public static (float[] HeightDelta, uint[] Surface) CreateEmptyBuffers() =>
        (new float[SampleCount], new uint[SampleCount]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint PackSurface(byte matA, byte matB, byte blendB, byte cover) =>
        matA | ((uint)matB << 8) | ((uint)blendB << 16) | ((uint)cover << 24);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (byte MatA, byte MatB, byte BlendB, byte Cover) UnpackSurface(uint packed) => (
        (byte)(packed & 0xFFu),
        (byte)((packed >> 8) & 0xFFu),
        (byte)((packed >> 16) & 0xFFu),
        (byte)((packed >> 24) & 0xFFu));

    /// <summary>The packed surface with one material replaced by another.</summary>
    public static uint RemapSurface(uint packed, byte oldId, byte newId)
    {
        var (matA, matB, blendB, cover) = UnpackSurface(packed);
        if (cover == 0) return packed;
        if (matA == oldId) matA = newId;
        if (matB == oldId) matB = newId;
        if (matA == matB) blendB = 0;
        return PackSurface(matA, matB, blendB, cover);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FloorDiv32(int v) => v >> 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Mod32(int v) => v & 31;
}
