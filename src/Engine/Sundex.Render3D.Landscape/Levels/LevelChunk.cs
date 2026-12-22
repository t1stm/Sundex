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

    /// <summary>What it was composed from, or null when it's simply the ground as it's stored.</summary>
    internal ChunkSources? Sources { get; init; }

    /// <summary>
    ///     How far each sample is from the edge of a clearing along a spline: below 128 inside it, up to 2 m either way. Null
    ///     without one.
    /// </summary>
    internal byte[]? Clearing { get; init; }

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

    /// <summary>In an edit on top of the splines: no paint at all, not even the splines'.</summary>
    internal const uint NoPaint = 1u;

    /// <summary>The packed surface with a material painted over it.</summary>
    public static uint BlendSurface(uint current, byte paintId, float alpha)
    {
        var (matA, matB, blendB, cover) = UnpackSurface(current);
        if (cover == 0)
        {
            var newCover = (byte)Math.Clamp(MathF.Round(alpha * 255f), 1f, 255f);
            return PackSurface(paintId, paintId, 0, newCover);
        }

        var cF = cover / 255f;
        var bF = blendB / 255f;
        var wA = cF * (1f - bF);
        var wB = cF * bF;

        var retain = 1f - alpha;
        wA *= retain;
        wB *= retain;
        var newC = Math.Clamp(cF * retain + alpha, 0f, 1f);

        if (matA == paintId)
        {
            wA += alpha;
        }
        else if (matB == paintId)
        {
            wB += alpha;
        }
        else if (wA >= wB)
        {
            matB = paintId;
            wB = alpha;
        }
        else
        {
            matA = paintId;
            wA = alpha;
        }

        var total = wA + wB;
        var outBlend = total > 1e-5f ? (byte)Math.Clamp(MathF.Round(wB / total * 255f), 0f, 255f) : (byte)0;
        var outCover = (byte)Math.Clamp(MathF.Round(newC * 255f), 0f, 255f);
        if (outBlend == 0) matB = matA;
        else if (outBlend == 255) { matA = matB; outBlend = 0; }
        return PackSurface(matA, matB, outBlend, outCover);
    }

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

/// <summary>What a chunk with splines in it was composed from: the ground under them, and what was edited on top of them.</summary>
internal sealed record ChunkSources(LevelChunk? Under, LevelChunk? Over);
