using System.ComponentModel;
using OpenTK.Mathematics;
using SixLabors.ImageSharp.PixelFormats;
using ImageExtensions = SixLabors.ImageSharp.ImageExtensions;
using LeafImage = SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>;

namespace Sundex.Editor.Mcp;

internal enum PlantKind
{
    Bush,
    Hedge,
    Ivy,
    Flowers,
    Fern,
    Reeds
}

/// <summary>What <c>create_plant</c> grows.</summary>
internal sealed record PlantShape
{
    [Description("""
        Bush: twigs with leaves all around, round. Hedge: a clipped box of leaves.
        Ivy: climbs a wall, from the bottom up. It lies in the XY plane, facing +Z, so its origin goes on the face of the wall.
        Flowers: a clump of stems, each with a blossom. Fern: arching fronds. Reeds: long bent blades, for shores and tall grass.
        """)]
    public PlantKind Kind { get; init; }

    [Description("Metres [width, height, depth]")]
    public float[] Size { get; init; } = [1f, 1f, 1f];

    [Description("\"#rrggbb\" of the leaves. They vary around it.")]
    public string Leaf { get; init; } = "#5d7a35";

    [Description("\"#rrggbb\" of the blossoms, or of the seed heads of reeds. Bushes, hedges and ivy without it have none.")]
    public string? Blossom { get; init; }

    [Description("Metres from the stalk to the tip of a leaf. By the kind if left out.")]
    public float? LeafSize { get; init; }

    [Description("How many leaves compared to the usual, 0.2 to 3")]
    public float Density { get; init; } = 1f;

    [Description("Another number gives another plant of the same kind")]
    public int Seed { get; init; } = 1;
}

// Plants with leaves that are cut to shape, not pictures of leaves on cards.
internal sealed partial class ModelBuilder
{
    private const string Stem = "stem", Petal = "blossom", Heart = "blossom heart", Shade = "shade";
    private static readonly string[] Leaves = ["leaf", "leaf light", "leaf dark"];

    // Half of the outline of a leaf from its stalk to its tip, as (across, along). Points across follow the leaf's length.
    private static readonly Vector2[] Oval = [new(0f, 0f), new(0.24f, 0.28f), new(0.23f, 0.58f), new(0f, 1f)];
    private static readonly Vector2[] Lobed = [new(0f, 0.12f), new(0.20f, 0f), new(0.50f, 0.22f), new(0.24f, 0.40f), new(0.40f, 0.66f), new(0.14f, 0.68f), new(0f, 1f)];
    private static readonly Vector2[] Small = [new(0f, 0f), new(0.29f, 0.42f), new(0f, 1f)];
    private static readonly Vector2[] Round = [new(0f, 0f), new(0.27f, 0.42f), new(0.30f, 0.76f), new(0f, 0.96f)];

    /// <summary>The materials of a plant. They share one picture of a leaf, which it writes beside <paramref name="folder" />'s model.</summary>
    public static List<Finish> FinishesOf(PlantShape plant, string folder)
    {
        var picture = Path.Combine(folder, "leaf.png");
        Directory.CreateDirectory(folder);
        DrawLeaf(picture);
        var maps = new TextureMaps(picture, null, null, 1f);
        var leaf = Linear(plant.Leaf);
        var finishes = new List<Finish>
        {
            new(new ModelMaterial { Name = Leaves[0], Color = Hex(leaf * 1.25f), Roughness = 0.86f }, maps),
            new(new ModelMaterial { Name = Leaves[1], Color = Hex(leaf * new Vector3(1.75f, 1.65f, 1.2f)), Roughness = 0.84f }, maps),
            new(new ModelMaterial { Name = Leaves[2], Color = Hex(leaf * new Vector3(0.78f, 0.88f, 0.9f)), Roughness = 0.82f }, maps),
            new(new ModelMaterial { Name = Stem, Color = plant.Kind is PlantKind.Bush or PlantKind.Hedge or PlantKind.Ivy ? "#4b3b2b" : Hex(leaf * 0.9f), Roughness = 0.9f }, null),
            new(new ModelMaterial { Name = Shade, Color = Hex(leaf * 0.42f), Roughness = 1f }, null)
        };
        if (plant.Blossom is { } color)
        {
            finishes.Add(new Finish(new ModelMaterial { Name = Petal, Color = color, Roughness = 0.7f }, null));
            finishes.Add(new Finish(new ModelMaterial { Name = Heart, Color = "#c79a2a", Roughness = 0.9f }, null));
        }
        return finishes;
    }

