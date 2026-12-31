using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Editor.Mcp;

/// <summary>
///     A level part of a model that things can stand on. <see cref="At" /> lies on it, <see cref="Middle" /> is the middle of
///     the rectangle around it, and <see cref="Free" /> the height above <see cref="At" /> up to the model's next part.
/// </summary>
internal readonly record struct LevelSurface(Vector3 At, Vector2 Middle, Vector2 Size, float Area, float Free)
{
    private const float LevelNormal = 0.985f;
    private const float SameHeight = 0.01f;
    private const float SmallestCell = 0.04f; // gaps between boards are narrower
    private const float Reach = 0.75f; // in cells, of a triangle past its edges
    private const int MostCells = 300_000;

    /// <summary>The surfaces of a mesh placed by <paramref name="matrix" />, largest first. Their rectangles are turned by <paramref name="yaw" /> degrees.</summary>
    public static List<LevelSurface> Of(CookedMesh mesh, in Matrix4 matrix, float yaw, float minArea, float minFree)
    {
        // In a frame that's turned as the model is, where the rectangles are straight.
        var straight = matrix * Matrix4.CreateRotationY(-MathHelper.DegreesToRadians(yaw));
        var back = Matrix4.CreateRotationY(MathHelper.DegreesToRadians(yaw));
        var vertices = new Vector3[mesh.VertexCount];
        for (var i = 0; i < vertices.Length; i++) vertices[i] = Vector3.TransformPosition(mesh.DequantizePosition(i), straight);

        var all = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        var (first, count) = mesh.Lods.Length > 0 ? ((int)mesh.Lods[0].SubmeshOffset, (int)mesh.Lods[0].SubmeshCount) : (0, mesh.Submeshes.Length);
        foreach (var submesh in mesh.Submeshes.AsSpan(first, count))
            for (var i = submesh.IndexOffset; i + 2 < submesh.IndexOffset + submesh.IndexCount; i += 3)
                all.Add((vertices[mesh.Indices[i]], vertices[mesh.Indices[i + 1]], vertices[mesh.Indices[i + 2]]));

        var level = new List<(Vector3 A, Vector3 B, Vector3 C, float Area, float Y)>();
        var sum = 0f;
        foreach (var (a, b, c) in all)
        {
            var cross = Vector3.Cross(b - a, c - a);
            var area = cross.Length * 0.5f;
            if (area < 1e-6f || cross.Y < LevelNormal * 2f * area) continue;
            level.Add((a, b, c, area, (a.Y + b.Y + c.Y) / 3f));
            sum += area;
        }
        level.Sort((l, r) => l.Y.CompareTo(r.Y));

        // Triangles at one height that share a cell belong together.
        var cell = MathF.Max(SmallestCell, MathF.Sqrt(sum / MostCells));
        var parent = new int[level.Count];
        var cells = new Dictionary<(int X, int Z), int>();
        for (var i = 0; i < level.Count; i++)
        {
            parent[i] = i;
            if (i > 0 && level[i].Y - level[i - 1].Y > SameHeight) cells.Clear();
            var (a, b, c, _, _) = level[i];
            var (min, max) = (Vector3.ComponentMin(a, Vector3.ComponentMin(b, c)) / cell, Vector3.ComponentMax(a, Vector3.ComponentMax(b, c)) / cell);
            for (var z = (int)MathF.Floor(min.Z - Reach); z <= (int)MathF.Floor(max.Z + Reach); z++)
            for (var x = (int)MathF.Floor(min.X - Reach); x <= (int)MathF.Floor(max.X + Reach); x++)
            {
                if (!Touches(a.Xz, b.Xz, c.Xz, new Vector2(x + 0.5f, z + 0.5f) * cell, cell * Reach)) continue;
                if (cells.TryGetValue((x, z), out var other)) parent[Root(i)] = Root(other);
                else cells[(x, z)] = i;
            }
        }

        var found = new List<LevelSurface>();
        foreach (var part in Enumerable.Range(0, level.Count).GroupBy(Root))
        {
            var area = part.Sum(i => level[i].Area);
            if (area < minArea) continue;
            var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
            foreach (var i in part)
                foreach (var corner in (ReadOnlySpan<Vector3>)[level[i].A, level[i].B, level[i].C])
                    (min, max) = (Vector2.ComponentMin(min, corner.Xz), Vector2.ComponentMax(max, corner.Xz));
            // The place with the most room: a floor's largest piece may be under a table.
            var (at, free) = (Vector3.Zero, -1f);
            foreach (var i in part.OrderByDescending(i => level[i].Area).Take(6))
            {
                var middle = (level[i].A + level[i].B + level[i].C) / 3f;
                var above = FreeAbove(middle);
                if (above > free) (at, free) = (middle, above);
            }
            if (free < minFree) continue;
            var center = Vector3.TransformPosition(new Vector3((min.X + max.X) * 0.5f, 0f, (min.Y + max.Y) * 0.5f), back);
            found.Add(new LevelSurface(Vector3.TransformPosition(at, back), center.Xz, max - min, area, free));
        }
        found.Sort((l, r) => r.Area.CompareTo(l.Area));
        return found;

        int Root(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }

        float FreeAbove(Vector3 from)
        {
            var nearest = float.PositiveInfinity;
            foreach (var (a, b, c) in all)
            {
                var (ab, ac, ap) = (b.Xz - a.Xz, c.Xz - a.Xz, from.Xz - a.Xz);
                var whole = ab.X * ac.Y - ab.Y * ac.X;
                if (MathF.Abs(whole) < 1e-9f) continue;
                var (u, v) = ((ap.X * ac.Y - ap.Y * ac.X) / whole, (ab.X * ap.Y - ab.Y * ap.X) / whole);
                if (u < 0f || v < 0f || u + v > 1f) continue;
                var height = a.Y + (b.Y - a.Y) * u + (c.Y - a.Y) * v - from.Y;
                if (height > 0.003f && height < nearest) nearest = height;
            }
            return nearest;
        }
    }

    // Whether a triangle comes within a margin of a place.
    private static bool Touches(Vector2 a, Vector2 b, Vector2 c, Vector2 at, float margin)
    {
        var turn = MathF.Sign((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X));
        return Side(a, b) && Side(b, c) && Side(c, a);

        bool Side(Vector2 from, Vector2 to)
        {
            var along = to - from;
            return turn * (along.X * (at.Y - from.Y) - along.Y * (at.X - from.X)) >= -margin * along.Length;
        }
    }
}
