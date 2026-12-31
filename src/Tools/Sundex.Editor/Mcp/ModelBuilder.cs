using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Mcp;

internal enum PartShape
{
    Box,
    Cylinder,
    Sphere,
    Lathe,
    Extrude,
    Wall,
    Walls,
    Roof,
    Tube,
    Card,
    Mesh
}

internal enum RoofStyle
{
    Gable,
    Hip,
    Shed
}

internal enum OpeningFill
{
    None,
    Window,
    Door
}

internal sealed class ModelMaterial
{
    public string Name { get; set; } = "";

    [Description("\"#rrggbb\". With a texture it tints it: leave it out for the texture's own colour.")]
    public string? Color { get; set; }

    [Description("A CC0 texture, \"polyhaven:<name>\" or \"ambientcg:<id>\" from search_cc0, or the path of an image file")]
    public string? Texture { get; set; }

    [Description("Metres that the texture spans. The real size of the texture if left out.")]
    public float? TileMeters { get; set; }

    [Description("0..1. With a texture it scales the texture's.")]
    public float? Roughness { get; set; }

    [Description("0 or 1. With a texture the texture's own counts.")]
    public float? Metallic { get; set; }

    [Description("\"#rrggbb\" of the light it gives off, for lamps and lit windows")]
    public string? Emissive { get; set; }

    public float EmissiveStrength { get; set; } = 1f;

    [Description("Give the light off only at night")]
    public bool Night { get; set; }

    [Description("Below 1 it's see-through, as glass is. Dark opaque glass looks better in windows with nothing behind them.")]
    public float Opacity { get; set; } = 1f;

    [Description("Cut out by the texture's alpha")]
    public bool Cutout { get; set; }
}

internal sealed class WallOpening
{
    [Description("Walls only: Front (+Z), Back (-Z), Left (-X) or Right (+X)")]
    public string Side { get; set; } = "Front";

    [Description("Metres from the middle of the wall to the middle of the opening, to the right as seen from outside")]
    public float X { get; set; }

    [Description("Metres from the bottom of the wall to the bottom of the opening")]
    public float Y { get; set; }

    public float Width { get; set; } = 1f;
    public float Height { get; set; } = 1.3f;

    [Description("Rounds the top off")]
    public bool Arch { get; set; }

    public OpeningFill Fill { get; set; } = OpeningFill.Window;

    [Description("Window: panes across and up, [2, 3]")]
    public int[]? Panes { get; set; }

    [Description("Material of the frame, or of the door's leaf")]
    public string? Frame { get; set; }

    [Description("Material of the glass. Dark opaque glass if left out.")]
    public string? Glass { get; set; }

    [Description("Whether there's light behind the window at night. Some have it if left out.")]
    public bool? Lit { get; set; }

    [Description("Material of shutters beside it, none if left out")]
    public string? Shutters { get; set; }

    [Description("Material of a trim around it and a sill below, none if left out")]
    public string? Trim { get; set; }

    [Description("Metres that the window or door sits behind the face of the wall")]
    public float Recess { get; set; } = 0.12f;
}

internal sealed class PartRepeat
{
    public int Count { get; set; } = 1;

    [Description("[x, y, z] metres from one to the next")]
    public float[] Step { get; set; } = [1f, 0f, 0f];

    [Description("0..1: turns, shifts and sizes each one a bit differently, for goods, logs, books or stones. 0.3 is untidy, 1 a heap.")]
    public float Jitter { get; set; }
}

/// <summary>One shape of a model. Most fields matter to only some shapes.</summary>
internal sealed class ModelPart
{
    [Description("""
        Box: 'size' [x, y, z], standing on 'position'; 'bevel'.
        Cylinder: 'radius', 'topRadius' (0 is a cone), 'height', 'sides'.
        Sphere: 'radius' around 'position'; 'scale' flattens it.
        Lathe: 'points' [[radius, y],...] from bottom to top turned about Y, for vases, columns, bells, fountains.
        Extrude: 'points' [[x, z],...] an outline seen from above, pulled up by 'height'.
        Wall: 'size' [length, height, thickness] along X facing +Z, with 'openings'.
        Walls: four walls around 'size' [x, y, z] (outside), 'thickness', with 'openings' by side.
        Roof: over 'size' [x, rise, z], its eaves at the height of 'position', 'style' Gable (ridge along X), Hip or Shed (rises to -Z), 'overhang', 'thickness', 'gableMaterial', 'rafterMaterial', 'gutterMaterial'. The eaves come down below 'position' by overhang * rise / half the depth.
        Tube: along 'points' [[x, y, z],...], 'radius', 'sides': pipes, rails, cables, branches.
        Card: a flat 'size' [width, height] facing +Z, seen from both sides: signs, cloth, foliage. It shows its texture once and whole, unless the material has 'tileMeters'.
        Mesh: 'points' [[x, y, z],...] and 'triangles' [a, b, c, a, b, c,...], counterclockwise from outside.
        """)]
    public PartShape Shape { get; set; }

    [Description("The name of one of the materials. The first one if left out.")]
    public string? Material { get; set; }

    public float[]? Position { get; set; }

    [Description("Euler degrees [x, y, z]")]
    public float[]? Rotation { get; set; }

    public float[]? Scale { get; set; }
    public PartRepeat? Repeat { get; set; }

    [Description("A second repeat, for grids")]
    public PartRepeat? RepeatAcross { get; set; }

    public float[]? Size { get; set; }
    public float Radius { get; set; } = 0.5f;
    public float? TopRadius { get; set; }
    public float Height { get; set; } = 1f;
    public int Sides { get; set; } = 16;
    public float Bevel { get; set; }
    public float Thickness { get; set; } = 0.2f;
    public float[][]? Points { get; set; }
    public int[]? Triangles { get; set; }
    public WallOpening[]? Openings { get; set; }
    public RoofStyle Style { get; set; }
    public float Overhang { get; set; } = 0.4f;
    public string? GableMaterial { get; set; }

    [Description("Roof: material of the rafters that show below the eaves, none if left out")]
    public string? RafterMaterial { get; set; }

    [Description("Roof: material of gutters along the eaves with downpipes to the ground (y = 0 of the model), none if left out")]
    public string? GutterMaterial { get; set; }

    [Description("Turns the texture by 90 degrees, such as for planks that run the other way")]
    public bool TurnTexture { get; set; }

    [Description("Shows the whole texture once on each flat face, such as a sign or a book cover on a Box or a Card")]
    public bool FitTexture { get; set; }

    [Description("Off, things go through this part with colliders Convex and TriMesh: cloth, leaves, ropes. The rest of the model still collides.")]
    public bool Collides { get; set; } = true;
}

/// <summary>Builds a model from simple parts and writes it as glTF. Textures run in metres over every part, so they fit at the seams.</summary>
internal sealed partial class ModelBuilder
{
    /// <summary>A material with the maps that were found for it.</summary>
    // Deeper relief than this would cover what stands out from the walls, in metres.
    private const float MostRelief = 0.03f;

    public readonly record struct Finish(ModelMaterial Material, TextureMaps? Maps, bool Collides = true);

