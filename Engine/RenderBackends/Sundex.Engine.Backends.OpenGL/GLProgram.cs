using OpenTK.Graphics.OpenGL;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Backends.OpenGL;

/// <summary>A native program for OpenGL code running inside GLGraphicsDevice.RunNative.</summary>
public sealed class GLProgram(Shader shader) : IDisposable
{
    private int _handle;
    private bool _disposed;

    public void Use()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_handle == 0) _handle = Link(shader.Bundle);
        GL.UseProgram(_handle);
    }

    public void SetUniform(string name, int value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_handle == 0) throw new InvalidOperationException("Call Use before setting uniforms.");
        var location = GL.GetUniformLocation(_handle, name);
        if (location == -1) throw new ArgumentException($"The program has no active uniform named {name}.", nameof(name));
        GL.Uniform1i(location, value);
    }

    public void Dispose()
    {
        if (_handle != 0) GL.DeleteProgram(_handle);
        _handle = 0;
        _disposed = true;
    }

    internal static int Link(ShaderBundle bundle, bool webGL = false)
    {
        var entries = bundle.EntryPoints;
        var shaders = new int[entries.Count];
        var program = GL.CreateProgram();
        try
        {
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                var shader = shaders[index] = GL.CreateShader(entry.Stage switch
                {
                    ShaderStage.Vertex => ShaderType.VertexShader,
                    ShaderStage.Fragment => ShaderType.FragmentShader,
                    ShaderStage.Compute => ShaderType.ComputeShader,
                    _ => throw new ArgumentOutOfRangeException(nameof(bundle))
                });
                var code = webGL ? entry.GlslEs : entry.GlslDesktop;
                GL.ShaderSource(shader, code);
                GL.CompileShader(shader);
                GL.GetShaderi(shader, ShaderParameterName.CompileStatus, out var compiled);
                if (compiled == 0)
                {
                    GL.GetShaderInfoLog(shader, out var error);
                    throw new InvalidOperationException($"Failed to compile {entry.Name} ({entry.Stage}): {error}");
                }
                GL.AttachShader(program, shader);
            }

            GL.LinkProgram(program);
            GL.GetProgrami(program, ProgramProperty.LinkStatus, out var linked);
            if (linked == 0)
            {
                GL.GetProgramInfoLog(program, out var error);
                throw new InvalidOperationException($"Failed to link shader program: {error}");
            }
            foreach (var shader in shaders) GL.DetachShader(program, shader);
            return program;
        }
        catch
        {
            GL.DeleteProgram(program);
            throw;
        }
        finally
        {
            // Emscripten invalidates the GL name as soon as DeleteShader is called.
            foreach (var shader in shaders)
                if (shader != 0) GL.DeleteShader(shader);
        }
    }
}
