using OpenTK.Mathematics;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

public class ShadowCascadeScaleTests
{
    /// <summary>
    ///     The soft sun shadows in r3d_lighting.slang read meters off a cascade's matrix: the length of its depth column is
    ///     the depth per meter towards the sun, and half that of its x column times the resolution the texels per meter.
    /// </summary>
    [Theory]
    [InlineData(ShadowCascades.MaxDistance)]
    [InlineData(40f)]
    public void MatrixColumns_GiveMetersInEveryCascade(float distance)
    {
        using var cascades = new ShadowCascades { Distance = distance };
        foreach (var sun in new[] { new Vector3(0.3f, -0.8f, 0.4f), new Vector3(-0.9f, -0.1f, 0.2f), -Vector3.UnitY })
        {
            var light = sun.Normalized();
            cascades.Update(new Vector3(120f, 7f, -55f), Vector3.UnitX, sun, 0b1111u);
            var receiver = new Vector3(121f, 6f, -54f);
            var side = Vector3.Cross(light, new Vector3(0.6f, 0.1f, -0.7f)).Normalized();
            for (var c = 0; c < ShadowCascades.CascadeCount; c++)
            {
                var m = cascades.LightViewProjections[c];
                var at = Vector3.TransformPosition(receiver, m);
                var caster = Vector3.TransformPosition(receiver - light * 5f, m);
                var beside = Vector3.TransformPosition(receiver + side * 0.5f, m);

                // Nearer the sun is the larger depth.
                Assert.Equal(5f, (caster.Z - at.Z) / m.Column2.Xyz.Length, 0.02f);
                Assert.True((caster.Xy - at.Xy).Length < 1e-3f);
                var texelsPerMeter = 0.5f * m.Column0.Xyz.Length * ShadowCascades.Resolution;
                Assert.Equal(ShadowCascades.Resolution / (2f * cascades.SplitDistances[c]), texelsPerMeter, texelsPerMeter * 1e-3f);
                Assert.Equal(0.5f * texelsPerMeter, (beside.Xy - at.Xy).Length * 0.5f * ShadowCascades.Resolution, texelsPerMeter * 1e-2f);
            }
        }
    }

    /// <summary>
    ///     While the camera walks and turns, the texels stay in place in the world, and so does the 4x4 pattern that thin
    ///     leaves are dithered in. Otherwise the shadows under trees flicker.
    /// </summary>
    [Fact]
    public void MovingCamera_ShiftsEveryCascadeByWholeDitherPatterns()
    {
        using var cascades = new ShadowCascades();
        var receiver = new Vector3(121f, 6f, -54f);
        foreach (var sun in new[] { new Vector3(0.3f, -0.8f, 0.4f), new Vector3(-0.9f, -0.1f, 0.2f), -Vector3.UnitY })
        {
            Span<Vector2> first = stackalloc Vector2[ShadowCascades.CascadeCount];
            Span<bool> moved = stackalloc bool[ShadowCascades.CascadeCount];
            for (var step = 0; step < 200; step++)
            {
                var (sin, cos) = MathF.SinCos(step * 0.013f);
                var position = new Vector3(120f + step * 0.037f, 7f + 0.05f * sin, -55f + step * 0.021f);
                cascades.Update(position, new Vector3(cos, 0f, sin), sun, 0b1111u);
                for (var c = 0; c < ShadowCascades.CascadeCount; c++)
                {
                    var texel = Vector3.TransformPosition(receiver, cascades.LightViewProjections[c]).Xy * (0.5f * ShadowCascades.Resolution);
                    if (step == 0) first[c] = texel;
                    var patterns = (texel - first[c]) / 4f;
                    var whole = new Vector2(MathF.Round(patterns.X), MathF.Round(patterns.Y));
                    moved[c] |= whole != Vector2.Zero;
                    Assert.True((patterns - whole).Length < 0.02f, $"Cascade {c} is {patterns} patterns away in step {step}.");
                }
            }
            for (var c = 0; c < ShadowCascades.CascadeCount; c++) Assert.True(moved[c], $"Cascade {c} never moved.");
        }
    }
}
