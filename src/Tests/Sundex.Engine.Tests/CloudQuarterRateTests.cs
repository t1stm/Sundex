using System.Text.RegularExpressions;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

public class CloudQuarterRateTests
{
    /// <summary>One pixel of a 2x2 block takes its turn each frame, so four turns have to be four different pixels.</summary>
    [Fact]
    public void EachPixelOfABlock_HasOneTurnInFourFrames()
    {
        var order = Regex.Match(File.ReadAllText(Path.Combine(FindShaders(), "clouds.slang")), @"QuarterOrder\[4\] = \{(.*?)\};");
        Assert.True(order.Success);
        var pixels = Regex.Matches(order.Groups[1].Value, @"uint2\((\d)u, (\d)u\)")
            .Select(m => (X: int.Parse(m.Groups[1].Value), Y: int.Parse(m.Groups[2].Value))).ToArray();
        Assert.Equal([(0, 0), (0, 1), (1, 0), (1, 1)], pixels.Order());
    }

    /// <summary>A pipeline ignores a constant that its shader doesn't have, which would draw a quarter of the sky.</summary>
    [Fact]
    public void Shader_KnowsTheRate()
    {
        var constants = Render3DShaders.LoadOwned("clouds").Bundle.Reflection.Constants;
        Assert.Contains(constants, c => c.Name == "QuarterRate");
    }

    /// <summary>The groups reach the last pixel at any size, with none that would lie outside altogether.</summary>
    [Theory]
    [InlineData(false, 8)]
    [InlineData(true, 16)]
    public void Groups_CoverEverySize(bool quarterRate, int side)
    {
        for (var size = 1; size <= 200; size++)
        {
            var groups = AtmosphereSystem.CloudGroups(size, quarterRate);
            Assert.InRange(size, (groups - 1) * side + 1, groups * side);
        }
    }

    private static string FindShaders()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var shaders = Path.Combine(dir.FullName, "Engine", "Sundex.Render3D", "Assets", "Shaders");
            if (Directory.Exists(shaders)) return shaders;
        }
        throw new DirectoryNotFoundException("Could not locate Engine/Sundex.Render3D/Assets/Shaders.");
    }
}