    private const int MaxVertices = 600_000;
    private const string DarkGlass = "dark glass";
    private const string LitGlass = "lit glass";

    private sealed class Surface
    {
        public readonly List<Vector3> Positions = [];
        public readonly List<Vector3> Normals = [];
        public readonly List<Vector4> Tangents = [];
        public readonly List<Vector2> Uvs = [];
        public readonly List<uint> Indices = [];
    }

    private readonly Dictionary<string, Finish> _finishes;
    private readonly Dictionary<string, Surface> _surfaces = [];
    private readonly string _first;
    private Matrix4 _transform = Matrix4.Identity;
    private Matrix3 _normalTransform = Matrix3.Identity;
    private bool _mirrored;
    private bool _turned;
    private bool _fits;
    private bool _collides = true;
    private string _material;
    private int _vertices;

    public ModelBuilder(IReadOnlyList<Finish> finishes)
    {
        if (finishes.Count == 0) throw new ArgumentException("A model needs at least one material.");
        _finishes = new Dictionary<string, Finish>(StringComparer.OrdinalIgnoreCase);
        foreach (var finish in finishes) _finishes[finish.Material.Name] = finish;
        _first = _material = finishes[0].Material.Name;
        _finishes.TryAdd(DarkGlass, new Finish(new ModelMaterial { Name = DarkGlass, Color = "#20262a", Roughness = 0.06f, Metallic = 0.25f }, null));
        _finishes.TryAdd(LitGlass, new Finish(new ModelMaterial { Name = LitGlass, Color = "#20262a", Roughness = 0.06f, Metallic = 0.25f, Emissive = "#ff9a48", EmissiveStrength = 0.22f, Night = true }, null));
    }

    public int Triangles => _surfaces.Values.Sum(s => s.Indices.Count) / 3;

    public void Add(ModelPart part)
    {
        var place = Matrix4.CreateScale(Vector(part.Scale, 3, Vector3.One, "scale")) * Turn(Vector(part.Rotation, 3, Vector3.Zero, "rotation"))
                    * Matrix4.CreateTranslation(Vector(part.Position, 3, Vector3.Zero, "position"));
        for (var i = 0; i < Count(part.Repeat); i++)
        for (var j = 0; j < Count(part.RepeatAcross); j++)
        {
            var shift = (part.Repeat is { } a ? Vector(a.Step, 3, Vector3.Zero, "step") * i : Vector3.Zero)
                        + (part.RepeatAcross is { } b ? Vector(b.Step, 3, Vector3.Zero, "step") * j : Vector3.Zero);
            Place(Loose(part, i, j) * place * Matrix4.CreateTranslation(shift));
            (_turned, _fits, _collides) = (part.TurnTexture, part.FitTexture, part.Collides);
            Use(part.Material);
            Emit(part);
            if (_vertices > MaxVertices) throw new ArgumentException($"The model has more than {MaxVertices} corners. Use fewer or simpler parts.");
        }

        static Matrix4 Loose(ModelPart part, int i, int j)
        {
            var jitter = Math.Clamp(MathF.Max(part.Repeat?.Jitter ?? 0f, part.RepeatAcross?.Jitter ?? 0f), 0f, 1f);
            if (jitter == 0f) return Matrix4.Identity;
            var random = new Random(i * 7919 + j * 104729 + 17);
            var step = part.Repeat is { Count: > 1 } ? Vector(part.Repeat.Step, 3, Vector3.Zero, "step").Length : part.RepeatAcross is { Count: > 1 } b ? Vector(b.Step, 3, Vector3.Zero, "step").Length : 0f;
            return Matrix4.CreateScale(1f + Next() * 0.15f) * Matrix4.CreateRotationX(Next() * 0.12f) * Matrix4.CreateRotationZ(Next() * 0.12f) * Matrix4.CreateRotationY(Next() * 0.7f)
                   * Matrix4.CreateTranslation(Next() * step * 0.22f, 0f, Next() * step * 0.22f);

            float Next() => (random.NextSingle() * 2f - 1f) * jitter;
        }

        static int Count(PartRepeat? repeat) => repeat is null ? 1 : Math.Clamp(repeat.Count, 1, 2000);
    }

    private void Emit(ModelPart part)
    {
        var sides = Math.Clamp(part.Sides, 3, 128);
        switch (part.Shape)
        {
            case PartShape.Box:
                var size = Vector(part.Size, 3, Vector3.One, "size");
                Box(new Vector3(-size.X / 2f, 0f, -size.Z / 2f), new Vector3(size.X / 2f, size.Y, size.Z / 2f), part.Bevel);
                break;
            case PartShape.Cylinder:
                Turned([new Vector2(0f, 0f), new Vector2(part.Radius, 0f), new Vector2(part.TopRadius ?? part.Radius, part.Height), new Vector2(0f, part.Height)], sides, false);
                break;
            case PartShape.Sphere:
                var rings = Math.Max(3, sides / 2);
                Turned([.. Enumerable.Range(0, rings + 1).Select(i => new Vector2(MathF.Sin(MathF.PI * i / rings), -MathF.Cos(MathF.PI * i / rings)) * part.Radius)], sides, true);
                break;
            case PartShape.Lathe:
                Turned(Outline(part), sides, false);
                break;
            case PartShape.Extrude:
                Extrude(Outline(part), part.Height);
                break;
            case PartShape.Wall:
                var wall = Vector(part.Size, 3, new Vector3(4f, 3f, 0.2f), "size");
                Wall(wall, part.Openings ?? [], part.Material);
                break;
            case PartShape.Walls:
                Walls(Vector(part.Size, 3, new Vector3(8f, 3f, 6f), "size"), part);
                break;
            case PartShape.Roof:
                Roof(Vector(part.Size, 3, new Vector3(8f, 3f, 6f), "size"), part);
                break;
            case PartShape.Tube:
                Tube([.. (part.Points ?? throw new ArgumentException("A tube needs 'points'.")).Select(p => Vector(p, 3, default, "points"))], part.Radius, Math.Min(sides, 32));
                break;
            case PartShape.Card:
                var card = part.Size is { Length: >= 2 } c ? new Vector2(c[0], c[1]) : Vector2.One;
                Vector3[] corners = [new(-card.X / 2f, 0f, 0f), new(card.X / 2f, 0f, 0f), new(card.X / 2f, card.Y, 0f), new(-card.X / 2f, card.Y, 0f)];
                Vector2[] whole = [new(0f, 1f), new(1f, 1f), new(1f, 0f), new(0f, 0f)];
                // The whole image once, unless it's told how large that is.
                var isTiled = _finishes[_material].Material.TileMeters is not null;
                Face(corners, isTiled ? null : whole);
                Face([corners[1], corners[0], corners[3], corners[2]], isTiled ? null : [whole[1], whole[0], whole[3], whole[2]]);
                break;
            case PartShape.Mesh:
                var points = (part.Points ?? throw new ArgumentException("A mesh needs 'points'.")).Select(p => Vector(p, 3, default, "points")).ToArray();
                var triangles = part.Triangles ?? throw new ArgumentException("A mesh needs 'triangles'.");
                if (triangles.Length % 3 != 0 || triangles.Any(t => t < 0 || t >= points.Length)) throw new ArgumentException("'triangles' are three indices of points each.");
                for (var i = 0; i < triangles.Length; i += 3) Face([points[triangles[i]], points[triangles[i + 1]], points[triangles[i + 2]]]);
                break;
        }
    }

