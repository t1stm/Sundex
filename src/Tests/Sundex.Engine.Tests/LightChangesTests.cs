using System.Runtime.CompilerServices;
using OpenTK.Mathematics;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

public class LightChangesTests
{
    [Fact]
    public void LowFrameRates_UpdateTheCacheMoreOften_OnlyAfterAChange()
    {
        Assert.Equal([1u, 1u, 3u, 3u, 3u], new[] { 120f, 60f, 30f, 15f, 5f }.Select(rate => RtRadianceCache.UpdatePasses(1f / rate, true)));
        Assert.Equal(1u, RtRadianceCache.UpdatePasses(1f / 15f, false));
    }

    private const float Dt = 1f / 60f;

    private readonly LightChanges _changes = new();
    private readonly List<Vector4> _bounds = [];
    private readonly List<LightShade> _shades = [];

    // A row of 100 lamps.
    public LightChangesTests()
    {
        for (var i = 0; i < 100; i++)
        {
            _bounds.Add(new Vector4(i, 3f, 0f, 8f));
            _shades.Add(Lamp(14f));
        }
        Assert.False(Step());
    }

    [Fact]
    public void Uniforms_MatchTheShader() => Assert.Equal(784, Unsafe.SizeOf<LightChanges.Uniforms>());

    [Fact]
    public void NothingChanged_NothingIsReported()
    {
        Assert.False(Step());
        Assert.Equal(0u, _changes.Current.Count);
    }

    [Fact]
    public void SwitchedFlashlight_ForgetsOldLight_ThenIsDone()
    {
        SwitchOnFlashlight();
        Assert.Equal(1u, _changes.Current.Count);
        Assert.True(_changes.Current.Items[0].Trusted.X < 0f);
        // The cone is wider by what merging lets a later one stick out.
        Assert.Equal(32f, MathHelper.RadiansToDegrees(MathF.Acos(_changes.Current.Items[0].DirCosOuter.W)), 0.1f);
        Wait();
        Assert.Equal(0u, _changes.Current.Count);
    }

    [Fact]
    public void TurningFlashlight_IsCoveredWhereItPoints()
    {
        SwitchOnFlashlight();
        for (var f = 1; f <= 60; f++)
        {
            _shades[100] = Flashlight(f * 3f);
            Step();
            var direction = Vector3.Normalize(_shades[100].SpotDirScale.Xyz);
            var covered = false;
            for (var i = 0; i < _changes.Current.Count; i++)
                covered |= Vector3.Dot(_changes.Current.Items[i].DirCosOuter.Xyz, direction) > 0.99f && _changes.Current.Items[i].Trusted.X < 0.1f;
            Assert.True(covered, $"frame {f}");
        }
    }

    [Fact]
    public void SlowerTurn_KeepsMoreOfTheOldLight()
    {
        SwitchOnFlashlight();
        Wait();
        _shades[100] = Flashlight(1f);
        Step();
        var slow = _changes.Current.Items[0].Trusted.X;
        Wait();
        _shades[100] = Flashlight(11f);
        Step();
        Assert.True(_changes.Current.Items[0].Trusted.X < slow);
    }

    [Fact]
    public void RemovedLamp_IsOneChange()
    {
        _bounds.RemoveAt(50);
        _shades.RemoveAt(50);
        Assert.False(Step());
        Assert.Equal(1u, _changes.Current.Count);
        Assert.Equal(50f, _changes.Current.Items[0].PosRadius.X);
    }

    [Fact]
    public void SmallDriftAndFarLamps_AreIgnored()
    {
        for (var i = 0; i < 100; i++) _shades[i] = Lamp(14f * 1.05f);
        Assert.False(Step());
        _bounds.Add(new Vector4(500f, 3f, 0f, 8f));
        _shades.Add(Lamp(14f));
        Assert.False(Step());
        Assert.Equal(0u, _changes.Current.Count);
    }

    [Fact]
    public void ManyLampsAtOnce_AskForARefresh()
    {
        for (var i = 0; i < 30; i++) _shades[i] = Lamp(1f);
        Assert.True(Step());
    }

    [Fact]
    public void NotedChange_IsReportedOnce()
    {
        _changes.Note(new Vector3(5f, 2f, 0f), 12f, 1f);
        Assert.False(Step());
        Assert.Equal(1u, _changes.Current.Count);
        Assert.Equal(new Vector4(5f, 2f, 0f, 12f), _changes.Current.Items[0].PosRadius);
        Assert.True(_changes.Current.Items[0].Trusted.X < 0f);
        Wait();
        Assert.Equal(0u, _changes.Current.Count);
    }

    [Fact]
    public void Update_AllocatesNothing()
    {
        var bounds = _bounds.ToArray();
        var shades = _shades.ToArray();
        _changes.Update(bounds, shades, Vector3.Zero, Dt);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) _changes.Update(bounds, shades, Vector3.Zero, Dt);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    private bool Step() => _changes.Update(_bounds.ToArray(), _shades.ToArray(), Vector3.Zero, Dt);

    private void Wait()
    {
        for (var i = 0; i < 70; i++) Step();
    }

    private void SwitchOnFlashlight()
    {
        _bounds.Add(new Vector4(0f, 1.5f, 0f, 40f));
        _shades.Add(Flashlight(0f));
        Step();
    }

    private static LightShade Lamp(float intensity) =>
        new() { ColorIntensity = new Vector4(1f, 1f, 1f, intensity), SpotDirScale = new Vector4(0f, 0f, 0f, 1f) };

    // Turned by some degrees, with a cone from 7 to 24 degrees.
    private static LightShade Flashlight(float degrees)
    {
        var (sin, cos) = MathF.SinCos(MathHelper.DegreesToRadians(degrees));
        var outer = MathF.Cos(MathHelper.DegreesToRadians(24f));
        var scale = 1f / (MathF.Cos(MathHelper.DegreesToRadians(7f)) - outer);
        return new LightShade
        {
            ColorIntensity = new Vector4(1f, 0.93f, 0.82f, 600f), SpotDirScale = new Vector4(sin * scale, 0f, cos * scale, -outer * scale)
        };
    }
}
