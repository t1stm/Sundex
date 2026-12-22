using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Render3D.Landscape;

/// <summary>Weber and Penn's crown outlines: how long a trunk's branches grow at each height.</summary>
internal enum TreeShape
{
    Conical,
    Spherical,
    Hemispherical,
    Cylindrical,
    TaperedCylindrical,
    Flame,
    InverseConical,
    TendFlame
}

/// <summary>
///     The stems of one level, after Weber and Penn (1995). Level 0 is the trunk, and each later level grows
///     off the one before it. Angles are in degrees.
/// </summary>
internal sealed record StemLevel
{
    /// <summary>Length relative to the parent stem. The trunk's is 1.</summary>
    public float Length { get; init; } = 1f;

    public float LengthV { get; init; }

    /// <summary>How far the radius narrows from base to tip, from 0 to 1.</summary>
    public float Taper { get; init; } = 1f;

    /// <summary>Segments along each stem. Each one can bend.</summary>
    public int Segments { get; init; } = 3;

    /// <summary>Bend from base to tip. Positive bends away from the parent stem.</summary>
    public float Curve { get; init; }

    /// <summary>Random bend, spread over the segments.</summary>
    public float CurveV { get; init; }

    /// <summary>Stems of this level on each parent stem, at most. Unused for the trunk.</summary>
    public int Branches { get; init; }

    /// <summary>Angle between a stem and its parent.</summary>
    public float DownAngle { get; init; }

    public float DownAngleV { get; init; }

    /// <summary>Turn around the parent from one stem of this level to the next.</summary>
    public float Rotate { get; init; } = 140f;

    public float RotateV { get; init; }

    /// <summary>Sides of the bark tube.</summary>
    public int Sides { get; init; } = 4;
}

/// <summary>A species' Weber-Penn parameters and colours. Lengths are in metres, colours linear.</summary>
internal sealed record TreeSpecies
{
    public static readonly TreeSpecies Oak = new()
    {
        Name = "Oak",
        Shape = TreeShape.Spherical,
        Height = 11f,
        HeightV = 2.5f,
        BaseSize = 0.3f,
        Ratio = 0.03f,
        RatioPower = 1.3f,
        AttractionUp = 0.3f,
        Levels =
        [
            new() { Taper = 0.8f, Segments = 6, CurveV = 25f, Sides = 10 },
            new()
            {
                Length = 0.55f, LengthV = 0.1f, Taper = 0.9f, Segments = 4, Curve = -20f, CurveV = 50f, Branches = 16,
                DownAngle = 60f, DownAngleV = 15f, RotateV = 30f, Sides = 6
            },
            new() { Length = 0.4f, LengthV = 0.1f, CurveV = 60f, Branches = 9, DownAngle = 45f, DownAngleV = 15f, RotateV = 40f, Sides = 3 }
        ],
        Leaves = 32,
        LeafLength = 0.45f,
        LeafWidth = 0.32f,
        BarkColor = new Vector3(0.115f, 0.092f, 0.069f),
        BarkMaterial = new(scale: 64, noiseOctaves: 4, warpStrength: 0.20f, displacementHeight: 0.008f, normalIntensity: 0.026f),
        LeafColor = new Vector3(0.064f, 0.122f, 0.037f),
        SeasonOffset = 0.0f
    };

    public static readonly TreeSpecies Birch = new()
    {
        Name = "Birch",
        Shape = TreeShape.TendFlame,
        Height = 14f,
        HeightV = 3f,
        BaseSize = 0.35f,
        Ratio = 0.017f,
        RatioPower = 1.2f,
        AttractionUp = -0.5f,
        Levels =
        [
            new() { Taper = 0.95f, Segments = 8, CurveV = 15f, Sides = 8 },
            new()
            {
                Length = 0.32f, LengthV = 0.08f, Segments = 4, Curve = -25f, CurveV = 30f, Branches = 24,
                DownAngle = 40f, DownAngleV = 10f, RotateV = 40f, Sides = 5
            },
            new() { Length = 0.55f, CurveV = 40f, Branches = 7, DownAngle = 45f, DownAngleV = 15f, Sides = 3 }
        ],
        Leaves = 29,
        LeafLength = 0.34f,
        LeafWidth = 0.24f,
        BarkColor = new Vector3(0.44f, 0.42f, 0.37f),
        BarkMaterial = new(scale: 12, noiseOctaves: 3, warpStrength: 0.15f, displacementHeight: 0.003f, normalIntensity: 0.009f),
        LeafColor = new Vector3(0.116f, 0.186f, 0.048f),
        SeasonOffset = -0.18f
    };

