using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer.Assets;

public sealed partial class CookedMesh
{
    /// <summary>
    ///     After <see cref="MergeSubmeshes" />, how far each vertex's material is past the <see cref="SubmeshDescriptor.MaterialIndex" />
    ///     of its submesh. Empty otherwise. Files don't hold it.
    /// </summary>
    public ushort[] MaterialSlots { get; private set; } = [];

    /// <summary>
    ///     Joins the opaque submeshes of each level of detail into one, and the alpha-tested ones into another, so that each needs a
    ///     single draw. Returns this mesh when that joins none. The copy has no use for meshlets, which hold one material each.
    /// </summary>
    public CookedMesh MergeSubmeshes()
    {
        var lods = Lods.Length > 0 ? Lods : [new LodDescriptor { SubmeshCount = (uint)Submeshes.Length }];
        var first = Submeshes.AsSpan((int)lods[0].SubmeshOffset, (int)lods[0].SubmeshCount);
        CookedAlphaMode Mode(in SubmeshDescriptor s) =>
            (uint)s.MaterialIndex < (uint)Materials.Length ? Materials[s.MaterialIndex].AlphaMode : CookedAlphaMode.Opaque;

        // The submeshes of the first level that become one, by their place in it. The other levels have the same.
        var groups = new List<List<int>>();
        foreach (var mode in (ReadOnlySpan<CookedAlphaMode>)[CookedAlphaMode.Opaque, CookedAlphaMode.Mask])
        {
            var group = new List<int>();
            for (var s = 0; s < first.Length; s++)
                if (Mode(first[s]) == mode) group.Add(s);
            if (group.Count > 0) groups.Add(group);
        }
        var joined = groups.Count;
        for (var s = 0; s < first.Length; s++)
            if (Mode(first[s]) == CookedAlphaMode.Blend) groups.Add([s]);
        if (groups.Count == first.Length || joined == 0) return this;
        foreach (var lod in lods)
            if (lod.SubmeshCount != first.Length) return this;

        var slots = new ushort[VertexCount];
        var taken = new bool[VertexCount];
        var indices = new List<uint>(Indices.Length);
        var submeshes = new List<SubmeshDescriptor>();
        var newLods = new LodDescriptor[lods.Length];
        for (var l = 0; l < lods.Length; l++)
        {
            newLods[l] = lods[l] with { SubmeshOffset = (uint)submeshes.Count, SubmeshCount = (uint)groups.Count };
            foreach (var group in groups)
            {
                var material = int.MaxValue;
                foreach (var s in group) material = Math.Min(material, Math.Max(Submeshes[(int)lods[l].SubmeshOffset + s].MaterialIndex, 0));
                var merged = new SubmeshDescriptor
                {
                    IndexOffset = (uint)indices.Count, MaterialIndex = material,
                    BoundsMin = new Vector3(float.PositiveInfinity), BoundsMax = new Vector3(float.NegativeInfinity)
                };
                foreach (var s in group)
                {
                    ref readonly var part = ref Submeshes[(int)lods[l].SubmeshOffset + s];
                    var slot = checked((ushort)(Math.Max(part.MaterialIndex, 0) - material));
                    foreach (var vertex in Indices.AsSpan((int)part.IndexOffset, (int)part.IndexCount))
                    {
                        // A vertex can only have one material.
                        if (taken[vertex] && slots[vertex] != slot) return this;
                        (taken[vertex], slots[vertex]) = (true, slot);
                        indices.Add(vertex);
                    }
                    merged.IndexCount += part.IndexCount;
                    if (part.IndexCount == 0) continue;
                    merged.BoundsMin = Vector3.ComponentMin(merged.BoundsMin, part.BoundsMin);
                    merged.BoundsMax = Vector3.ComponentMax(merged.BoundsMax, part.BoundsMax);
                }
                if (merged.IndexCount == 0) merged.BoundsMin = merged.BoundsMax = Vector3.Zero;
                submeshes.Add(merged);
            }
        }

        var copy = (CookedMesh)MemberwiseClone();
        copy.Indices = [.. indices];
        copy.Submeshes = [.. submeshes];
        copy.Lods = Lods.Length > 0 ? newLods : [];
        copy.MaterialSlots = slots;
        // One that nothing draws, or the mesh pool would make them.
        copy.Meshlets = [default];
        copy.MeshletVertices = [];
        copy.MeshletMorphs = [];
        copy.MeshletTriangles = [];
        return copy;
    }
}
