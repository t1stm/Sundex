using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer.Abstract;

/// <summary>A renderable drawn with an optional 2D UI-space render transform.</summary>
public interface ITransformable
{
    /// <summary>Transform in UI space applied before the camera's view-projection; null for identity.</summary>
    Matrix4? RenderTransform { get; set; }
}
