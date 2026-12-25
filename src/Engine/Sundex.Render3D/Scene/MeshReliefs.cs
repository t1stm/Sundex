using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;

namespace Sundex.Render3D;

/// <summary>The meshes whose materials have a height texture, for drawing their relief close to the camera.</summary>
public sealed class MeshReliefs
{
    // Less than this isn't seen, in metres.
    private const float LeastDepth = 0.005f;

    private readonly List<MeshRelief?> _byMesh = [];

    /// <summary>Adds the relief of <paramref name="mesh" />, which is a submesh of <paramref name="cooked" />.</summary>
    public void Add(MeshHandle mesh, CookedMesh cooked, int submesh, uint heightTexture, float depth)
    {
        if (heightTexture == 0 || depth < LeastDepth) return;
        if (mesh.Id >= _byMesh.Count) CollectionsMarshal.SetCount(_byMesh, mesh.Id + 1);
        _byMesh[mesh.Id] = new MeshRelief(mesh, heightTexture, depth, cooked, submesh);
    }

    /// <summary>The relief of the mesh with this <see cref="MeshHandle.Id" />.</summary>
    public MeshRelief? this[uint mesh] => mesh < _byMesh.Count ? _byMesh[(int)mesh] : null;

    public void Remove(ReadOnlySpan<MeshHandle> meshes)
    {
        foreach (ref readonly var mesh in meshes)
            if (mesh.Id < _byMesh.Count) _byMesh[mesh.Id] = null;
    }

    /// <summary>Removes the relief of every mesh whose ID is at or above <paramref name="minMeshId" />.</summary>
    public void RemoveFrom(int minMeshId)
    {
        if (minMeshId < _byMesh.Count) CollectionsMarshal.SetCount(_byMesh, minMeshId);
    }
}

/// <summary>One mesh's relief: its surface, and what that stands out by.</summary>
public sealed class MeshRelief(MeshHandle mesh, uint heightTexture, float depth, CookedMesh cooked, int submesh)
{
    private CookedMesh? _cooked = cooked;
    private Task<ReliefSurface>? _work;

    public MeshHandle Mesh => mesh;
    public uint HeightTexture => heightTexture;
    public float Depth => depth;

    /// <summary>Its surface, or null while that's being prepared. The first call starts that in the background.</summary>
    public ReliefSurface? Surface
    {
        get
        {
            if (_work is null)
            {
                var from = _cooked!;
                _cooked = null;
                _work = Task.Run(() => new ReliefSurface(ReliefPatch.Of(from, submesh)));
            }
            return _work.IsCompletedSuccessfully ? _work.Result : null;
        }
    }
}

/// <summary>The patches of a surface, in groups that lie close together.</summary>
public sealed class ReliefSurface
{
    private const float GroupSize = 1.5f;

    public ReliefPatch[] Patches { get; }

    public ReliefGroup[] Groups { get; }

    public ReliefSurface(ReliefPatch[] patches)
    {
        Patches = [.. patches.OrderBy(p => Cell(p.Middle.X)).ThenBy(p => Cell(p.Middle.Y)).ThenBy(p => Cell(p.Middle.Z))];
        var groups = new List<ReliefGroup>();
        for (int first = 0, end; first < Patches.Length; first = end)
        {
            var place = Place(first);
            for (end = first + 1; end < Patches.Length && Place(end) == place;) end++;
            var (low, high) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
            foreach (ref readonly var p in Patches.AsSpan(first..end))
            {
                low = Vector3.ComponentMin(low, p.Middle - new Vector3(p.Radius));
                high = Vector3.ComponentMax(high, p.Middle + new Vector3(p.Radius));
            }
            groups.Add(new ReliefGroup((low + high) * 0.5f, (high - low).Length * 0.5f, first, end - first));
        }
        Groups = [.. groups];

        Vector3i Place(int i) => new(Cell(Patches[i].Middle.X), Cell(Patches[i].Middle.Y), Cell(Patches[i].Middle.Z));
        static int Cell(float at) => (int)MathF.Floor(at / GroupSize);
    }
}

public readonly record struct ReliefGroup(Vector3 Middle, float Radius, int First, int Count);

public struct ReliefCorner
{
    public Vector3 Position, Normal;
    public Vector4 Tangent;
    public Vector2 Uv;
}

/// <summary>A triangle of a surface, at most <see cref="MostLength" /> long.</summary>
public struct ReliefPatch
{
    public const float MostLength = 1f;

    public ReliefCorner A, B, C;

    /// <summary>
    ///     Where the surface ends: bits 0 to 2 for the sides across from A, B and C, and bits 3 to 5 for the corners themselves.
    /// </summary>
    public uint Borders;

    /// <summary>The length of its longest side.</summary>
    public float Length;

    public Vector3 Middle;

    /// <summary>How far its corners are from <see cref="Middle" /> at most.</summary>
    public float Radius;

    /// <summary>Which way it faces, of length 1.</summary>
    public Vector3 Facing;

    /// <summary>How much of the texture goes on a metre.</summary>
    public float UvPerMetre;

