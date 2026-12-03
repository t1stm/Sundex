module sundex;

public struct ViewData
{
    public float4x4 ViewProjection;
};

[[vk::binding(0)]]
public ConstantBuffer<ViewData> View;

public struct SxPullStream
{
    public uint64_t Address;
    public uint Capacity;
    public uint Pad;
};

public uint sxComputeAddress(
    uint arrangement,
    uint strideOrRecordSize,
    uint blockSize,
    uint attrSize,
    uint attrOffsetOrPrefix,
    uint capacity,
    uint elementIndex)
{
    if (arrangement == 0u) // AoS
        return elementIndex * strideOrRecordSize + attrOffsetOrPrefix;
    if (arrangement == 1u) // SoA
        return capacity * attrOffsetOrPrefix + elementIndex * attrSize;
    // AoSoA
    uint block = elementIndex / blockSize;
    uint lane = elementIndex % blockSize;
    return block * blockSize * strideOrRecordSize + blockSize * attrOffsetOrPrefix + lane * attrSize;
}

public uint sxReadU32(uint64_t baseAddr, uint byteOffset)
{
    uint* ptr = (uint*)baseAddr;
    uint wordIdx = byteOffset >> 2u;
    uint bitShift = (byteOffset & 3u) * 8u;
    uint lo = ptr[wordIdx];
    if (bitShift == 0u) return lo;
    uint hi = ptr[wordIdx + 1u];
    return (lo >> bitShift) | (hi << (32u - bitShift));
}

public uint sxReadU16(uint64_t baseAddr, uint byteOffset)
{
    uint* ptr = (uint*)baseAddr;
    uint wordIdx = byteOffset >> 2u;
    uint byteInWord = byteOffset & 3u;
    uint bitShift = byteInWord * 8u;
    uint lo = ptr[wordIdx];
    if (byteInWord <= 2u) return (lo >> bitShift) & 0xFFFFu;
    uint hi = ptr[wordIdx + 1u];
    return ((lo >> 24u) | (hi << 8u)) & 0xFFFFu;
}

public uint sxReadU8(uint64_t baseAddr, uint byteOffset)
{
    uint* ptr = (uint*)baseAddr;
    return (ptr[byteOffset >> 2u] >> ((byteOffset & 3u) * 8u)) & 0xFFu;
}

public uint sxFormatByteSize(uint fmt)
{
    if (fmt <= 1u) return 4u; // Float, UInt
    if (fmt == 2u || fmt == 5u || fmt == 6u) return 2u; // UShort, Half, SignedNormalizedShort
    return 1u;                // Byte, NormalizedByte
}

public float sxDecodeHalf(uint bits)
{
    uint sign = (bits & 0x8000u) << 16u;
    uint exp = (bits >> 10u) & 0x1Fu;
    uint mant = bits & 0x3FFu;
    if (exp == 0u)
    {
        if (mant == 0u) return asfloat(sign);
        while ((mant & 0x400u) == 0u) { mant <<= 1u; exp--; }
        exp += 1u;
        mant &= 0x3FFu;
        return asfloat(sign | ((exp + 112u) << 23u) | (mant << 13u));
    }
    if (exp == 31u) return asfloat(sign | 0x7F800000u | (mant << 13u));
    return asfloat(sign | ((exp + 112u) << 23u) | (mant << 13u));
}

public float sxDecodeFloat(uint64_t baseAddr, uint byteOffset, uint fmt)
{
    if (fmt == 0u) return asfloat(sxReadU32(baseAddr, byteOffset));
    if (fmt == 1u) return float(sxReadU32(baseAddr, byteOffset));
    if (fmt == 2u) return float(sxReadU16(baseAddr, byteOffset));
    if (fmt == 3u) return float(sxReadU8(baseAddr, byteOffset));
    if (fmt == 4u) return float(sxReadU8(baseAddr, byteOffset)) / 255.0;
    if (fmt == 5u) return sxDecodeHalf(sxReadU16(baseAddr, byteOffset));
    // SignedNormalizedShort (fmt == 6u)
    uint raw = sxReadU16(baseAddr, byteOffset);
    int s = (raw & 0x8000u) != 0u ? int(raw | 0xFFFF0000u) : int(raw);
    return max(float(s) / 32767.0, -1.0);
}

