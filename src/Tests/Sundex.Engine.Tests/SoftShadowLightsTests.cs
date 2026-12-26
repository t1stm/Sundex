using OpenTK.Mathematics;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

public class SoftShadowLightsTests
{
    private const float Dt = 1f / 60f;
    private readonly SoftShadowLights _soft = new();
    private readonly List<Vector4> _bounds = [];
    private readonly List<LightShade> _shades = [];

    private void Add(float x, float intensity = 1f)
    {
        _bounds.Add(new Vector4(x, 0f, 0f, 10f));
        _shades.Add(new LightShade { ColorIntensity = new Vector4(1f, 1f, 1f, intensity) });
    }

    private void Run(int frames, float camera = 0f)
    {
        for (var f = 0; f < frames; f++) _soft.Update(_bounds.ToArray(), _shades.ToArray(), new Vector3(camera, 0f, 0f), 1f, Dt);
    }

    private int[] Lights => [_soft.Lights.X, _soft.Lights.Y, _soft.Lights.Z, _soft.Lights.W];

    [Fact]
    public void NearestLights_GetSoftEdges_WhichGrow()
    {
        for (var i = 0; i < 8; i++) Add(3f + 3f * i);
        Run(4);
        Assert.Equal([0, 1, 2, 3], Lights.Order());
        Assert.True(_soft.Radii.X < 0.02f, "The first edge is wide at once.");
        Run(30);
        Assert.Equal(new Vector4(0.05f), _soft.Radii);
    }

    [Fact]
    public void ALightThatLosesItsPlace_TurnsSharpFirst()
    {
        for (var i = 0; i < 8; i++) Add(3f + 3f * i);
        Run(40);
        var (lights, radii) = (_soft.Lights, _soft.Radii);
        for (var f = 0; f < 240; f++)
        {
            Run(1, 24f);
            for (var s = 0; s < 4; s++)
            {
                if (_soft.Lights[s] != lights[s]) Assert.True(radii[s] < 0.004f && _soft.Radii[s] == 0f, "An edge jumped.");
                else Assert.True(MathF.Abs(_soft.Radii[s] - radii[s]) < 0.004f, "An edge jumped.");
            }
            (lights, radii) = (_soft.Lights, _soft.Radii);
        }
        Assert.Equal([4, 5, 6, 7], Lights.Order());
    }

    [Fact]
    public void AHeldFlashlight_IsFirst_AndKeepsItsPlace_WhenLampsComeAndGo()
    {
        for (var i = 0; i < 6; i++) Add(3f + 3f * i);
        Add(0.2f, 5f);
        Run(40);
        var slot = Array.IndexOf(Lights, 6);
        Assert.True(slot >= 0);
        Assert.Equal(0.02f, _soft.Radii[slot], 4);
        _bounds.RemoveAt(5);
        _shades.RemoveAt(5);
        Run(1);
        Assert.Equal(5, _soft.Lights[slot]);
        Assert.Equal(0.02f, _soft.Radii[slot], 4);
        _bounds.Clear();
        _shades.Clear();
        Run(1);
        Assert.Equal([-1, -1, -1, -1], Lights);
    }
}