    public void AddPlant(PlantShape plant)
    {
        var size = Vector(plant.Size, 3, Vector3.One, "size");
        if (MathF.Min(size.X, MathF.Min(size.Y, size.Z)) <= 0f || MathF.Max(size.X, MathF.Max(size.Y, size.Z)) > 30f) throw new ArgumentException("'size' is three numbers of metres up to 30.");
        var density = Math.Clamp(plant.Density, 0.2f, 3f);
        var random = new Random(plant.Seed);
        Place(Matrix4.Identity);
        switch (plant.Kind)
        {
            case PlantKind.Bush: Bush(size, density, plant, random); break;
            case PlantKind.Hedge: Hedge(size, density, plant, random); break;
            case PlantKind.Ivy: Ivy(size, density, plant, random); break;
            case PlantKind.Flowers: Flowers(size, density, plant, random); break;
            case PlantKind.Fern: Fern(size, density, random); break;
            case PlantKind.Reeds: Reeds(size, density, plant, random); break;
        }
    }

    private void Bush(Vector3 size, float density, PlantShape plant, Random random)
    {
        var leaf = plant.LeafSize ?? 0.075f;
        var half = size * 0.5f;
        var middle = new Vector3(0f, half.Y, 0f);
        var surface = 4f * MathF.PI * MathF.Pow((MathF.Pow(half.X * half.Y, 1.6f) + MathF.Pow(half.X * half.Z, 1.6f) + MathF.Pow(half.Y * half.Z, 1.6f)) / 3f, 0.625f);
        var twigs = Math.Clamp((int)(surface * 26f * density * (0.075f / leaf)), 20, 700);
        for (var i = 0; i < twigs; i++)
        {
            // Evenly around, and mostly near the outside, which bulges here and there.
            var way = OnSphere((i + random.NextSingle()) / twigs, i * 2.399963f);
            var bulge = 0.80f + 0.20f * MathF.Sin(way.X * 5.1f + plant.Seed) * MathF.Sin(way.Y * 4.3f + plant.Seed * 1.7f) + 0.10f * MathF.Sin(way.Z * 9.7f + way.X * 6f);
            var tip = middle + way * half * bulge * float.Lerp(0.72f, 1f, MathF.Sqrt(random.NextSingle()));
            if (tip.Y < size.Y * 0.05f) tip.Y = size.Y * float.Lerp(0.05f, 0.2f, random.NextSingle());
            var foot = new Vector3(way.X * half.X * 0.12f, 0f, way.Z * half.Z * 0.12f);
            var bend = Vector3.Lerp(foot, tip, 0.55f) + new Vector3(0f, size.Y * 0.10f, 0f);
            var start = i % 5 == 0 ? foot : Vector3.Lerp(bend, tip, 0.35f);
            Use(Stem);
            Tube(i % 5 == 0 ? [start, bend, tip] : [start, tip], i % 5 == 0 ? 0.008f : 0.003f, 4);
            var along = Vector3.Normalize(tip - bend);
            var count = random.Next(12, 18);
            for (var k = 0; k < count; k++)
            {
                var at = Vector3.Lerp(bend, tip, 1f - 0.6f * k / count);
                var outward = Vector3.Normalize(along * 0.7f + way * 0.5f + Somewhere(random) * 0.85f + Vector3.UnitY * 0.15f);
                Leaf(Oval, at, outward, Vector3.Normalize(way + Vector3.UnitY * 0.6f + Somewhere(random) * 0.5f), Soft(at - middle * 0.7f), leaf * float.Lerp(0.7f, 1.2f, random.NextSingle()), 0.12f, LeafName(random));
            }
            if (plant.Blossom is not null && random.NextSingle() < 0.3f) Blossom(tip + way * 0.02f, Vector3.Normalize(way + Vector3.UnitY * 0.3f), leaf * float.Lerp(0.8f, 1.3f, random.NextSingle()), 9, random);
        }
    }

