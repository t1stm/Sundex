using OpenTK.Mathematics;

namespace Sundex.Editor.Mcp;

/// <summary>Cuts away what lies in the same place as another surface of the model, which would flicker between the two.</summary>
internal sealed partial class ModelBuilder
{
    // Surfaces closer than this are in the same place.
    private const float SamePlace = 0.002f;
    private const float GlassLift = 0.004f;
    private const float SmallestOverlap = 2e-5f;
    private const float CellSize = 0.25f;

    private readonly record struct Corner(Vector3 Position, Vector3 Normal, Vector4 Tangent, Vector2 Uv);

    private sealed record FlatFace(string Material, int Order, int FirstIndex, int IndexCount, Corner[] Corners, Vector3 Normal, Vector3 Min, Vector3 Max);

    private readonly List<(string Material, int FirstVertex, int Count, int FirstIndex, int IndexCount, bool Mirrored)> _faces = [];

    /// <summary>Of two surfaces in the same place the one that was added last stays, as details come after what they're on.</summary>
    private void CutOverlaps()
    {
        var cells = new Dictionary<(int, int, int), List<FlatFace>>();
        var flats = new List<FlatFace>();
        for (var i = 0; i < _faces.Count; i++)
        {
            var face = _faces[i];
            // Cutouts are seldom solid where they lie on something.
            if (_finishes[face.Material].Material.Cutout || Flat(face, i) is not { } flat) continue;
            flats.Add(flat);
            foreach (var cell in Cells(flat))
            {
                if (!cells.TryGetValue(cell, out var list)) cells[cell] = list = [];
                list.Add(flat);
            }
        }

        var cutIndices = new Dictionary<string, List<(int First, int Count)>>();
        var pieces = new List<(string Material, Corner[] Corners)>();
        foreach (var face in flats)
        {
            var isGlass = IsGlass(face);
            var rest = new List<Corner[]> { face.Corners };
            var isCut = false;
            foreach (var other in Cells(face).SelectMany(cell => cells.GetValueOrDefault(cell) ?? []).Distinct())
            {
                if (IsGlass(other) ? !isGlass || other.Order <= face.Order : !isGlass && other.Order <= face.Order) continue;
                if (Vector3.Dot(face.Normal, other.Normal) < 0.9999f || other.Corners.Any(c => MathF.Abs(Vector3.Dot(c.Position - face.Corners[0].Position, face.Normal)) > SamePlace)) continue;
                if (Area(Inside(face.Corners, other, face.Normal)) < SmallestOverlap) continue;
                isCut = true;
                if (isGlass && !IsGlass(other))
                {
                    // Glass on something solid goes in front of it.
                    rest = [[.. face.Corners.Select(c => c with { Position = c.Position + face.Normal * GlassLift })]];
                    break;
                }
                rest = [.. rest.SelectMany(piece => Outside(piece, other, face.Normal))];
            }
            if (!isCut) continue;
            if (!cutIndices.TryGetValue(face.Material, out var gone)) cutIndices[face.Material] = gone = [];
            gone.Add((face.FirstIndex, face.IndexCount));
            pieces.AddRange(rest.Select(piece => (face.Material, piece)));
        }

        foreach (var (material, gone) in cutIndices)
        {
            var indices = _surfaces[material].Indices;
            // Faces were added in order, so from the last one on their indices stay where they were.
            for (var i = gone.Count - 1; i >= 0; i--) indices.RemoveRange(gone[i].First, gone[i].Count);
        }
        foreach (var (material, corners) in pieces)
        {
            var surface = _surfaces[material];
            var first = (uint)surface.Positions.Count;
            foreach (var corner in corners)
            {
                surface.Positions.Add(corner.Position);
                surface.Normals.Add(corner.Normal);
                surface.Tangents.Add(corner.Tangent);
                surface.Uvs.Add(corner.Uv);
            }
            for (var i = 1u; i + 1 < corners.Length; i++) surface.Indices.AddRange([first, first + i, first + i + 1]);
        }
        foreach (var name in _surfaces.Where(s => s.Value.Indices.Count == 0).Select(s => s.Key).ToArray()) _surfaces.Remove(name);
        _faces.Clear();

        bool IsGlass(FlatFace face) => _finishes[face.Material].Material.Opacity < 1f;
    }

