// What every shader of the visibility buffer's pixels needs: the kinds of pixels, and the worklists of those to shade. It has
// no bindings, so custom geometry can use it next to any of its own.
module vis_work;

// word 0's [31:28] (vis_common), VisKind in ICustomGeometry3D.cs.
public static const uint VisGltfOpaque = 1u;
public static const uint VisGltfAlphaMask = 2u;
public static const uint VisTreeStem = 3u; // word 0's instance is a stem segment, word 1 its VisStemTriangle
public static const uint VisStemRelief = 1u << 27u; // in word 0: the segment is drawn with its bark's relief
public static const uint VisStemGrid = 1u << 26u;   // in word 0: without mesh shaders, where word 1 is a triangle of an instance's grid
public static const uint VisTerrain = 5u; // word 0's instance is a tile, word 1 one of its triangles
public static const uint VisTerrainRelief = 1u << 26u; // in word 0: of a tile finer than the ground's own grid
public static const uint VisGrass = 6u; // word 0: [27:26] bucket, [25] front face, [23:0] blade (pool) or patch (on the fly)
public static const uint VisGrassFront = 1u << 25u;
public static const uint VisKinds = 8u; // those below this are shaded in compute, but for 0

// One of up to 98 triangles of one of up to 512 patches.
public uint VisStemTriangle(uint patch, uint triangle) { return patch << 7u | triangle; }

// VisArchetypeDispatch in ReferenceRenderer3D.VisBuffer.cs, one per kind (vis_build_args).
public struct VisDispatch
{
    public uint GroupsX, GroupsY, GroupsZ;
    public uint EdgeGroupsX, EdgeGroupsY, EdgeGroupsZ; // for multisampling, 0 without
    public uint First; // in the worklist
    public uint Count;
    public uint EdgeFirst; // and in the one of edge surfaces
    public uint EdgeCount;
};

// The pixels one shading group takes, and the most groups along one axis that every device allows.
public static const uint VisGroupSize = 64u;
public static const uint VisMaxGroups = 65535u;

// A pixel, up to 16383 each way, and which of its samples to shade.
public uint PackPixel(uint2 pixel, uint samples) { return pixel.x | (pixel.y << 14u) | (samples << 28u); }
public uint2 UnpackPixel(uint packed) { return uint2(packed & 0x3FFFu, (packed >> 14u) & 0x3FFFu); }
public uint UnpackSamples(uint packed) { return packed >> 28u; }

// Vulkan's standard positions of 4 samples, from the pixel's center.
public static const float2 VisSampleOffsets[4] =
    { float2(-0.125, -0.375), float2(0.375, -0.125), float2(-0.375, 0.125), float2(0.125, 0.375) };

// The middle of some of a pixel's samples, from its center. All four make it 0.
public float2 VisSampleCentroid(uint samples)
{
    float2 sum = 0.0;
    for (uint s = 0u; s < 4u; s++)
        if ((samples & (1u << s)) != 0u) sum += VisSampleOffsets[s];
    return sum / float(max(countbits(samples), 1u));
}

// SV_PrimitiveID as the mesh stage wrote it. Slang's own input asks for geometry shaders, which this pipeline doesn't need.
public uint MeshPrimitive()
{
    return spirv_asm
    {
        OpCapability MeshShadingEXT;
        OpExtension "SPV_EXT_mesh_shader";
        result:$$uint = OpLoad builtin(PrimitiveId:uint);
    };
}