    // ---- Shapes ----

    private void Box(Vector3 min, Vector3 max, float bevel = 0f)
    {
        bevel = Math.Clamp(bevel, 0f, 0.49f * MathF.Min(max.X - min.X, MathF.Min(max.Y - min.Y, max.Z - min.Z)));
        for (var axis = 0; axis < 3; axis++)
        for (var side = -1; side <= 1; side += 2)
        {
            var (u, v) = ((axis + 1) % 3, (axis + 2) % 3);
            var points = new Vector3[4];
            for (var i = 0; i < 4; i++)
            {
                var p = Vector3.Zero;
                p[axis] = side > 0 ? max[axis] : min[axis];
                p[u] = i is 0 or 3 ? min[u] + bevel : max[u] - bevel;
                p[v] = i is 0 or 1 ? min[v] + bevel : max[v] - bevel;
                points[i] = p;
            }
            if (side < 0) Array.Reverse(points);
            Face(points);
        }
        if (bevel <= 0f) return;

        // The slanted strips along the edges, then the corners.
        for (var axis = 0; axis < 3; axis++)
        for (var a = -1; a <= 1; a += 2)
        for (var b = -1; b <= 1; b += 2)
        {
            var (u, v) = ((axis + 1) % 3, (axis + 2) % 3);
            Vector3[] strip = [At(axis, u, v, false, a, b, true), At(axis, u, v, true, a, b, true), At(axis, u, v, true, a, b, false), At(axis, u, v, false, a, b, false)];
            if (a * b > 0) Array.Reverse(strip);
            Face(strip);
        }
        for (var corner = 0; corner < 8; corner++)
        {
            var outer = new Vector3((corner & 1) == 0 ? min.X : max.X, (corner & 2) == 0 ? min.Y : max.Y, (corner & 4) == 0 ? min.Z : max.Z);
            var inner = new Vector3(outer.X + ((corner & 1) == 0 ? bevel : -bevel), outer.Y + ((corner & 2) == 0 ? bevel : -bevel), outer.Z + ((corner & 4) == 0 ? bevel : -bevel));
            Vector3[] triangle = [new(outer.X, inner.Y, inner.Z), new(inner.X, outer.Y, inner.Z), new(inner.X, inner.Y, outer.Z)];
            if (Vector3.Dot(Vector3.Cross(triangle[1] - triangle[0], triangle[2] - triangle[0]), outer - inner) < 0f) Array.Reverse(triangle);
            Face(triangle);
        }

        Vector3 At(int axis, int u, int v, bool end, int a, int b, bool onU)
        {
            var p = Vector3.Zero;
            p[axis] = end ? max[axis] - bevel : min[axis] + bevel;
            p[u] = a > 0 ? max[u] - (onU ? 0f : bevel) : min[u] + (onU ? 0f : bevel);
            p[v] = b > 0 ? max[v] - (onU ? bevel : 0f) : min[v] + (onU ? bevel : 0f);
            return p;
        }
    }

    /// <summary>Turns an outline of (radius, height) about the Y axis. Its sides are smooth around, and up and down too when asked.</summary>
    private void Turned(Vector2[] outline, int sides, bool isSmooth)
    {
        if (outline.Length < 2) throw new ArgumentException("An outline needs at least 2 points.");
        var up = new float[outline.Length];
        for (var i = 1; i < outline.Length; i++) up[i] = up[i - 1] + (outline[i] - outline[i - 1]).Length;
        for (var i = 0; i + 1 < outline.Length; i++)
        {
            var (a, b) = (outline[i], outline[i + 1]);
            if ((b - a).LengthSquared < 1e-10f || a.X <= 0f && b.X <= 0f) continue;
            var (na, nb) = (Slope(a, b), Slope(a, b));
            if (isSmooth)
            {
                if (i > 0) na = Vector2.Normalize(na + Slope(outline[i - 1], a));
                if (i + 2 < outline.Length) nb = Vector2.Normalize(nb + Slope(b, outline[i + 2]));
            }
            var isFlat = MathF.Abs(b.Y - a.Y) < 1e-5f;
            var around = MathF.Max(a.X, b.X) * MathHelper.TwoPi;
            for (var s = 0; s < sides; s++)
            {
                var (from, to) = (Direction(s), Direction(s + 1));
                Vector3[] points = [Ring(a, from), Ring(a, to), Ring(b, to), Ring(b, from)];
                Vector3[] normals = [Tilt(na, from), Tilt(na, to), Tilt(nb, to), Tilt(nb, from)];
                Vector2[]? uvs = null;
                if (!isFlat)
                {
                    var (u0, u1) = (around * s / sides, around * (s + 1) / sides);
                    uvs = [new(u0, -up[i]), new(u1, -up[i]), new(u1, -up[i + 1]), new(u0, -up[i + 1])];
                }
                if (a.X <= 1e-6f) (points, normals, uvs) = (Without(points, 1), Without(normals, 1), uvs is null ? null : Without(uvs, 1));
                else if (b.X <= 1e-6f) (points, normals, uvs) = (Without(points, 3), Without(normals, 3), uvs is null ? null : Without(uvs, 3));
                Face(points, uvs, normals, uvsInMetres: true);
            }
        }

        static Vector2 Slope(Vector2 a, Vector2 b) => Vector2.Normalize(new Vector2(b.Y - a.Y, a.X - b.X));
        Vector2 Direction(int s) => new(MathF.Sin(MathHelper.TwoPi * s / sides), MathF.Cos(MathHelper.TwoPi * s / sides));
        static Vector3 Ring(Vector2 p, Vector2 d) => new(d.X * p.X, p.Y, d.Y * p.X);
        static Vector3 Tilt(Vector2 n, Vector2 d) => new(d.X * n.X, n.Y, d.Y * n.X);
        static T[] Without<T>(T[] all, int index) => [.. all.Where((_, i) => i != index)];
    }

    private void Extrude(Vector2[] outline, float height)
    {
        if (outline.Length < 3) throw new ArgumentException("An outline needs at least 3 points.");
        // Counterclockwise seen from above, where z points down.
        if (Area(outline) > 0f) Array.Reverse(outline);
        for (var i = 0; i < outline.Length; i++)
        {
            var (a, b) = (outline[i], outline[(i + 1) % outline.Length]);
            Face([new(a.X, 0f, a.Y), new(b.X, 0f, b.Y), new(b.X, height, b.Y), new(a.X, height, a.Y)]);
        }
        foreach (var (a, b, c) in Triangulated(outline))
        {
            Face([new(a.X, height, a.Y), new(b.X, height, b.Y), new(c.X, height, c.Y)]);
            Face([new(c.X, 0f, c.Y), new(b.X, 0f, b.Y), new(a.X, 0f, a.Y)]);
        }
    }