    public static readonly TreeSpecies Spruce = new()
    {
        Name = "Spruce",
        Shape = TreeShape.Conical,
        Height = 16f,
        HeightV = 4f,
        BaseSize = 0.08f,
        Ratio = 0.02f,
        RatioPower = 1.1f,
        Levels =
        [
            new() { Segments = 8, CurveV = 6f, Sides = 8 },
            new()
            {
                Length = 0.28f, LengthV = 0.05f, Curve = 25f, CurveV = 15f, Branches = 55, DownAngle = 80f,
                DownAngleV = 10f, RotateV = 20f
            }
        ],
        Leaves = 72,
        LeafLength = 0.48f,
        LeafWidth = 0.12f,
        BarkColor = new Vector3(0.095f, 0.066f, 0.047f),
        BarkMaterial = new(scale: 39, noiseOctaves: 4, warpStrength: 0.18f, displacementHeight: 0.006f, normalIntensity: 0.016f),
        LeafColor = new Vector3(0.02f, 0.07f, 0.03f),
        SeasonOffset = 0.0f
    };

    public static readonly TreeSpecies[] All = [Oak, Birch, Spruce];

    public required string Name { get; init; }
    public required TreeShape Shape { get; init; }
    public required float Height { get; init; }
    public float HeightV { get; init; }

    /// <summary>Fraction of the trunk, from the ground, that grows no branches.</summary>
    public float BaseSize { get; init; }

    /// <summary>Trunk radius over trunk length.</summary>
    public required float Ratio { get; init; }

    /// <summary>How fast radii shrink with length from one level to the next.</summary>
    public float RatioPower { get; init; } = 1f;

    /// <summary>How strongly stems from level 2 on bend up, or down when negative.</summary>
    public float AttractionUp { get; init; }

    public required StemLevel[] Levels { get; init; }

    /// <summary>Leaves on each stem of the last level, at most.</summary>
    public int Leaves { get; init; }

    public float LeafLength { get; init; }
    public float LeafWidth { get; init; }
    public Vector3 BarkColor { get; init; }
    public SurfaceMaterialSettings BarkMaterial { get; init; }
    public Vector3 LeafColor { get; init; }
    public float SeasonOffset { get; init; }
}

/// <summary>
///     Grows a tree from its species' Weber-Penn parameters into a mesh. A cut-down version of the model in
///     "Real-Time GPU Tree Generation" (Kuth et al. 2025), run once per variant on the CPU.
/// </summary>
internal static class TreeGenerator
{
    /// <summary>Meshes baked per species. Every tree instances one of them.</summary>
    public const int Variants = 6;

    /// <summary>
    ///     Screen sizes, as bounding-sphere diameter over screen height, below which a tree drops from one level of
    ///     detail to the next.
    /// </summary>
    public static readonly float[] LodScreenSizes = [0.25f, 0.1f];

    private const float GoldenAngle = 137.5f;

    // Each level draws the same grown tree with less: stems thinner than MinBarkRadius only carry leaves, like the
    // paper's distant stems, and of every LeafStride leaves one stays, grown to keep the crown's leaf area.
    private static readonly Detail[] Levels =
    [
        new(MinBarkRadius: 0.012f, MaxSides: int.MaxValue, RingStride: 1, LeafStride: 1),
        new(MinBarkRadius: 0.03f, MaxSides: 5, RingStride: 1, LeafStride: 2),
        new(MinBarkRadius: 0.07f, MaxSides: 3, RingStride: 2, LeafStride: 4)
    ];

    /// <summary>
    ///     One tree of <paramref name="species" /> at each level of detail, finest first: submesh 0 is its bark,
    ///     submesh 1 its leaves. Every level grows from the same seed, so they share one shape.
    /// </summary>
    public static CookedMesh[] Generate(TreeSpecies species, int seed) =>
        [.. Levels.Select(detail => new Builder(species, new Random(seed), detail).Build())];