    private void Hedge(Vector3 size, float density, PlantShape plant, Random random)
    {
        var leaf = plant.LeafSize ?? 0.06f;
        var half = new Vector3(size.X * 0.5f, 0f, size.Z * 0.5f);
        var inset = MathF.Min(0.12f, MathF.Min(size.X, size.Z) * 0.2f);
        // What little one sees between the leaves is dark.
        Use(Shade);
        Box(new Vector3(-half.X + inset, 0f, -half.Z + inset), new Vector3(half.X - inset, size.Y - inset, half.Z - inset));
        Span<(Vector3 Corner, Vector3 U, Vector3 V, Vector3 Out)> sides =
        [
            (new(-half.X, 0f, half.Z), new(size.X, 0f, 0f), new(0f, size.Y, 0f), Vector3.UnitZ), (new(-half.X, 0f, -half.Z), new(size.X, 0f, 0f), new(0f, size.Y, 0f), -Vector3.UnitZ),
            (new(half.X, 0f, -half.Z), new(0f, 0f, size.Z), new(0f, size.Y, 0f), Vector3.UnitX), (new(-half.X, 0f, -half.Z), new(0f, 0f, size.Z), new(0f, size.Y, 0f), -Vector3.UnitX),
            (new(-half.X, size.Y, -half.Z), new(size.X, 0f, 0f), new(0f, 0f, size.Z), Vector3.UnitY)
        ];
        foreach (var (corner, u, v, outside) in sides)
        {
            var count = (int)MathF.Min(14000f, u.Length * v.Length * 2.6f / (leaf * leaf) * density);
            for (var i = 0; i < count; i++)
            {
                var at = corner + u * random.NextSingle() + v * random.NextSingle();
                var bump = 0.03f * (MathF.Sin(at.X * 6.3f + plant.Seed) + MathF.Sin(at.Y * 7.9f + at.Z * 5.7f));
                at += outside * (bump - inset * 0.9f * random.NextSingle() * random.NextSingle());
                var way = Vector3.Normalize(outside * 0.55f + Vector3.UnitY * 0.35f + Somewhere(random) * 0.9f);
                Leaf(Small, at, way, Vector3.Normalize(outside + Somewhere(random) * 0.7f), Soft(outside * 1.4f + Vector3.UnitY * 0.4f + Somewhere(random) * 0.35f), leaf * float.Lerp(0.75f, 1.25f, random.NextSingle()), 0.12f, LeafName(random));
                if (plant.Blossom is not null && i % 200 == 0) Blossom(at + outside * 0.02f, outside, leaf * 1.1f, 7, random);
            }
        }
    }

    private void Ivy(Vector3 size, float density, PlantShape plant, Random random)
    {
        var leaf = plant.LeafSize ?? 0.075f;
        var runners = Math.Clamp((int)(size.X * 9f * MathF.Sqrt(density)), 3, 110);
        for (var i = 0; i < runners; i++)
        {
            var at = new Vector2(((i + random.NextSingle()) / runners - 0.5f) * size.X * 0.9f, 0f);
            // Some shoots get to the top, and most give up lower.
            var reach = size.Y * float.Lerp(0.35f, 1f, MathF.Pow(random.NextSingle(), 0.7f)) * (1f - 0.35f * MathF.Pow(MathF.Abs(at.X) * 2f / size.X, 3f));
            var heading = (random.NextSingle() - 0.5f) * 0.6f;
            const float step = 0.11f;
            List<Vector3> path = [new(at.X, 0f, 0.012f)];
            for (var climbed = 0f; climbed < reach && path.Count < 400; climbed = path[^1].Y)
            {
                heading = Math.Clamp(heading * 0.92f + (random.NextSingle() - 0.5f) * 0.55f, -1.1f, 1.1f);
                at += new Vector2(MathF.Sin(heading), MathF.Cos(heading)) * step;
                at.X = Math.Clamp(at.X, -size.X * 0.5f, size.X * 0.5f);
                path.Add(new Vector3(at.X, at.Y, 0.012f + 0.012f * random.NextSingle()));
            }
            if (path.Count < 2) continue;
            Use(Stem);
            Tube([.. path], 0.005f, 4);
            for (var k = 0; k < path.Count; k++)
            {
                var low = 1f - path[k].Y / size.Y;
                var count = (3.6f + 5f * low) * density * (0.075f / leaf) + random.NextSingle();
                for (var n = 1; n < count; n++)
                {
                    var away = new Vector2(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f) * 0.34f;
                    var spot = path[k] + new Vector3(away.X, away.Y, 0.015f + MathF.Min(size.Z, 0.25f) * random.NextSingle() * random.NextSingle());
                    if (spot.Y < 0.01f || spot.Y > size.Y) continue;
                    // Leaves hang, and turn their faces out and up to the light.
                    var way = Vector3.Normalize(new Vector3((random.NextSingle() - 0.5f) * 1.5f, -0.8f, 0.25f + 0.3f * random.NextSingle()));
                    Leaf(Lobed, spot, way, Vector3.Normalize(new Vector3((random.NextSingle() - 0.5f) * 0.9f, 0.5f, 1f)), Soft(new Vector3((random.NextSingle() - 0.5f) * 0.7f, 0.45f, 1f)),
                        leaf * float.Lerp(0.6f, 1.25f, random.NextSingle()), 0.10f, LeafName(random));
                }
                if (plant.Blossom is not null && random.NextSingle() < 0.22f) Blossom(path[k] + new Vector3(0f, 0f, 0.09f), Vector3.Normalize(new Vector3(random.NextSingle() - 0.5f, 0.4f, 1f)), leaf * 0.9f, 9, random);
            }
        }
    }

