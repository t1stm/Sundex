using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>The temporal upscalers <see cref="ReferenceRenderer3D" /> can resolve its frame with.</summary>
public enum Upscaler
{
    /// <summary>No upscaler. Below a render scale of 1, Tonemap stretches the frame bilinearly.</summary>
    Off,

    /// <summary>AMD FSR 3.1, ported to the engine's compute passes. Runs on any GPU with compute.</summary>
    Fsr3,

    /// <summary>AMD FSR 4 through AMD's <c>ffx_api</c> library. Needs that library and a GPU it supports.</summary>
    Fsr4
}

/// <summary>One frame's inputs to an upscaler. All textures are render size except <see cref="Output" />.</summary>
internal readonly struct UpscaleInputs
{
    /// <summary>HDR colour before tonemapping, with every transparent drawn.</summary>
    public required GPUTexture Color { get; init; }

    /// <summary>Reversed-Z depth with an infinite far plane: a depth buffer for FSR 3, an R32F texture for FSR 4.</summary>
    public required GPUTexture Depth { get; init; }

    /// <summary>Current minus previous position in UV units, without jitter.</summary>
    public required GPUTexture Velocity { get; init; }

    /// <summary>How much each pixel should trust this frame over history, 0 to 1.</summary>
    public required GPUTexture Reactive { get; init; }

    /// <summary>The upscaled HDR colour, output size, written as a storage image.</summary>
    public required GPUTexture Output { get; init; }

    public required Vector2i RenderSize { get; init; }
    public required Vector2i OutputSize { get; init; }

    /// <summary>This frame's sub-pixel jitter in render pixels, y down.</summary>
    public required Vector2 Jitter { get; init; }

    public required float Exposure { get; init; }
    public required float Sharpness { get; init; }
    public required float DeltaTime { get; init; }
    public required float Near { get; init; }
    public required float VerticalFov { get; init; }

    /// <summary>Discard all history, as after a camera cut.</summary>
    public required bool Reset { get; init; }
}

/// <summary>A temporal upscaler the renderer dispatches between the scene and post-processing.</summary>
internal interface IUpscaler : IDisposable
{
    /// <summary>Why it can't run on this device, or null when it can.</summary>
    string? UnavailableReason { get; }

    /// <summary>Records the upscale. Runs between passes, after <see cref="UpscaleInputs.Color" /> is final.</summary>
    void Dispatch(ICommandList commands, in UpscaleInputs inputs);
}
