using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer.Cameras;

/// <summary>
///     3D perspective camera using reversed Z (near = 1, infinite far = 0) and optional sub-pixel NDC jitter.
/// </summary>
public sealed class PerspectiveCamera : Camera
{
    private float _fieldOfViewY;
    private float _nearPlane;
    private Vector2 _jitter;
    private Matrix4 _viewMatrix = Matrix4.Identity;
    private Matrix4 _projectionMatrix = Matrix4.Identity;

    public PerspectiveCamera(Vector3 position, Vector2i viewport, float fieldOfViewY = 1.0471976f, float nearPlane = 0.1f)
        : base(position, viewport)
    {
        _fieldOfViewY = fieldOfViewY;
        _nearPlane = Math.Max(1e-4f, nearPlane);
        UpdateMatrix();
    }

    public float FieldOfViewY
    {
        get => _fieldOfViewY;
        set
        {
            _fieldOfViewY = Math.Clamp(value, 0.01f, MathHelper.Pi - 0.01f);
            UpdateMatrix();
        }
    }

    public float NearPlane
    {
        get => _nearPlane;
        set
        {
            _nearPlane = Math.Max(1e-4f, value);
            UpdateMatrix();
        }
    }

    public Vector2 Jitter
    {
        get => _jitter;
        set
        {
            _jitter = value;
            UpdateMatrix();
        }
    }

    public void LookAt(Vector3 target)
    {
        var dir = target - Position;
        if (dir.LengthSquared <= 1e-12f) return;
        Front = Vector3.Normalize(dir);
        UpdateMatrix();
    }

    public Matrix4 GetViewMatrix() => _viewMatrix;
    public Matrix4 GetProjectionMatrix() => _projectionMatrix;

    /// <summary>The view-projection for positions relative to the camera, which stays exact however far out it is.</summary>
    public Matrix4 GetRelativeVPMatrix()
    {
        var rotation = _viewMatrix;
        rotation.Row3 = Vector4.UnitW;
        return rotation * _projectionMatrix;
    }

    /// <summary>The inverse of the view-projection, more exact than inverting it far from the origin.</summary>
    public Matrix4 GetInverseVPMatrix() => GetRelativeVPMatrix().Inverted() * Matrix4.CreateTranslation(Position);

    public override void UpdateMatrix()
    {
        var w = Math.Max(1, Viewport.X);
        var h = Math.Max(1, Viewport.Y);
        var aspect = (float)w / h;
        var f = 1f / MathF.Tan(_fieldOfViewY * 0.5f);

        // Keep the basis independent of world-position rounding.
        _viewMatrix = Matrix4.LookAt(Vector3.Zero, Front, Up);
        _viewMatrix.Row3 = Vector4.TransformRow(new Vector4(-Position, 1f), _viewMatrix);

        // Reversed-Z infinite far plane for row-vector multiplication (v * View * Projection):
        // z_clip = near, w_clip = -z_view => ndc.z = near / (-z_view) in [0..1].
        _projectionMatrix = new Matrix4(
            f / aspect, 0f, 0f, 0f,
            0f, f, 0f, 0f,
            -_jitter.X, -_jitter.Y, 0f, -1f,
            0f, 0f, _nearPlane, 0f);

        InnerVPMatrix = _viewMatrix * _projectionMatrix;
    }
}