    private void Flowers(Vector3 size, float density, PlantShape plant, Random random)
    {
        var leaf = plant.LeafSize ?? MathF.Min(0.12f, size.Y * 0.3f);
        var stems = Math.Clamp((int)(size.X * size.Z * 70f * density), 5, 500);
        for (var i = 0; i < stems; i++)
        {
            var (sin, cos) = MathF.SinCos(i * 2.399963f);
            var r = MathF.Sqrt((i + 0.5f) / stems);
            var foot = new Vector3(cos * r * size.X * 0.42f, 0f, sin * r * size.Z * 0.42f);
            var tall = size.Y * float.Lerp(0.6f, 0.95f, random.NextSingle()) * (1f - 0.25f * r * r);
            var lean = new Vector3(cos * r, 0f, sin * r) * tall * 0.22f + Somewhere(random) * tall * 0.07f;
            var top = foot + new Vector3(lean.X, tall, lean.Z);
            var half = foot + new Vector3(lean.X * 0.3f, tall * 0.5f, lean.Z * 0.3f);
            Use(Stem);
            Tube([foot, half, top], 0.0028f, 4);
            for (var k = 0; k < 6; k++)
            {
                var at = k < 3 ? Vector3.Lerp(foot, half, 0.1f + 0.3f * k) : Vector3.Lerp(half, top, 0.22f * (k - 3));
                var turn = i + k * 2.4f;
                var way = Vector3.Normalize(new Vector3(MathF.Cos(turn), 0.55f, MathF.Sin(turn)));
                Leaf(Oval, at, way, Vector3.Normalize(Vector3.UnitY + Somewhere(random) * 0.3f), Soft(way + Vector3.UnitY * 1.3f), leaf * float.Lerp(1.1f, 0.5f, k / 6f), 0.16f, LeafName(random));
            }
            if (plant.Blossom is not null) Blossom(top, Vector3.Normalize(new Vector3(lean.X * 2f, tall * 0.6f, lean.Z * 2f) + Somewhere(random) * tall * 0.25f), Math.Clamp(size.Y * 0.05f, 0.012f, 0.05f) * float.Lerp(0.8f, 1.2f, random.NextSingle()), 9, random);
        }
    }