    private FlatFace? Flat((string Material, int FirstVertex, int Count, int FirstIndex, int IndexCount, bool Mirrored) face, int order)
    {
        var surface = _surfaces[face.Material];
        var corners = new Corner[face.Count];
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        for (var i = 0; i < corners.Length; i++)
        {
            // Counterclockwise from outside, which a mirrored part has the other way around.
            var v = face.FirstVertex + (face.Mirrored ? corners.Length - 1 - i : i);
            corners[i] = new Corner(surface.Positions[v], surface.Normals[v], surface.Tangents[v], surface.Uvs[v]);
            (min, max) = (Vector3.ComponentMin(min, corners[i].Position), Vector3.ComponentMax(max, corners[i].Position));
        }
        var normal = Vector3.Zero;
        for (var i = 1; i + 1 < corners.Length; i++) normal += Vector3.Cross(corners[i].Position - corners[0].Position, corners[i + 1].Position - corners[0].Position);
        if (normal.Length < SmallestOverlap) return null;
        normal.Normalize();
        // A twisted face has no plane to compare.
        return corners.Any(c => MathF.Abs(Vector3.Dot(c.Position - corners[0].Position, normal)) > SamePlace / 2f) ? null : new FlatFace(face.Material, order, face.FirstIndex, face.IndexCount, corners, normal, min, max);
    }

    // The boxes of space that a face goes through.
    private static IEnumerable<(int, int, int)> Cells(FlatFace face)
    {
        var (min, max) = ((face.Min - new Vector3(SamePlace)) / CellSize, (face.Max + new Vector3(SamePlace)) / CellSize);
        for (var x = (int)MathF.Floor(min.X); x <= (int)MathF.Floor(max.X); x++)
        for (var y = (int)MathF.Floor(min.Y); y <= (int)MathF.Floor(max.Y); y++)
        for (var z = (int)MathF.Floor(min.Z); z <= (int)MathF.Floor(max.Z); z++)
            if (MathF.Abs(Vector3.Dot(new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * CellSize - face.Corners[0].Position, face.Normal)) < CellSize * 0.9f) yield return (x, y, z);
    }

    private static Corner[] Inside(Corner[] piece, FlatFace other, Vector3 normal)
    {
        for (var i = 0; i < other.Corners.Length && piece.Length > 0; i++) piece = Clip(piece, other, i, normal, 1f);
        return piece;
    }

    /// <summary>The parts of a convex piece that another convex face doesn't cover.</summary>
    private static IEnumerable<Corner[]> Outside(Corner[] piece, FlatFace other, Vector3 normal)
    {
        if (Area(Inside(piece, other, normal)) < SmallestOverlap)
        {
            yield return piece;
            yield break;
        }
        for (var i = 0; i < other.Corners.Length && piece.Length > 0; i++)
        {
            var outer = Clip(piece, other, i, normal, -1f);
            if (Area(outer) > 1e-7f) yield return outer;
            piece = Clip(piece, other, i, normal, 1f);
        }
    }

    // Keeps what's on the inner (1) or outer (-1) side of an edge.
    private static Corner[] Clip(Corner[] piece, FlatFace other, int edge, Vector3 normal, float side)
    {
        var from = other.Corners[edge].Position;
        var along = other.Corners[(edge + 1) % other.Corners.Length].Position - from;
        if (along.LengthSquared < 1e-10f) return side > 0f ? piece : [];
        var inward = Vector3.Normalize(Vector3.Cross(normal, along)) * side;
        var kept = new List<Corner>(piece.Length + 1);
        for (var i = 0; i < piece.Length; i++)
        {
            var (a, b) = (piece[i], piece[(i + 1) % piece.Length]);
            var (da, db) = (Vector3.Dot(a.Position - from, inward), Vector3.Dot(b.Position - from, inward));
            if (da >= 0f) kept.Add(a);
            if (da >= 0f == db >= 0f) continue;
            var t = da / (da - db);
            kept.Add(new Corner(Vector3.Lerp(a.Position, b.Position, t), Vector3.Normalize(Vector3.Lerp(a.Normal, b.Normal, t)), new Vector4(Vector3.Normalize(Vector3.Lerp(a.Tangent.Xyz, b.Tangent.Xyz, t)), a.Tangent.W), Vector2.Lerp(a.Uv, b.Uv, t)));
        }
        return kept.Count < 3 ? [] : [.. kept];
    }

    private static float Area(Corner[] piece)
    {
        var sum = Vector3.Zero;
        for (var i = 1; i + 1 < piece.Length; i++) sum += Vector3.Cross(piece[i].Position - piece[0].Position, piece[i + 1].Position - piece[0].Position);
        return sum.Length / 2f;
    }
}