public uint sxDecodeUInt(uint64_t baseAddr, uint byteOffset, uint fmt)
{
    if (fmt == 0u) return uint(asfloat(sxReadU32(baseAddr, byteOffset)));
    if (fmt == 1u) return sxReadU32(baseAddr, byteOffset);
    if (fmt == 2u) return sxReadU16(baseAddr, byteOffset);
    return sxReadU8(baseAddr, byteOffset);
}

public uint sxPullByteOffset(
    SxPullStream stream,
    uint offsetOrPrefix,
    uint attrSize,
    uint arrangement,
    uint strideOrRecordSize,
    uint blockSize,
    uint isInstance,
    uint divisor,
    uint vertexId,
    uint instanceId)
{
    uint elemIdx = isInstance != 0u ? (instanceId / max(divisor, 1u)) : vertexId;
    return sxComputeAddress(arrangement, strideOrRecordSize, max(blockSize, 1u), attrSize, offsetOrPrefix, stream.Capacity, elemIdx);
}

public float sxLoadFloat(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    uint b = sxPullByteOffset(s, off, attrSz, arr, stride, blk, inst, div, vid, iid);
    return sxDecodeFloat(s.Address, b, fmt);
}

public float2 sxLoadFloat2(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    uint b = sxPullByteOffset(s, off, attrSz, arr, stride, blk, inst, div, vid, iid);
    uint cs = sxFormatByteSize(fmt);
    return float2(sxDecodeFloat(s.Address, b, fmt), sxDecodeFloat(s.Address, b + cs, fmt));
}

public float3 sxLoadFloat3(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    uint b = sxPullByteOffset(s, off, attrSz, arr, stride, blk, inst, div, vid, iid);
    uint cs = sxFormatByteSize(fmt);
    return float3(sxDecodeFloat(s.Address, b, fmt), sxDecodeFloat(s.Address, b + cs, fmt), sxDecodeFloat(s.Address, b + cs * 2u, fmt));
}

public float4 sxLoadFloat4(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    uint b = sxPullByteOffset(s, off, attrSz, arr, stride, blk, inst, div, vid, iid);
    uint cs = sxFormatByteSize(fmt);
    return float4(sxDecodeFloat(s.Address, b, fmt), sxDecodeFloat(s.Address, b + cs, fmt), sxDecodeFloat(s.Address, b + cs * 2u, fmt), sxDecodeFloat(s.Address, b + cs * 3u, fmt));
}

public uint sxLoadUInt(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    uint b = sxPullByteOffset(s, off, attrSz, arr, stride, blk, inst, div, vid, iid);
    return sxDecodeUInt(s.Address, b, fmt);
}

public uint2 sxLoadUInt2(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    uint b = sxPullByteOffset(s, off, attrSz, arr, stride, blk, inst, div, vid, iid);
    uint cs = sxFormatByteSize(fmt);
    return uint2(sxDecodeUInt(s.Address, b, fmt), sxDecodeUInt(s.Address, b + cs, fmt));
}

public uint3 sxLoadUInt3(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    uint b = sxPullByteOffset(s, off, attrSz, arr, stride, blk, inst, div, vid, iid);
    uint cs = sxFormatByteSize(fmt);
    return uint3(sxDecodeUInt(s.Address, b, fmt), sxDecodeUInt(s.Address, b + cs, fmt), sxDecodeUInt(s.Address, b + cs * 2u, fmt));
}

public uint4 sxLoadUInt4(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    uint b = sxPullByteOffset(s, off, attrSz, arr, stride, blk, inst, div, vid, iid);
    uint cs = sxFormatByteSize(fmt);
    return uint4(sxDecodeUInt(s.Address, b, fmt), sxDecodeUInt(s.Address, b + cs, fmt), sxDecodeUInt(s.Address, b + cs * 2u, fmt), sxDecodeUInt(s.Address, b + cs * 3u, fmt));
}

public int sxLoadInt(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    return int(sxLoadUInt(s, fmt, off, arr, stride, blk, attrSz, inst, div, vid, iid));
}

public int2 sxLoadInt2(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    return int2(sxLoadUInt2(s, fmt, off, arr, stride, blk, attrSz, inst, div, vid, iid));
}

public int3 sxLoadInt3(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    return int3(sxLoadUInt3(s, fmt, off, arr, stride, blk, attrSz, inst, div, vid, iid));
}

public int4 sxLoadInt4(SxPullStream s, uint fmt, uint off, uint arr, uint stride, uint blk, uint attrSz, uint inst, uint div, uint vid, uint iid)
{
    return int4(sxLoadUInt4(s, fmt, off, arr, stride, blk, attrSz, inst, div, vid, iid));
}