    private void Fern(Vector3 size, float density, Random random)
    {
        var fronds = Math.Clamp((int)(14f * density), 6, 60);
        for (var i = 0; i < fronds; i++)
        {
            var angle = i * 2.399963f + random.NextSingle() * 0.4f;
            var upright = (float)i / fronds;
            var out3 = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle));
            var (reach, rise) = (float.Lerp(0.5f, 0.28f, upright), size.Y * float.Lerp(0.55f, 1f, upright));
            const int joints = 17;
            var spine = new Vector3[joints + 1];
            for (var k = 0; k <= joints; k++)
            {
                var t = (float)k / joints;
                // Up at first, then over and down at the tip.
                spine[k] = new Vector3(out3.X * size.X, 0f, out3.Z * size.Z) * (reach * MathF.Pow(t, 1.25f)) + new Vector3(0f, rise * MathF.Sin(t * 2.25f) * 0.98f, 0f);
            }
            Use(Stem);
            Tube(spine, 0.0035f, 4);
            var length = (size.X + size.Z) * 0.5f * reach;
            var name = LeafName(random);
            for (var k = 2; k <= joints; k++)
            {
                var t = (float)k / joints;
                var along = Vector3.Normalize(spine[k] - spine[k - 1]);
                var side = Vector3.Normalize(Vector3.Cross(along, Vector3.UnitY));
                var up = Vector3.Cross(side, along);
                var wide = length * 0.42f * MathF.Pow(MathF.Sin(MathF.PI * MathF.Pow(1f - t * 0.94f, 0.75f)), 0.8f) + 0.01f;
                foreach (var sign in (ReadOnlySpan<float>)[-1f, 1f])
                    Leaf(Oval, spine[k], Vector3.Normalize(side * sign + along * 0.35f - up * 0.12f), up, Soft(up + out3 * 0.3f), wide, 0.05f, name, length / joints * 2.1f / wide);
            }
        }
    }

    private void Reeds(Vector3 size, float density, PlantShape plant, Random random)
    {
        var blades = Math.Clamp((int)(size.X * size.Z * 160f * density), 12, 900);
        var wide = plant.LeafSize ?? 0.012f;
        for (var i = 0; i < blades; i++)
        {
            var (sin, cos) = MathF.SinCos(i * 2.399963f);
            var r = MathF.Sqrt((i + 0.5f) / blades);
            var foot = new Vector3(cos * r * size.X * 0.4f, 0f, sin * r * size.Z * 0.4f);
            var tall = size.Y * float.Lerp(0.55f, 1f, random.NextSingle());
            var turn = random.NextSingle() * MathHelper.TwoPi;
            var lean = new Vector3(MathF.Cos(turn), 0f, MathF.Sin(turn)) * tall * float.Lerp(0.08f, 0.38f, random.NextSingle());
            var across = Vector3.Normalize(Vector3.Cross(lean, Vector3.UnitY)) * wide;
            var normal = Soft(lean / tall + Vector3.UnitY * 0.8f + Somewhere(random) * 0.3f);
            Use(LeafName(random));
            const int joints = 5;
            for (var k = 0; k < joints; k++)
            {
                var (a, b) = ((float)k / joints, (k + 1f) / joints);
                var (p, q) = (At(a), At(b));
                var (wa, wb) = (across * WidthAt(a), across * WidthAt(b));
                BothSides(k == joints - 1 ? [p - wa, p + wa, q] : [p - wa, p + wa, q + wb, q - wb],
                    k == joints - 1 ? [new(0.3f, a), new(0.7f, a), new(0.5f, b)] : [new(0.3f, a), new(0.7f, a), new(0.7f, b), new(0.3f, b)], normal);
            }
            if (plant.Blossom is null || i % 9 != 0) continue;
            Use(Stem);
            var top = foot + new Vector3(lean.X * 0.2f, size.Y * float.Lerp(0.85f, 1f, random.NextSingle()), lean.Z * 0.2f);
            Tube([foot, top], 0.004f, 5);
            Use(Petal);
            Tube([top - new Vector3(0f, 0.17f, 0f), top - new Vector3(0f, 0.03f, 0f)], 0.013f, 7);

            Vector3 At(float t) => foot + new Vector3(0f, tall * (t - 0.22f * t * t * t * lean.Length / tall * 2.6f), 0f) + lean * t * t;
            static float WidthAt(float t) => 0.65f + 0.35f * MathF.Sin(MathF.PI * MathF.Min(1f, t * 1.4f)) - 0.5f * t * t;
        }
    }

    // Petals in two rings around a heart.
    private void Blossom(Vector3 at, Vector3 facing, float radius, int petals, Random random)
    {
        var side = Vector3.Normalize(Vector3.Cross(facing, MathF.Abs(facing.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
        var up = Vector3.Cross(facing, side);
        var from = random.NextSingle() * 6f;
        for (var i = 0; i < petals; i++)
        {
            var isInner = i * 5 >= petals * 3;
            var (sin, cos) = MathF.SinCos(from + i * MathHelper.TwoPi * (isInner ? 0.41f : 5f / (petals * 3)));
            var way = Vector3.Normalize(side * cos + up * sin + facing * (isInner ? 0.9f : 0.28f));
            Leaf(Round, at, way, Vector3.Normalize(facing - way * Vector3.Dot(facing, way)), Soft(facing * 1.5f + way), radius * (isInner ? 0.72f : 1f), -0.08f, Petal, 1.25f);
        }
        Use(Heart);
        var place = _transform;
        Place(Matrix4.CreateTranslation(at + facing * radius * 0.12f) * place);
        Turned([new Vector2(0f, -radius * 0.16f), new Vector2(radius * 0.17f, 0f), new Vector2(0f, radius * 0.16f)], 5, true);
        Place(place);
    }

    /// <summary>A leaf from its stalk along <paramref name="way" />, folded along the middle.</summary>
    /// <param name="shading">Its normal for light, which follows the shape of the plant more than that of the leaf.</param>
    private void Leaf(Vector2[] outline, Vector3 at, Vector3 way, Vector3 up, Vector3 shading, float size, float fold, string material, float width = 1f)
    {
        Use(material);
        var side = Vector3.Cross(way, up);
        if (side.LengthSquared < 1e-4f) side = Vector3.Cross(way, new Vector3(0.36f, 0.48f, 0.8f));
        side.Normalize();
        up = Vector3.Cross(side, way);
        foreach (var sign in (ReadOnlySpan<float>)[-1f, 1f])
        {
            var normal = Vector3.Normalize(shading + side * sign * fold);
            // The parts of a lobed leaf are pointed, so they go around its middle.
            Vector2[] fan = outline.Length > 5 ? [new Vector2(0f, 0.42f), .. outline] : outline;
            BothSides(Array.ConvertAll(fan, Point), Array.ConvertAll(fan, Uv), normal);

            Vector3 Point(Vector2 p) => at + (way * (p.Y - 0.12f * p.Y * p.Y * (fold > 0f ? 1f : 0f)) + side * (p.X * sign * width) + up * (p.X * fold * 3f - 0.16f * p.Y * p.Y)) * size;
            Vector2 Uv(Vector2 p) => new(0.5f + p.X * sign, p.Y);
        }
    }

    // Both faces get the same light, as a thin leaf does.
    private void BothSides(ReadOnlySpan<Vector3> points, Vector2[] uvs, Vector3 normal)
    {
        var normals = new Vector3[points.Length];
        Array.Fill(normals, normal);
        Face(points, uvs, normals);
        // From the same first corner, which the faces go around.
        var back = points.ToArray();
        var backUvs = uvs.ToArray();
        Array.Reverse(back, 1, back.Length - 1);
        Array.Reverse(backUvs, 1, backUvs.Length - 1);
        Face(back, backUvs, normals);
    }

    private static Vector3 Soft(Vector3 way) => way.LengthSquared < 1e-6f ? Vector3.UnitY : Vector3.Normalize(Vector3.Normalize(way) + Vector3.UnitY * 0.25f);

    private static string LeafName(Random random) => random.NextSingle() switch { < 0.55f => Leaves[0], < 0.78f => Leaves[1], _ => Leaves[2] };

    private static Vector3 OnSphere(float t, float angle)
    {
        var y = 1f - 2f * t;
        var r = MathF.Sqrt(MathF.Max(0f, 1f - y * y));
        return new Vector3(MathF.Cos(angle) * r, y, MathF.Sin(angle) * r);
    }

    private static Vector3 Somewhere(Random random) => OnSphere(random.NextSingle(), random.NextSingle() * MathHelper.TwoPi);

    private static string Hex(Vector3 linear)
    {
        return $"#{Channel(linear.X):x2}{Channel(linear.Y):x2}{Channel(linear.Z):x2}";

        static byte Channel(float c)
        {
            c = Math.Clamp(c, 0f, 1f);
            return (byte)MathF.Round(255f * (c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f));
        }
    }

    // A pale leaf to be tinted: lighter veins, darker towards its edge and stalk.
    private static void DrawLeaf(string path)
    {
        const int size = 256;
        using var image = new LeafImage(size, size);
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var (u, v) = (MathF.Abs((x + 0.5f) / size - 0.5f), (y + 0.5f) / size);
            var shade = 0.80f - 0.45f * u - 0.10f * (1f - v) + 0.035f * MathF.Sin(x * 0.9f + MathF.Sin(y * 0.31f) * 3f) * MathF.Sin(y * 0.7f);
            var branch = MathF.Abs((v * 7f - u * 5.5f) % 1f - 0.5f) / 7f;
            shade += 0.15f * MathF.Max(0f, 1f - branch / 0.012f) * (1f - u);
            shade += 0.22f * MathF.Max(0f, 1f - u / 0.014f);
            var value = (byte)(Math.Clamp(shade, 0f, 1f) * 255f);
            image[x, y] = new Rgba32(value, value, (byte)(value * 0.92f));
        }
        ImageExtensions.SaveAsPng(image, path);
    }
}