    // Looks this far past a side for the surface to go on, in metres.
    private const float Past = 0.01f;

    // Surfaces that are nowhere wider than twice this have no room to stand out between their edges, in metres.
    private const float LeastRoom = 0.02f;

    /// <summary>
    ///     Cuts up the surface of a submesh. Smooth and evenly textured parts of it count as one surface. Leaves out narrow ones.
    /// </summary>
    public static ReliefPatch[] Of(CookedMesh mesh, int submesh)
    {
        ref readonly var part = ref mesh.Submeshes[submesh];
        var patches = new List<ReliefPatch>();
        var left = new Stack<ReliefPatch>();
        for (var i = (int)part.IndexOffset; i + 2 < part.IndexOffset + part.IndexCount; i += 3)
        {
            left.Push(new ReliefPatch { A = Corner(mesh.Indices[i]), B = Corner(mesh.Indices[i + 1]), C = Corner(mesh.Indices[i + 2]) });
            while (left.TryPop(out var patch))
            {
                var (ab, bc, ca) = ((patch.B.Position - patch.A.Position).Length, (patch.C.Position - patch.B.Position).Length, (patch.A.Position - patch.C.Position).Length);
                patch.Length = MathF.Max(ab, MathF.Max(bc, ca));
                if (patch.Length <= MostLength)
                {
                    var facing = Vector3.Cross(patch.B.Position - patch.A.Position, patch.C.Position - patch.A.Position);
                    var area = facing.Length;
                    patch.Facing = facing / MathF.Max(area, 1e-9f);
                    patch.Middle = (patch.A.Position + patch.B.Position + patch.C.Position) / 3f;
                    patch.Radius = MathF.Max((patch.A.Position - patch.Middle).Length, MathF.Max((patch.B.Position - patch.Middle).Length, (patch.C.Position - patch.Middle).Length));
                    var (u, v) = (patch.B.Uv - patch.A.Uv, patch.C.Uv - patch.A.Uv);
                    patch.UvPerMetre = MathF.Sqrt(MathF.Abs(u.X * v.Y - u.Y * v.X) / MathF.Max(area, 1e-9f));
                    if (area > 1e-7f && patch.UvPerMetre > 1e-4f) patches.Add(patch);
                    continue;
                }
                // The longest side goes between A and B.
                if (bc >= ab && bc >= ca) (patch.A, patch.B, patch.C) = (patch.B, patch.C, patch.A);
                else if (ca >= ab) (patch.A, patch.B, patch.C) = (patch.C, patch.A, patch.B);
                var middle = Between(patch.A, patch.B);
                left.Push(patch with { B = middle });
                left.Push(patch with { A = middle });
            }
        }
        var result = patches.ToArray();
        var surfaces = MarkBorders(result);
        var room = new float[result.Length];
        for (var i = 0; i < result.Length; i++)
        {
            ref readonly var p = ref result[i];
            var (ab, bc, ca) = (p.B.Position - p.A.Position, p.C.Position - p.B.Position, p.A.Position - p.C.Position);
            ref var most = ref room[surfaces[i]];
            most = MathF.Max(most, Vector3.Cross(ab, ca).Length / (ab.Length + bc.Length + ca.Length));
        }
        return [.. result.Where((_, i) => room[surfaces[i]] >= LeastRoom)];

        ReliefCorner Corner(uint index)
        {
            var i = (int)index;
            return new ReliefCorner
            {
                Position = mesh.DequantizePosition(i),
                Normal = i < mesh.Normals.Length ? CookedMesh.DecodeOctahedral(mesh.Normals[i]) : Vector3.UnitY,
                Tangent = new Vector4(i < mesh.Tangents.Length ? CookedMesh.DecodeOctahedral(mesh.Tangents[i]) : Vector3.UnitX, i < mesh.TangentSigns.Length ? mesh.TangentSigns[i] : 1f),
                Uv = i < mesh.UVs.Length ? new Vector2((float)mesh.UVs[i].U, (float)mesh.UVs[i].V) : Vector2.Zero
            };
        }
    }

    private static ReliefCorner Between(in ReliefCorner a, in ReliefCorner b) => new()
    {
        Position = (a.Position + b.Position) * 0.5f, Uv = (a.Uv + b.Uv) * 0.5f,
        Normal = (a.Normal + b.Normal).LengthSquared > 1e-4f ? Vector3.Normalize(a.Normal + b.Normal) : a.Normal,
        Tangent = new Vector4((a.Tangent.Xyz + b.Tangent.Xyz).LengthSquared > 1e-4f ? Vector3.Normalize(a.Tangent.Xyz + b.Tangent.Xyz) : a.Tangent.Xyz, a.Tangent.W)
    };