    private void Walls(Vector3 size, ModelPart part)
    {
        var place = _transform;
        var thickness = Math.Clamp(part.Thickness, 0.02f, MathF.Min(size.X, size.Z) * 0.45f);
        ReadOnlySpan<(string Side, float Turn, float Length, float Away)> sides =
        [
            ("Front", 0f, size.X, size.Z / 2f), ("Back", 180f, size.X, size.Z / 2f), ("Left", -90f, size.Z, size.X / 2f), ("Right", 90f, size.Z, size.X / 2f)
        ];
        foreach (var opening in part.Openings ?? [])
            if (opening.Side.ToLowerInvariant() is not ("front" or "back" or "left" or "right")) throw new ArgumentException($"'{opening.Side}' isn't a side: Front, Back, Left or Right.");
        foreach (var (side, turn, length, away) in sides)
        {
            Place(Matrix4.CreateTranslation(0f, 0f, away - thickness / 2f) * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(turn)) * place);
            Wall(new Vector3(length, size.Y, thickness), [.. (part.Openings ?? []).Where(o => o.Side.Equals(side, StringComparison.OrdinalIgnoreCase))], part.Material);
        }
        Place(place);
    }

    /// <summary>A wall along X that faces +Z, with its middle at the origin and openings cut through.</summary>
    private void Wall(Vector3 size, WallOpening[] openings, string? material)
    {
        var (left, right, half) = (-size.X / 2f, size.X / 2f, size.Z / 2f);
        var cuts = openings.Select(o =>
        {
            var cut = (X0: o.X - o.Width / 2f, X1: o.X + o.Width / 2f, Y0: o.Y, Y1: o.Y + o.Height);
            if (o.Width <= 0f || o.Height <= 0f || cut.X0 < left - 1e-3f || cut.X1 > right + 1e-3f || cut.Y0 < -1e-3f || cut.Y1 > size.Y + 1e-3f)
                throw new ArgumentException($"The opening at x {o.X}, y {o.Y} ({o.Width} x {o.Height}) isn't within its wall of {size.X} x {size.Y}.");
            return cut;
        }).ToArray();
        var xs = cuts.SelectMany(c => (float[])[c.X0, c.X1]).Append(left).Append(right).Select(x => Math.Clamp(x, left, right)).Distinct().Order().ToArray();
        var ys = cuts.SelectMany(c => (float[])[c.Y0, c.Y1]).Append(0f).Append(size.Y).Select(y => Math.Clamp(y, 0f, size.Y)).Distinct().Order().ToArray();
        for (var i = 0; i + 1 < xs.Length; i++)
        for (var j = 0; j + 1 < ys.Length; j++)
        {
            var middle = new Vector2((xs[i] + xs[i + 1]) / 2f, (ys[j] + ys[j + 1]) / 2f);
            if (cuts.Any(c => middle.X > c.X0 && middle.X < c.X1 && middle.Y > c.Y0 && middle.Y < c.Y1)) continue;
            FrontAndBack(xs[i], xs[i + 1], ys[j], ys[j + 1]);
        }
        Face([new(right, 0f, half), new(right, 0f, -half), new(right, size.Y, -half), new(right, size.Y, half)]);
        Face([new(left, 0f, -half), new(left, 0f, half), new(left, size.Y, half), new(left, size.Y, -half)]);
        Face([new(left, size.Y, half), new(right, size.Y, half), new(right, size.Y, -half), new(left, size.Y, -half)]);
        Face([new(left, 0f, -half), new(right, 0f, -half), new(right, 0f, half), new(left, 0f, half)]);

        for (var n = 0; n < cuts.Length; n++)
        {
            Use(material);
            var (opening, (x0, x1, y0, y1)) = (openings[n], cuts[n]);
            var radius = opening.Arch ? MathF.Min(opening.Width / 2f, opening.Height) : 0f;
            var spring = y1 - radius;
            Face([new(x0, y0, half), new(x0, y0, -half), new(x0, spring, -half), new(x0, spring, half)]);
            Face([new(x1, y0, -half), new(x1, y0, half), new(x1, spring, half), new(x1, spring, -half)]);
            if (y0 > 1e-3f) Face([new(x0, y0, half), new(x1, y0, half), new(x1, y0, -half), new(x0, y0, -half)]);
            if (!opening.Arch) Face([new(x0, y1, -half), new(x1, y1, -half), new(x1, y1, half), new(x0, y1, half)]);
            else
            {
                const int steps = 14;
                for (var s = 0; s < steps; s++)
                {
                    var (a, b) = (OnArch(s), OnArch(s + 1));
                    Face([new(a.X, a.Y, half), new(b.X, b.Y, half), new(b.X, y1, half), new(a.X, y1, half)]);
                    Face([new(b.X, b.Y, -half), new(a.X, a.Y, -half), new(a.X, y1, -half), new(b.X, y1, -half)]);
                    Face([new(a.X, a.Y, -half), new(b.X, b.Y, -half), new(b.X, b.Y, half), new(a.X, a.Y, half)]);
                }

                Vector2 OnArch(int s)
                {
                    var angle = MathF.PI * (1f - (float)s / steps);
                    return new Vector2(opening.X + MathF.Cos(angle) * opening.Width / 2f, spring + MathF.Sin(angle) * radius);
                }
            }
            Fill(opening, x0, x1, y0, y1, half, size.Z);
        }
        Use(material);

        void FrontAndBack(float x0, float x1, float y0, float y1)
        {
            Face([new(x0, y0, half), new(x1, y0, half), new(x1, y1, half), new(x0, y1, half)]);
            Face([new(x1, y0, -half), new(x0, y0, -half), new(x0, y1, -half), new(x1, y1, -half)]);
        }
    }

    private void Fill(WallOpening opening, float x0, float x1, float y0, float y1, float front, float thickness)
    {
        var face = front - Math.Clamp(opening.Recess, 0f, MathF.Max(0f, thickness - 0.05f));
        var bar = Math.Clamp(opening.Width * 0.06f, 0.03f, 0.08f);
        if (opening.Fill == OpeningFill.Window)
        {
            Use(opening.Frame);
            Frame(face, 0.06f);
            var panes = opening.Panes is { Length: 2 } p ? p : [2, 2];
            var mullion = bar * 0.55f;
            for (var i = 1; i < Math.Clamp(panes[0], 1, 20); i++)
            {
                var x = float.Lerp(x0, x1, (float)i / panes[0]);
                Box(new Vector3(x - mullion / 2f, y0 + bar, face - 0.045f), new Vector3(x + mullion / 2f, y1 - bar * 0.5f, face - 0.012f));
            }
            for (var i = 1; i < Math.Clamp(panes[1], 1, 20); i++)
            {
                var y = float.Lerp(y0, y1, (float)i / panes[1]);
                Box(new Vector3(x0 + bar, y - mullion / 2f, face - 0.045f), new Vector3(x1 - bar, y + mullion / 2f, face - 0.012f));
            }
            var place = Vector3.TransformPosition(new Vector3(x0, y0, face), _transform);
            var isLit = opening.Lit ?? (uint)((int)MathF.Round(place.X * 4f) * 73856093 ^ (int)MathF.Round(place.Y * 4f) * 19349663 ^ (int)MathF.Round(place.Z * 4f) * 83492791) % 7919 % 5 < 2;
            Use(opening.Glass ?? (isLit ? LitGlass : DarkGlass));
            // Its corners reach into the wall above an arch, which is thicker.
            Face([new(x0, y0, face - 0.03f), new(x1, y0, face - 0.03f), new(x1, y1, face - 0.03f), new(x0, y1, face - 0.03f)]);
        }
        else if (opening.Fill == OpeningFill.Door)
        {
            Use(opening.Trim ?? opening.Frame);
            Frame(face + 0.02f, 0.1f);
            Use(opening.Frame);
            Box(new Vector3(x0 + bar, y0 + 0.01f, face - 0.06f), new Vector3(x1 - bar, y1 - (opening.Arch ? 0f : bar), face - 0.01f));
            // Raised panels, and a knob.
            var (inset, half) = ((opening.Width - 2f * bar) * 0.16f, y0 + opening.Height * 0.45f);
            foreach (var (from, to) in (ReadOnlySpan<(float, float)>)[(y0 + 0.18f, half - 0.07f), (half + 0.07f, y1 - (opening.Arch ? opening.Width * 0.5f : 0.2f))])
                if (to - from > 0.15f) Box(new Vector3(x0 + bar + inset, from, face - 0.02f), new Vector3(x1 - bar - inset, to, face + 0.008f), 0.012f);
            Box(new Vector3(x1 - bar - inset * 0.6f - 0.02f, half - 0.02f, face - 0.01f), new Vector3(x1 - bar - inset * 0.6f + 0.02f, half + 0.02f, face + 0.05f), 0.01f);
        }

        if (opening.Trim is not null)
        {
            Use(opening.Trim);
            var (wide, proud) = (Math.Clamp(opening.Width * 0.12f, 0.08f, 0.18f), front + 0.035f);
            Box(new Vector3(x0 - wide, y0, front - 0.01f), new Vector3(x0, y1 - (opening.Arch ? opening.Width / 2f : 0f), proud));
            Box(new Vector3(x1, y0, front - 0.01f), new Vector3(x1 + wide, y1 - (opening.Arch ? opening.Width / 2f : 0f), proud));
            if (!opening.Arch) Box(new Vector3(x0 - wide, y1, front - 0.01f), new Vector3(x1 + wide, y1 + wide, proud));
            else
            {
                const int steps = 14;
                var (middle, inner, outer) = (new Vector2(opening.X, y1 - opening.Width / 2f), opening.Width / 2f, opening.Width / 2f + wide);
                for (var s = 0; s < steps; s++)
                {
                    var (a, b) = (Around(s), Around(s + 1));
                    Face([At(a, outer, proud), At(a, inner, proud), At(b, inner, proud), At(b, outer, proud)]);
                    Face([At(a, outer, front), At(a, outer, proud), At(b, outer, proud), At(b, outer, front)]);
                }

                Vector2 Around(int s) => new(-MathF.Cos(MathF.PI * s / steps), MathF.Sin(MathF.PI * s / steps));
                Vector3 At(Vector2 d, float r, float z) => new(middle.X + d.X * r, middle.Y + d.Y * r, z);
            }
            if (opening.Fill != OpeningFill.Door && y0 > 0.1f)
                Box(new Vector3(x0 - wide * 1.3f, y0 - 0.07f, face - 0.05f), new Vector3(x1 + wide * 1.3f, y0, front + 0.09f), 0.01f);
        }
        if (opening.Shutters is not null)
        {
            Use(opening.Shutters);
            var (leaf, gap) = (opening.Width / 2f, opening.Trim is null ? 0.02f : Math.Clamp(opening.Width * 0.12f, 0.08f, 0.18f) + 0.02f);
            foreach (var from in (ReadOnlySpan<float>)[x0 - gap - leaf, x1 + gap])
            {
                Box(new Vector3(from, y0, front + 0.005f), new Vector3(from + leaf, y1, front + 0.03f));
                // The frame of the leaf and its slats.
                foreach (var (a, b, c, d) in (ReadOnlySpan<(float, float, float, float)>)[(0f, 0.06f, y0, y1), (leaf - 0.06f, leaf, y0, y1), (0f, leaf, y0, y0 + 0.07f), (0f, leaf, y1 - 0.07f, y1)])
                    Box(new Vector3(from + a, c, front + 0.02f), new Vector3(from + b, d, front + 0.05f));
                for (var y = y0 + 0.12f; y < y1 - 0.12f; y += 0.075f)
                    Box(new Vector3(from + 0.05f, y, front + 0.025f), new Vector3(from + leaf - 0.05f, y + 0.045f, front + 0.042f));
            }
        }

        void Frame(float at, float depth)
        {
            var top = opening.Arch ? y1 - opening.Width / 2f : y1;
            Box(new Vector3(x0, y0, at - depth), new Vector3(x0 + bar, top, at));
            Box(new Vector3(x1 - bar, y0, at - depth), new Vector3(x1, top, at));
            if (opening.Fill == OpeningFill.Window) Box(new Vector3(x0 + bar, y0, at - depth), new Vector3(x1 - bar, y0 + bar, at));
            if (!opening.Arch) Box(new Vector3(x0 + bar, y1 - bar, at - depth), new Vector3(x1 - bar, y1, at));
            else
                for (var s = 0; s < 14; s++)
                {
                    var (a, b) = (MathF.PI * s / 14f, MathF.PI * (s + 1) / 14f);
                    var r = opening.Width / 2f;
                    Vector3 At(float angle, float radius, float z) => new(opening.X - MathF.Cos(angle) * radius, top + MathF.Sin(angle) * radius, z);
                    Face([At(a, r, at), At(a, r - bar, at), At(b, r - bar, at), At(b, r, at)]);
                    Face([At(a, r - bar, at), At(a, r - bar, at - depth), At(b, r - bar, at - depth), At(b, r - bar, at)]);
                }
        }
    }

    private void Roof(Vector3 size, ModelPart part)
    {
        var (halfX, rise, halfZ) = (size.X / 2f, MathF.Max(0.01f, size.Y), size.Z / 2f);
        var (over, thick) = (MathF.Max(0f, part.Overhang), MathF.Max(0.02f, part.Thickness));
        switch (part.Style)
        {
            case RoofStyle.Gable:
            {
                var slope = rise / halfZ;
                var lift = thick * MathF.Sqrt(1f + slope * slope);
                var (x0, x1, eave, drop) = (-halfX - over, halfX + over, halfZ + over, -over * slope);
                foreach (var side in (ReadOnlySpan<int>)[1, -1])
                {
                    var e = eave * side;
                    Quad(new(x0, drop + lift, e), new(x1, drop + lift, e), new(x1, rise + lift, 0f), new(x0, rise + lift, 0f), side > 0);
                    Quad(new(x0, drop, e), new(x1, drop, e), new(x1, rise, 0f), new(x0, rise, 0f), side < 0);
                    Quad(new(x0, drop, e), new(x1, drop, e), new(x1, drop + lift, e), new(x0, drop + lift, e), side > 0);
                    Quad(new(x1, drop, e), new(x1, rise, 0f), new(x1, rise + lift, 0f), new(x1, drop + lift, e), side > 0);
                    Quad(new(x0, drop, e), new(x0, rise, 0f), new(x0, rise + lift, 0f), new(x0, drop + lift, e), side < 0);
                }
                Box(new Vector3(x0, rise + lift - 0.06f, -0.12f), new Vector3(x1, rise + lift + 0.05f, 0.12f), 0.04f);
                Eave(new Vector3(x0, drop, eave), new Vector3(x1, drop, eave), Vector3.UnitZ, slope);
                Eave(new Vector3(x1, drop, -eave), new Vector3(x0, drop, -eave), -Vector3.UnitZ, slope);
                Use(part.GableMaterial ?? part.Material);
                Face([new(halfX, 0f, halfZ), new(halfX, 0f, -halfZ), new(halfX, rise, 0f)]);
                Face([new(-halfX, 0f, -halfZ), new(-halfX, 0f, halfZ), new(-halfX, rise, 0f)]);
                break;
            }
            case RoofStyle.Hip:
            {
                // The ridge runs along the longer side. A square one ends in a point.
                var ridge = MathF.Abs(halfX - halfZ);
                var slope = rise / MathF.Min(halfX, halfZ);
                var (ex, ez, drop) = (halfX + over, halfZ + over, -over * slope);
                var (a, b) = halfX >= halfZ ? (new Vector3(-ridge, rise, 0f), new Vector3(ridge, rise, 0f)) : (new Vector3(0f, rise, -ridge), new Vector3(0f, rise, ridge));
                Vector3[] eaves = [new(-ex, drop, ez), new(ex, drop, ez), new(ex, drop, -ez), new(-ex, drop, -ez)];
                if (halfX >= halfZ)
                {
                    Face([eaves[0], eaves[1], b, a]);
                    Face([eaves[1], eaves[2], b]);
                    Face([eaves[2], eaves[3], a, b]);
                    Face([eaves[3], eaves[0], a]);
                }
                else
                {
                    Face([eaves[0], eaves[1], b]);
                    Face([eaves[1], eaves[2], a, b]);
                    Face([eaves[2], eaves[3], a]);
                    Face([eaves[3], eaves[0], b, a]);
                }
                var down = new Vector3(0f, -thick, 0f);
                for (var i = 0; i < 4; i++) Face([eaves[i] + down, eaves[(i + 1) % 4] + down, eaves[(i + 1) % 4], eaves[i]]);
                Face([eaves[3] + down, eaves[2] + down, eaves[1] + down, eaves[0] + down]);
                for (var i = 0; i < 4; i++) Eave(eaves[i] + down, eaves[(i + 1) % 4] + down, i switch { 0 => Vector3.UnitZ, 1 => Vector3.UnitX, 2 => -Vector3.UnitZ, _ => -Vector3.UnitX }, 0f);
                break;
            }
            default:
            {
                var slope = rise / size.Z;
                var lift = thick * MathF.Sqrt(1f + slope * slope);
                var (x0, x1, low, high) = (-halfX - over, halfX + over, -over * slope, rise + over * slope);
                var (front, back) = (halfZ + over, -halfZ - over);
                Quad(new(x0, low + lift, front), new(x1, low + lift, front), new(x1, high + lift, back), new(x0, high + lift, back), true);
                Quad(new(x0, low, front), new(x1, low, front), new(x1, high, back), new(x0, high, back), false);
                Quad(new(x0, low, front), new(x1, low, front), new(x1, low + lift, front), new(x0, low + lift, front), true);
                Quad(new(x0, high, back), new(x1, high, back), new(x1, high + lift, back), new(x0, high + lift, back), false);
                Quad(new(x1, low, front), new(x1, high, back), new(x1, high + lift, back), new(x1, low + lift, front), true);
                Quad(new(x0, low, front), new(x0, high, back), new(x0, high + lift, back), new(x0, low + lift, front), false);
                Eave(new Vector3(x0, low, front), new Vector3(x1, low, front), Vector3.UnitZ, slope);
                Use(part.GableMaterial ?? part.Material);
                Face([new(halfX, 0f, halfZ), new(halfX, 0f, -halfZ), new(halfX, rise, -halfZ)]);
                Face([new(-halfX, 0f, -halfZ), new(-halfX, 0f, halfZ), new(-halfX, rise, -halfZ)]);
                Face([new(halfX, 0f, -halfZ), new(-halfX, 0f, -halfZ), new(-halfX, rise, -halfZ), new(halfX, rise, -halfZ)]);
                break;
            }
        }

        // Rafters below an eave and a gutter along it. A slope of 0 has a soffit in place of rafters.
        void Eave(Vector3 from, Vector3 to, Vector3 outward, float slope)
        {
            var length = (to - from).Length;
            var along = (to - from) / length;
            if (part.RafterMaterial is not null && slope > 0f && over > 0.12f)
            {
                Use(part.RafterMaterial);
                var count = Math.Max(1, (int)MathF.Round((length - 2f * over - 0.2f) / 0.75f));
                for (var i = 0; i <= count; i++)
                {
                    var foot = from + along * (over + 0.1f + (length - 2f * over - 0.2f) * i / count) - outward * 0.14f + Vector3.UnitY * (0.14f * slope - 0.06f);
                    var back = over - 0.04f;
                    Tube([foot, foot - outward * back + Vector3.UnitY * (back * slope)], 0.075f, 4);
                }
            }
            if (part.GutterMaterial is null) return;
            Use(part.GutterMaterial);
            Tube([from + outward * 0.055f, to + outward * 0.055f], 0.065f, 8);
            var ground = 0.12f - Vector(part.Position, 3, Vector3.Zero, "position").Y;
            if (from.Y - 0.8f < ground) return;
            var top = to - along * (over + 0.14f) + outward * 0.055f;
            var wall = top - outward * (over - 0.02f) - Vector3.UnitY * (0.25f + over * 0.5f);
            Tube([top, top - Vector3.UnitY * 0.12f, wall, new Vector3(wall.X, ground, wall.Z), new Vector3(wall.X, ground - 0.08f, wall.Z) + outward * 0.1f], 0.045f, 8);
        }

        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, bool asIs) => Face(asIs ? [a, b, c, d] : [d, c, b, a]);
    }

    private void Tube(Vector3[] path, float radius, int sides)
    {
        if (path.Length < 2) throw new ArgumentException("A tube needs at least 2 points.");
        var rings = new (Vector3 At, Vector3 Side, Vector3 Up, float Along)[path.Length];
        var forward = Vector3.Normalize(path[1] - path[0]);
        var side = Vector3.Normalize(Vector3.Cross(MathF.Abs(forward.Y) < 0.95f ? Vector3.UnitY : Vector3.UnitX, forward));
        var along = 0f;
        for (var i = 0; i < path.Length; i++)
        {
            var into = Vector3.Normalize(path[i] - path[Math.Max(0, i - 1)]);
            var outOf = Vector3.Normalize(path[Math.Min(path.Length - 1, i + 1)] - path[i]);
            forward = i == 0 ? outOf : i == path.Length - 1 ? into : Vector3.Normalize(into + outOf);
            if (!float.IsFinite(forward.X)) throw new ArgumentException("Points of a tube can't be in the same place, or turn back.");
            // Carried along, so that it doesn't twist.
            side = Vector3.Normalize(side - forward * Vector3.Dot(side, forward));
            if (i > 0) along += (path[i] - path[i - 1]).Length;
            // Wider in a bend, to keep its thickness.
            var bend = i == 0 || i == path.Length - 1 ? 1f : 1f / MathF.Max(0.5f, Vector3.Dot(forward, outOf));
            rings[i] = (path[i], side * bend, Vector3.Cross(forward, side) * bend, along);
        }
        for (var i = 0; i + 1 < rings.Length; i++)
        for (var s = 0; s < sides; s++)
        {
            var (a, b) = (rings[i], rings[i + 1]);
            var (u0, u1) = (radius * MathHelper.TwoPi * s / sides, radius * MathHelper.TwoPi * (s + 1) / sides);
            var (n0, n1, n2, n3) = (Out(a, s), Out(a, s + 1), Out(b, s + 1), Out(b, s));
            Face([a.At + n0 * radius, a.At + n1 * radius, b.At + n2 * radius, b.At + n3 * radius],
                [new(u0, -a.Along), new(u1, -a.Along), new(u1, -b.Along), new(u0, -b.Along)],
                [Vector3.Normalize(n0), Vector3.Normalize(n1), Vector3.Normalize(n2), Vector3.Normalize(n3)], uvsInMetres: true);
        }
        Face([.. Enumerable.Range(0, sides).Select(s => rings[0].At + Out(rings[0], sides - s) * radius)]);
        Face([.. Enumerable.Range(0, sides).Select(s => rings[^1].At + Out(rings[^1], s) * radius)]);

        Vector3 Out((Vector3 At, Vector3 Side, Vector3 Up, float Along) ring, int s) =>
            ring.Side * MathF.Cos(MathHelper.TwoPi * s / sides) + ring.Up * MathF.Sin(MathHelper.TwoPi * s / sides);
    }

    // ---- Output ----

    /// <summary>A flat convex face, counterclockwise from outside. Without UVs its texture is laid on it in metres, level with the ground.</summary>
    private void Face(ReadOnlySpan<Vector3> points, Vector2[]? uvs = null, Vector3[]? normals = null, bool uvsInMetres = false)
    {
        // Newell's way, which also works when some corners are in line.
        var flat = Vector3.Zero;
        for (var i = 0; i < points.Length; i++)
        {
            var (a, b) = (points[i], points[(i + 1) % points.Length]);
            flat += new Vector3((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y));
        }
        if (flat.LengthSquared < 1e-14f) return;
        flat = Vector3.Normalize(flat);
        var across = MathF.Abs(flat.Y) > 0.999f ? Vector3.UnitX : Vector3.Normalize(Vector3.Cross(Vector3.UnitY, flat));
        var up = Vector3.Cross(flat, across);

        if (!_surfaces.TryGetValue(_material, out var surface)) _surfaces[_material] = surface = new Surface();
        var finish = _finishes[_material];
        var perMetre = 1f / MathF.Max(0.01f, finish.Material.TileMeters ?? finish.Maps?.TileMetres ?? 1f);
        var first = (uint)surface.Positions.Count;
        var (corner, size) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        if (_fits)
        {
            foreach (var point in points)
            {
                var at = new Vector2(Vector3.Dot(point, across), -Vector3.Dot(point, up));
                (corner, size) = (Vector2.ComponentMin(corner, at), Vector2.ComponentMax(size, at));
            }
            size = Vector2.ComponentMax(size - corner, new Vector2(1e-5f));
        }
        for (var i = 0; i < points.Length; i++)
        {
            var uv = _fits ? (new Vector2(Vector3.Dot(points[i], across), -Vector3.Dot(points[i], up)) - corner) / size
                : uvs is not null ? uvs[i] * (uvsInMetres ? perMetre : 1f) : new Vector2(Vector3.Dot(points[i], across), -Vector3.Dot(points[i], up)) * perMetre;
            var normal = normals is null ? flat : normals[i];
            var tangent = _fits || uvs is null || !uvsInMetres ? across : TangentOf(points, uvs, across);
            if (_turned) (uv, tangent) = (new Vector2(uv.Y, -uv.X), Vector3.Cross(tangent, flat));
            normal = Vector3.Normalize(normal * _normalTransform);
            tangent = Vector3.TransformNormal(tangent, _transform);
            tangent = Vector3.Normalize(tangent - normal * Vector3.Dot(tangent, normal));
            surface.Positions.Add(Vector3.TransformPosition(points[i], _transform));
            surface.Normals.Add(normal);
            surface.Tangents.Add(new Vector4(float.IsFinite(tangent.X) ? tangent : Vector3.UnitX, _mirrored ? -1f : 1f));
            surface.Uvs.Add(uv);
        }
        _faces.Add((_material, (int)first, points.Length, surface.Indices.Count, (points.Length - 2) * 3, _mirrored));
        for (var i = 1u; i + 1 < points.Length; i++)
        {
            surface.Indices.Add(first);
            surface.Indices.Add(first + (_mirrored ? i + 1 : i));
            surface.Indices.Add(first + (_mirrored ? i : i + 1));
        }
        _vertices += points.Length;

        static Vector3 TangentOf(ReadOnlySpan<Vector3> p, Vector2[] uv, Vector3 otherwise)
        {
            var (e1, e2, d1, d2) = (p[1] - p[0], p[2] - p[0], uv[1] - uv[0], uv[2] - uv[0]);
            var area = d1.X * d2.Y - d2.X * d1.Y;
            return MathF.Abs(area) < 1e-10f ? otherwise : Vector3.Normalize((e1 * d2.Y - e2 * d1.Y) / area);
        }
    }

    private void Place(Matrix4 transform)
    {
        _transform = transform;
        var linear = new Matrix3(transform);
        if (MathF.Abs(linear.Determinant) < 1e-9f) throw new ArgumentException("'scale' can't be zero.");
        _mirrored = linear.Determinant < 0f;
        _normalTransform = Matrix3.Transpose(linear.Inverted());
    }

    private void Use(string? material)
    {
        material ??= _first;
        if (!_finishes.ContainsKey(material)) throw new ArgumentException($"There's no material '{material}'. Materials: {string.Join(", ", _finishes.Where(f => f.Value.Collides).Select(f => f.Key))}.");
        _material = material;
        if (_collides) return;
        // Whether a triangle collides goes with its material, so soft parts get one of their own.
        _material += " (soft)";
        _finishes.TryAdd(_material, _finishes[material] with { Collides = false });
    }

    /// <summary>Writes the model as glTF that refers to its images where they are.</summary>
    public void Write(string path)
    {
        CutOverlaps();
        if (_surfaces.Count == 0) throw new ArgumentException("The model has no parts.");
        if (_surfaces.Keys.All(name => !_finishes[name].Collides)) throw new ArgumentException("No part collides. Leave 'collides' out, and give the objects the collider None.");
        using var data = new MemoryStream();
        JsonArray views = [], accessors = [], primitives = [], materials = [], images = [], textures = [];
        foreach (var (name, surface) in _surfaces)
        {
            var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
            foreach (var p in surface.Positions) (min, max) = (Vector3.ComponentMin(min, p), Vector3.ComponentMax(max, p));
            var position = Accessor<Vector3>(surface.Positions, "VEC3", 5126);
            accessors[position]!["min"] = new JsonArray(min.X, min.Y, min.Z);
            accessors[position]!["max"] = new JsonArray(max.X, max.Y, max.Z);
            primitives.Add(new JsonObject
            {
                ["attributes"] = new JsonObject
                {
                    ["POSITION"] = position, ["NORMAL"] = Accessor<Vector3>(surface.Normals, "VEC3", 5126), ["TANGENT"] = Accessor<Vector4>(surface.Tangents, "VEC4", 5126),
                    ["TEXCOORD_0"] = Accessor<Vector2>(surface.Uvs, "VEC2", 5126)
                },
                ["indices"] = Accessor<uint>(surface.Indices, "SCALAR", 5125),
                ["material"] = materials.Count
            });
            materials.Add(MaterialOf(_finishes[name]));
        }
        var gltf = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "Sundex Editor" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
            ["nodes"] = new JsonArray(new JsonObject { ["mesh"] = 0 }),
            ["meshes"] = new JsonArray(new JsonObject { ["primitives"] = primitives }),
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = data.Length, ["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(data.ToArray()) }),
            ["bufferViews"] = views, ["accessors"] = accessors, ["materials"] = materials
        };
        if (images.Count > 0) (gltf["images"], gltf["textures"]) = (images, textures);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, gltf.ToJsonString());

        int Accessor<T>(List<T> values, string type, int component) where T : unmanaged
        {
            views.Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = data.Length, ["byteLength"] = values.Count * Marshal.SizeOf<T>() });
            data.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(values)));
            accessors.Add(new JsonObject { ["bufferView"] = views.Count - 1, ["componentType"] = component, ["count"] = values.Count, ["type"] = type });
            return accessors.Count - 1;
        }

        JsonObject MaterialOf(Finish finish)
        {
            var (material, maps, collides) = finish;
            var color = material.Color is { } hex ? Linear(hex) : maps is null ? new Vector3(0.6f) : Vector3.One;
            var pbr = new JsonObject
            {
                ["baseColorFactor"] = new JsonArray(color.X, color.Y, color.Z, material.Opacity),
                ["metallicFactor"] = material.Metallic ?? (maps?.Orm is null ? 0f : 1f),
                ["roughnessFactor"] = material.Roughness ?? (maps?.Orm is null ? 0.85f : 1f)
            };
            var node = new JsonObject { ["name"] = material.Night ? material.Name + LevelRuntime.NightSuffix : material.Name, ["pbrMetallicRoughness"] = pbr };
            if (maps is not null)
            {
                pbr["baseColorTexture"] = Texture(maps.Albedo);
                if (maps.Orm is not null) pbr["metallicRoughnessTexture"] = Texture(maps.Orm);
                if (maps.Normal is not null) node["normalTexture"] = Texture(maps.Normal);
                if (maps.Height is not null && !material.Cutout && material.Opacity >= 1f)
                    node["extras"] = new JsonObject
                    {
                        ["heightTexture"] = Texture(maps.Height),
                        ["heightDepth"] = MathF.Min(maps.HeightDepth * (material.TileMeters ?? maps.TileMetres) / maps.TileMetres, MostRelief)
                    };
            }
            if (!collides)
            {
                if (node["extras"] is not JsonObject extras) node["extras"] = extras = [];
                extras["collides"] = false;
            }
            if (material.Emissive is { } glow)
            {
                var light = Linear(glow) * material.EmissiveStrength;
                node["emissiveFactor"] = new JsonArray(light.X, light.Y, light.Z);
            }
            if (material.Cutout) node["alphaMode"] = "MASK";
            else if (material.Opacity < 1f) node["alphaMode"] = "BLEND";
            return node;
        }

        JsonObject Texture(string file)
        {
            var uri = Uri.EscapeDataString(file);
            var index = images.Select(i => i!["uri"]!.ToString()).ToList().IndexOf(uri);
            if (index < 0)
            {
                index = images.Count;
                images.Add(new JsonObject { ["uri"] = uri });
                textures.Add(new JsonObject { ["source"] = index });
            }
            return new JsonObject { ["index"] = index };
        }
    }

    // ---- Helpers ----

    public static Vector3 Linear(string hex)
    {
        var digits = hex.TrimStart('#');
        if (digits.Length != 6 || !uint.TryParse(digits, NumberStyles.HexNumber, null, out var rgb)) throw new ArgumentException($"'{hex}' isn't a colour like #a0522d.");
        return new Vector3(Channel(rgb >> 16), Channel(rgb >> 8), Channel(rgb));

        static float Channel(uint value)
        {
            var c = (value & 0xff) / 255f;
            return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }
    }

    private static Matrix4 Turn(Vector3 degrees) => Matrix4.CreateRotationX(MathHelper.DegreesToRadians(degrees.X))
                                                    * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(degrees.Y))
                                                    * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(degrees.Z));

    private static Vector3 Vector(float[]? v, int length, Vector3 otherwise, string name) =>
        v is null ? otherwise : v.Length == length ? new Vector3(v[0], v[1], v[2]) : throw new ArgumentException($"'{name}' needs {length} numbers.");

    private static Vector2[] Outline(ModelPart part) =>
        [.. (part.Points ?? throw new ArgumentException($"{part.Shape} needs 'points'.")).Select(p => p.Length == 2 ? new Vector2(p[0], p[1]) : throw new ArgumentException("Its points have 2 numbers each."))];

    private static float Area(ReadOnlySpan<Vector2> outline)
    {
        var area = 0f;
        for (var i = 0; i < outline.Length; i++)
        {
            var (a, b) = (outline[i], outline[(i + 1) % outline.Length]);
            area += a.X * b.Y - b.X * a.Y;
        }
        return area / 2f;
    }

    // Cuts ears off. The outline has a negative area.
    private static List<(Vector2 A, Vector2 B, Vector2 C)> Triangulated(Vector2[] outline)
    {
        var left = outline.ToList();
        var triangles = new List<(Vector2, Vector2, Vector2)>();
        while (left.Count > 3)
        {
            var cut = -1;
            for (var i = 0; i < left.Count && cut < 0; i++)
            {
                var (a, b, c) = (left[(i + left.Count - 1) % left.Count], left[i], left[(i + 1) % left.Count]);
                if (Area([a, b, c]) >= 0f || left.Any(p => p != a && p != b && p != c && Area([a, b, p]) <= 0f && Area([b, c, p]) <= 0f && Area([c, a, p]) <= 0f)) continue;
                cut = i;
            }
            // Only an outline that crosses itself has none.
            if (cut < 0) throw new ArgumentException("The outline crosses itself.");
            triangles.Add((left[(cut + left.Count - 1) % left.Count], left[cut], left[(cut + 1) % left.Count]));
            left.RemoveAt(cut);
        }
        triangles.Add((left[0], left[1], left[2]));
        return triangles;
    }
}