    private readonly record struct Detail(float MinBarkRadius, int MaxSides, int RingStride, int LeafStride);

    // ponytail: no stem splits (Weber-Penn's clones) and no leaf shapes; add them when a species needs them.
    // ponytail: levels switch at once; cross-fade them in the shader if the pops show.
    private sealed class Builder(TreeSpecies species, Random random, Detail detail)
    {
        private readonly Part _bark = new();
        private readonly Part _leaves = new();
        private float _trunkLength;

        public CookedMesh Build()
        {
            _trunkLength = species.Height + Vary(species.HeightV);
            Stem(0, Vector3.Zero, Vector3.UnitY, Vector3.UnitX, _trunkLength, _trunkLength * species.Ratio);
            RoundCrown();

            var barkVertices = (uint)_bark.Positions.Count;
            var positions = _bark.Positions.Concat(_leaves.Positions).ToArray();
            var indices = _bark.Indices.Concat(_leaves.Indices.Select(i => i + barkVertices)).ToArray();
            var (min, max) = Bounds(positions);
            var mesh = new CookedMesh
            {
                FloatPositions = positions,
                Normals = [.. _bark.Normals.Concat(_leaves.Normals).Select(CookedMesh.EncodeOctahedral)],
                Tangents = [.. _bark.Tangents.Concat(_leaves.Tangents).Select(CookedMesh.EncodeOctahedral)],
                TangentSigns = [.. Enumerable.Repeat((sbyte)1, positions.Length)],
                UVs = [.. _bark.Uvs.Concat(_leaves.Uvs).Select(uv => new CookedHalf2 { U = (Half)uv.X, V = (Half)uv.Y })],
                Indices = indices,
                BoundsMin = min,
                BoundsMax = max,
                BoundsCenter = (min + max) * 0.5f,
                BoundsRadius = (max - min).Length * 0.5f,
                Submeshes = [Submesh(_bark, 0, 0), Submesh(_leaves, (uint)_bark.Indices.Count, 1)],
                Lods = [new LodDescriptor { SubmeshCount = 2 }],
                Materials = [new CookedMaterial(), new CookedMaterial()]
            };
            mesh.BuildMeshlets();

            // Leaves draw from both sides, so their meshlets must not be culled for facing away.
            var leaves = mesh.Submeshes[1];
            for (var i = leaves.MeshletOffset; i < leaves.MeshletOffset + leaves.MeshletCount; i++)
                mesh.Meshlets[i].ConeCutoff = 1f;
            return mesh;
        }

        private void Stem(int level, Vector3 start, Vector3 dir, Vector3 right, float length, float radius)
        {
            var stem = species.Levels[level];
            var points = new Vector3[stem.Segments + 1];
            var dirs = new Vector3[stem.Segments + 1];
            var rights = new Vector3[stem.Segments + 1];
            var curve = MathHelper.DegreesToRadians(stem.Curve / stem.Segments);
            for (var s = 0; s <= stem.Segments; s++)
            {
                (points[s], dirs[s], rights[s]) = (start, dir, right);
                start += dir * (length / stem.Segments);
                var side = Rotate(right, dir, random.NextSingle() * MathHelper.TwoPi);
                dir = Rotate(Rotate(dir, right, curve), side, MathHelper.DegreesToRadians(Vary(stem.CurveV) / stem.Segments));
                if (level >= 2) dir = Vector3.Normalize(dir + Vector3.UnitY * (species.AttractionUp / stem.Segments));
                right = Vector3.Normalize(right - dir * Vector3.Dot(right, dir));
            }

            if (radius >= detail.MinBarkRadius)
                Tube(points, dirs, rights, radius, stem.Taper, Math.Min(stem.Sides, detail.MaxSides), length);
            if (level + 1 < species.Levels.Length) Branches(level, points, dirs, rights, length, radius);
            else Leaves(level, points, dirs, rights, length);
        }

