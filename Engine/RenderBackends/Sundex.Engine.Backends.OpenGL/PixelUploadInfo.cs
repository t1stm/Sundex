using OpenTK.Graphics.OpenGL;

namespace Sundex.Engine.Backends.OpenGL;

internal readonly struct PixelUploadInfo(PixelFormat format, PixelType type)
{
    public PixelFormat Format { get; } = format;
    public PixelType Type { get; } = type;
}