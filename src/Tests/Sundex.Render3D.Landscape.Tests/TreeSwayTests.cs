using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Water;

namespace Sundex.Render3D.Landscape.Tests;

public class TreeSwayTests
{
    /// <summary>The top of a traced tree has to be where TreeWindSway in tree_common.slang draws it.</summary>
    [Theory]
    [InlineData(6f)]
    [InlineData(18f)]
    [InlineData(40f)]
    public void LeaningTop_IsWhereTheTreeIsDrawn(float height)
    {
        var position = new Vector2(-1230f, 415f);
        var axisAmp = new Vector4(0.6f, 0.8f, 0.4f, 0f);
        const float phase = 12.3f;

        var wave = (position.X * 0.6f + position.Y * 0.8f) * 0.22f - phase + (position.X * -0.8f + position.Y * 0.6f) * 0.11f;
        var bend = MathF.Pow(MathF.Min(height, 28f) / 18f, 2f) * 0.4f;
        var along = (0.35f + 0.65f * MathF.Sin(wave)) * bend;
        var across = 0.22f * MathF.Cos(wave) * bend;
        var drawn = new Vector2(0.6f * along - 0.8f * across, 0.8f * along + 0.6f * across);

        var top = GpuTrees.SwayLean(position, height, axisAmp, phase) * height;
        Assert.InRange(Vector2.Distance(top, drawn), 0f, 1e-3f);
        Assert.Equal(Vector2.Zero, GpuTrees.SwayLean(position, height, default, 0f));
    }

    [Fact]
    public void WaveBounds_HoldTheWaterAndItsWaves()
    {
        WaterVertex[] vertices = [new() { Position = new Vector3(-10f, 6f, 4f) }, new() { Position = new Vector3(30f, 6f, 24f) }];
        var (center, extent) = GpuWater.WaveBounds(vertices, waveScale: 2f);
        Assert.Equal(new Vector3(10f, 6f, 14f), center);
        Assert.Equal(new Vector3(23f, 3f, 13f), extent);
    }
}