        private void Branches(int level, Vector3[] points, Vector3[] dirs, Vector3[] rights, float length, float radius)
        {
            var child = species.Levels[level + 1];
            var first = level == 0 ? species.BaseSize : 0.15f;
            var count = level == 0 ? child.Branches : (int)MathF.Round(child.Branches * Fullness(level, length));
            var turn = random.NextSingle() * 360f;
            for (var c = 0; c < count; c++)
            {
                var t = first + (1f - first) * Math.Clamp((c + 0.5f + Vary(0.3f)) / count, 0f, 1f);
                var (at, dir, right) = Sample(points, dirs, rights, t);
                turn += child.Rotate + Vary(child.RotateV);
                var axis = Rotate(right, dir, MathHelper.DegreesToRadians(turn));
                var childDir = Rotate(dir, axis, MathHelper.DegreesToRadians(child.DownAngle + Vary(child.DownAngleV)));
                var childLength = level == 0
                    ? length * (child.Length + Vary(child.LengthV)) * ShapeRatio(species.Shape, (1f - t) / (1f - species.BaseSize))
                    : (child.Length + Vary(child.LengthV)) * length * (1f - 0.6f * t);
                var parentRadius = radius * (1f - species.Levels[level].Taper * t);
                var childRadius = MathF.Min(radius * MathF.Pow(childLength / length, species.RatioPower), parentRadius);
                Stem(level + 1, at, childDir, axis, childLength, childRadius);
            }
        }

        private void Leaves(int level, Vector3[] points, Vector3[] dirs, Vector3[] rights, float length)
        {
            var count = (int)MathF.Round(species.Leaves * Fullness(level, length));
            var turn = random.NextSingle() * 360f;
            for (var l = 0; l < count; l++)
            {
                var (at, dir, right) = Sample(points, dirs, rights, 0.15f + 0.85f * (l + 0.5f) / count);
                turn += GoldenAngle;
                var axis = Rotate(right, dir, MathHelper.DegreesToRadians(turn));
                var leafDir = Rotate(dir, axis, MathHelper.DegreesToRadians(45f + Vary(25f)));
                var side = Rotate(axis, leafDir, Vary(MathHelper.PiOver2));
                // Every leaf draws its random numbers, so the stems after it grow the same at every level.
                var size = (1f + Vary(0.2f)) * MathF.Sqrt(detail.LeafStride);
                if (l % detail.LeafStride == 0) Leaf(at, leafDir, side, species.LeafLength * size, species.LeafWidth * size);
            }
        }

        // Rings along the stem, every RingStride-th and the tip, joined into quads that face out.
        private void Tube(Vector3[] points, Vector3[] dirs, Vector3[] rights, float radius, float taper, int sides, float length)
        {
            var first = (uint)_bark.Positions.Count;
            var rings = Enumerable.Range(0, points.Length)
                .Where(s => s % detail.RingStride == 0 || s == points.Length - 1).ToArray();
            foreach (var s in rings)
            {
                var t = s / (float)(points.Length - 1);
                var ringRadius = radius * MathF.Max(1f - taper * t, 0.05f);
                var up = Vector3.Cross(dirs[s], rights[s]);
                for (var k = 0; k < sides; k++)
                {
                    var angle = k * MathHelper.TwoPi / sides;
                    var normal = rights[s] * MathF.Cos(angle) + up * MathF.Sin(angle);
                    _bark.Add(points[s] + normal * ringRadius, normal, Vector3.Cross(dirs[s], normal), new Vector2(k / (float)sides, t * length));
                }
            }

            for (var s = 0; s < rings.Length - 1; s++)
            for (var k = 0; k < sides; k++)
            {
                var a = first + (uint)(s * sides + k);
                var b = first + (uint)(s * sides + (k + 1) % sides);
                uint c = a + (uint)sides, d = b + (uint)sides;
                _bark.Indices.AddRange([a, b, d, a, d, c]);
            }
        }

        // A diamond: base, two sides and tip.
        private void Leaf(Vector3 at, Vector3 dir, Vector3 side, float length, float width)
        {
            var first = (uint)_leaves.Positions.Count;
            var normal = Vector3.Cross(dir, side);
            var middle = at + dir * (length * 0.4f);
            _leaves.Add(at, normal, dir, new Vector2(0.5f, 0f));
            _leaves.Add(middle + side * (width * 0.5f), normal, dir, new Vector2(1f, 0.4f));
            _leaves.Add(at + dir * length, normal, dir, new Vector2(0.5f, 1f));
            _leaves.Add(middle - side * (width * 0.5f), normal, dir, new Vector2(0f, 0.4f));
            _leaves.Indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }

        // Leaf normals lean out from the crown's centre, so the crown shades as one rounded mass instead of
        // as cards lit the same from both sides.
        private void RoundCrown()
        {
            if (_leaves.Positions.Count == 0) return;
            var centre = _leaves.Positions.Aggregate(Vector3.Zero, (sum, p) => sum + p) / _leaves.Positions.Count;
            for (var i = 0; i < _leaves.Normals.Count; i++)
            {
                var outward = Vector3.Normalize(_leaves.Positions[i] - centre);
                var face = _leaves.Normals[i];
                if (Vector3.Dot(face, outward) < 0f) face = -face;
                _leaves.Normals[i] = Vector3.Normalize(face * 0.35f + outward * 0.65f);
            }
        }

        // Stems of a level shorter than its longest get fewer children and leaves.
        private float Fullness(int level, float length)
        {
            var longest = _trunkLength;
            for (var l = 1; l <= level; l++) longest *= species.Levels[l].Length + species.Levels[l].LengthV;
            return Math.Clamp(length / longest, 0.2f, 1f);
        }

        public float Vary(float spread) => (random.NextSingle() * 2f - 1f) * spread;
    }

    private sealed class Part
    {
        public readonly List<Vector3> Positions = [];
        public readonly List<Vector3> Normals = [];
        public readonly List<Vector3> Tangents = [];
        public readonly List<Vector2> Uvs = [];
        public readonly List<uint> Indices = [];

        public void Add(Vector3 position, Vector3 normal, Vector3 tangent, Vector2 uv)
        {
            Positions.Add(position);
            Normals.Add(normal);
            Tangents.Add(tangent);
            Uvs.Add(uv);
        }
    }

    private static SubmeshDescriptor Submesh(Part part, uint indexOffset, int material)
    {
        var (min, max) = Bounds(part.Positions);
        return new SubmeshDescriptor
        {
            IndexOffset = indexOffset, IndexCount = (uint)part.Indices.Count, MaterialIndex = material, BoundsMin = min, BoundsMax = max
        };
    }

    private static (Vector3 Min, Vector3 Max) Bounds(IReadOnlyCollection<Vector3> positions) => positions.Count == 0
        ? (Vector3.Zero, Vector3.Zero)
        : (positions.Aggregate(new Vector3(float.MaxValue), Vector3.ComponentMin),
            positions.Aggregate(new Vector3(float.MinValue), Vector3.ComponentMax));

    private static (Vector3 At, Vector3 Dir, Vector3 Right) Sample(Vector3[] points, Vector3[] dirs, Vector3[] rights, float t)
    {
        var f = t * (points.Length - 1);
        var i = Math.Min((int)f, points.Length - 2);
        return (Vector3.Lerp(points[i], points[i + 1], f - i), dirs[i], rights[i]);
    }

    private static Vector3 Rotate(Vector3 v, Vector3 axis, float angle) => Vector3.Transform(v, Quaternion.FromAxisAngle(axis, angle));

    // Weber and Penn's ratio: 1 at the bottom of the crown, 0 at the top.
    private static float ShapeRatio(TreeShape shape, float ratio) => shape switch
    {
        TreeShape.Conical => 0.2f + 0.8f * ratio,
        TreeShape.Spherical => 0.2f + 0.8f * MathF.Sin(MathF.PI * ratio),
        TreeShape.Hemispherical => 0.2f + 0.8f * MathF.Sin(0.5f * MathF.PI * ratio),
        TreeShape.Cylindrical => 1f,
        TreeShape.TaperedCylindrical => 0.5f + 0.5f * ratio,
        TreeShape.Flame => ratio <= 0.7f ? ratio / 0.7f : (1f - ratio) / 0.3f,
        TreeShape.InverseConical => 1f - 0.8f * ratio,
        _ => ratio <= 0.7f ? 0.5f + 0.5f * ratio / 0.7f : 0.5f + 0.5f * (1f - ratio) / 0.3f
    };
}
