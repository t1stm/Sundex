using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;

namespace Sundex.Engine.Backends.OpenGL;

/// <summary>OpenGL 3.3 core on desktop. The driver may give a newer version, which the device uses where it helps.</summary>
public sealed class OpenGLBackend(DeviceRequirements requirements = DeviceRequirements.None) : GraphicsBackend
{
    private static readonly Version ContextVersion = new(3, 3);

    public override string Name => "OpenGL";

    /// <summary>Opens a hidden window with this backend's context, which fails if the driver can't give one.</summary>
    public override unsafe bool Probe(out string reason)
    {
        if (requirements != DeviceRequirements.None)
        {
            reason = "OpenGL does not support the requested 3D/Vulkan requirements.";
            return false;
        }
        // Raw GLFW, not a NativeWindow: OpenTK's default error handler throws from inside a native
        // callback, which aborts the process instead of reaching a catch.
        string? error = null;
        GLFWProvider.EnsureInitialized();
        GLFWProvider.SetErrorCallback((_, description) => error ??= description);
        try
        {
            GLFW.DefaultWindowHints();
            GLFW.WindowHint(WindowHintBool.Visible, false);
            GLFW.WindowHint(WindowHintClientApi.ClientApi, ClientApi.OpenGlApi);
            GLFW.WindowHint(WindowHintInt.ContextVersionMajor, ContextVersion.Major);
            GLFW.WindowHint(WindowHintInt.ContextVersionMinor, ContextVersion.Minor);
            GLFW.WindowHint(WindowHintOpenGlProfile.OpenGlProfile, OpenGlProfile.Core);
            GLFW.WindowHint(WindowHintBool.OpenGLForwardCompat, true);
            var window = GLFW.CreateWindow(1, 1, "", null, null);
            if (window != null) GLFW.DestroyWindow(window);
            reason = window != null ? "" : error ?? $"GLFW could not open an OpenGL {ContextVersion} window.";
            return window != null;
        }
        finally
        {
            GLFW.DefaultWindowHints();
            // OpenTK's own handler is private; this one throws the same exception.
            GLFWProvider.SetErrorCallback(static (code, description) => throw new GLFWException(description, code));
        }
    }

    /// <summary>Keeps the app's other context flags, such as <see cref="ContextFlags.Debug" />.</summary>
    public override void ConfigureWindow(NativeWindowSettings settings)
    {
        settings.API = ContextAPI.OpenGL;
        settings.APIVersion = ContextVersion;
        settings.Profile = ContextProfile.Core;
        settings.Flags |= ContextFlags.ForwardCompatible;
    }

    public override IGraphicsDevice CreateDevice(NativeWindow window, ILogger logger)
    {
        var device = new GLGraphicsDevice(logger, window.Context.SwapBuffers);
        device.Initialize();
        return device;
    }
}