    // Returns which surface each patch is of, as the index of one of its patches.
    private static int[] MarkBorders(ReliefPatch[] patches)
    {
        var surfaces = new int[patches.Length];
        for (var i = 0; i < patches.Length; i++) surfaces[i] = i;
        var cells = new Dictionary<Vector3i, List<int>>();
        for (var i = 0; i < patches.Length; i++)
        {
            ref readonly var p = ref patches[i];
            var (min, max) = (Cell(Vector3.ComponentMin(p.A.Position, Vector3.ComponentMin(p.B.Position, p.C.Position)) - new Vector3(Past)),
                Cell(Vector3.ComponentMax(p.A.Position, Vector3.ComponentMax(p.B.Position, p.C.Position)) + new Vector3(Past)));
            for (var z = min.Z; z <= max.Z; z++)
            for (var y = min.Y; y <= max.Y; y++)
            for (var x = min.X; x <= max.X; x++)
                (CollectionsMarshal.GetValueRefOrAddDefault(cells, new Vector3i(x, y, z), out _) ??= []).Add(i);
        }

        var ends = new HashSet<Vector3i>();
        for (var i = 0; i < patches.Length; i++)
        {
            ref var p = ref patches[i];
            if (IsBorder(i, p, p.B, p.C, p.A)) Mark(ref p, 0, p.B, p.C);
            if (IsBorder(i, p, p.C, p.A, p.B)) Mark(ref p, 1, p.C, p.A);
            if (IsBorder(i, p, p.A, p.B, p.C)) Mark(ref p, 2, p.A, p.B);
        }
        foreach (ref var p in patches.AsSpan())
        {
            if (ends.Contains(Rounded(p.A.Position))) p.Borders |= 8;
            if (ends.Contains(Rounded(p.B.Position))) p.Borders |= 16;
            if (ends.Contains(Rounded(p.C.Position))) p.Borders |= 32;
        }
        for (var i = 0; i < patches.Length; i++) surfaces[i] = Surface(i);
        return surfaces;

        int Surface(int i)
        {
            while (surfaces[i] != i) i = surfaces[i] = surfaces[surfaces[i]];
            return i;
        }

        void Mark(ref ReliefPatch p, int side, in ReliefCorner from, in ReliefCorner to)
        {
            p.Borders |= 1u << side;
            ends.Add(Rounded(from.Position));
            ends.Add(Rounded(to.Position));
        }

        bool IsBorder(int own, in ReliefPatch p, in ReliefCorner from, in ReliefCorner to, in ReliefCorner across)
        {
            var along = to.Position - from.Position;
            var inwards = across.Position - from.Position;
            inwards -= along * (Vector3.Dot(inwards, along) / along.LengthSquared);
            var outwards = -inwards * (Past / MathF.Max(inwards.Length, 1e-6f));
            Span<float> places = [0.12f, 0.5f, 0.88f];
            foreach (var place in places)
            {
                var next = Next(p, from.Position + along * place + outwards);
                if (next < 0) return true;
                surfaces[Surface(own)] = Surface(next);
            }
            return false;
        }

        // The other patch that has the point too, facing the same way and with the same place of the texture on it, or -1.
        int Next(in ReliefPatch p, Vector3 point)
        {
            if (!cells.TryGetValue(Cell(point), out var near)) return -1;
            var (own, _) = p.At(point);
            foreach (var i in near)
            {
                ref readonly var other = ref patches[i];
                var (there, inside) = other.At(point);
                if (!inside || Vector3.Dot(there.Normal, own.Normal) < 0.94f || (there.Position - point).LengthSquared > 0.006f * 0.006f) continue;
                var off = there.Uv - own.Uv;
                if (MathF.Abs(off.X - MathF.Round(off.X)) < 0.02f && MathF.Abs(off.Y - MathF.Round(off.Y)) < 0.02f) return i;
            }
            return -1;
        }

        static Vector3i Cell(Vector3 p) => new((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));
        static Vector3i Rounded(Vector3 p) => new((int)MathF.Round(p.X * 500f), (int)MathF.Round(p.Y * 500f), (int)MathF.Round(p.Z * 500f));
    }

    // The surface at the point of the patch's plane closest to this one, and whether that's inside the patch.
    private readonly (ReliefCorner Surface, bool Inside) At(Vector3 point)
    {
        var (ab, ac, ap) = (B.Position - A.Position, C.Position - A.Position, point - A.Position);
        var (bb, bc, cc, pb, pc) = (Vector3.Dot(ab, ab), Vector3.Dot(ab, ac), Vector3.Dot(ac, ac), Vector3.Dot(ap, ab), Vector3.Dot(ap, ac));
        var scale = 1f / (bb * cc - bc * bc);
        var (b, c) = ((cc * pb - bc * pc) * scale, (bb * pc - bc * pb) * scale);
        var a = 1f - b - c;
        var normal = A.Normal * a + B.Normal * b + C.Normal * c;
        return (new ReliefCorner
        {
            Position = A.Position * a + B.Position * b + C.Position * c, Uv = A.Uv * a + B.Uv * b + C.Uv * c,
            Normal = normal.LengthSquared > 1e-6f ? Vector3.Normalize(normal) : A.Normal
        }, a >= -1e-3f && b >= -1e-3f && c >= -1e-3f);
    }
}
