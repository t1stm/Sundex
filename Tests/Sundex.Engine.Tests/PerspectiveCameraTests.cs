using OpenTK.Mathematics;
using Sundex.Engine.Backends.OpenGL;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;

namespace Sundex.Engine.Tests;

public class PerspectiveCameraTests
{
    [Fact]
    public void ReversedZ_InfiniteFar_MapsNearToOne_AndFarTowardZero()
    {
        var cam = new PerspectiveCamera(Vector3.Zero, new Vector2i(1280, 720), MathHelper.DegreesToRadians(60f), nearPlane: 0.5f);
        var vp = cam.GetVPMatrix();

        float ProjectDepth(float zWorld)
        {
            var v = new Vector4(0f, 0f, zWorld, 1f);
            var clip = v * vp;
            return clip.Z / clip.W;
        }

        Assert.Equal(1.0f, ProjectDepth(-0.5f), 4);
        Assert.Equal(0.5f, ProjectDepth(-1.0f), 4);
        Assert.Equal(0.001f, ProjectDepth(-500.0f), 4);
    }

    [Fact]
    public void Jitter_OffsetsProjectedNdcXY()
    {
        var cam = new PerspectiveCamera(Vector3.Zero, new Vector2i(100, 100), MathHelper.DegreesToRadians(60f), nearPlane: 0.1f)
        {
            Jitter = new Vector2(0.02f, -0.03f)
        };
        var clip = new Vector4(0f, 0f, -2f, 1f) * cam.GetVPMatrix();
        Assert.Equal(0.02f, clip.X / clip.W, 4);
        Assert.Equal(-0.03f, clip.Y / clip.W, 4);
    }

    [Fact]
    public void OpenGLBackend_Rejects_Renderer3D_Requirement()
    {
        var gl = new OpenGLBackend(DeviceRequirements.Renderer3D);
        Assert.False(gl.Probe(out var reason));
        Assert.Contains("3D", reason, StringComparison.OrdinalIgnoreCase);
    }
}
