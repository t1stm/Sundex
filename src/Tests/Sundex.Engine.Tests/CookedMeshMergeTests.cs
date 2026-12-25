using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Xunit;

namespace Sundex.Engine.Tests;

public sealed class CookedMeshMergeTests
{
    private static CookedMesh Mesh(params uint[] indices) => new()
    {
        FloatPositions = new Vector3[12],
        Indices = indices,
        Submeshes =
        [
            new SubmeshDescriptor { IndexOffset = 0, IndexCount = 3, MaterialIndex = 2 },
            new SubmeshDescriptor { IndexOffset = 3, IndexCount = 3, MaterialIndex = 0 },
            new SubmeshDescriptor { IndexOffset = 6, IndexCount = 3, MaterialIndex = 1 },
            new SubmeshDescriptor { IndexOffset = 9, IndexCount = 3, MaterialIndex = 3 }
        ],
        Materials =
        [
            new CookedMaterial(), new CookedMaterial { AlphaMode = CookedAlphaMode.Mask }, new CookedMaterial(),
            new CookedMaterial { AlphaMode = CookedAlphaMode.Blend }
        ]
    };

    [Fact]
    public void MergeSubmeshes_JoinsOpaqueOnes_AndKeepsTheirMaterials()
    {
        var merged = Mesh(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11).MergeSubmeshes();
        Assert.Equal([(6u, 0), (3u, 1), (3u, 3)], merged.Submeshes.Select(s => (s.IndexCount, s.MaterialIndex)));
        Assert.Equal([0u, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], merged.Indices);
        // The first submesh's material is the group's lowest plus 2.
        Assert.Equal([2, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0], merged.MaterialSlots.Select(s => (int)s));
    }

    [Fact]
    public void MergeSubmeshes_KeepsAMesh_WhoseSubmeshesShareVertices()
    {
        var mesh = Mesh(0, 1, 2, 2, 4, 5, 6, 7, 8, 9, 10, 11);
        Assert.Same(mesh, mesh.MergeSubmeshes());
    }
}
