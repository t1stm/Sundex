using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;

namespace Sundex.Render3D;

/// <summary>
///     AMD FSR 4 through AMD's <c>ffx_api</c> library (FidelityFX SDK 2.4), on the Vulkan backend. On Windows it loads
///     AMD's <c>amd_fidelityfx_loader_vk.dll</c>, which finds <c>amd_fidelityfx_upscaler_vk.dll</c>, next to the
///     executable. AMD ships no Linux build, so on Linux it loads fsr4up-vk's <c>amd_fidelityfx_upscaler_vk.so</c> from
///     <c>runtimes/</c> (see BUILDING.md). <c>SUNDEX_FFX_LIBRARY</c> names another library to load instead.
///     The structs below mirror <c>ffx_api.h</c>, <c>ffx_api_types.h</c>, <c>ffx_upscale.h</c> and <c>vk/ffx_api_vk.h</c>.
/// </summary>
internal sealed unsafe class FfxUpscaler : IUpscaler
{
    private const string WindowsLibrary = "amd_fidelityfx_loader_vk.dll";
    private const string LinuxLibrary = "runtimes/linux-x64/native/amd_fidelityfx_upscaler_vk.so";

    // ffx_api.h and ffx_upscale.h
    private const ulong QueryGetVersions = 4;
    private const ulong OverrideVersion = 5;
    private const ulong CreateUpscale = 0x00010000;
    private const ulong DispatchUpscale = 0x00010001;
    private const ulong CreateBackendVk = 0x01000003;
    private const uint ReturnOk = 0;

    // FfxApiCreateContextUpscaleFlags: HDR, inverted, infinite depth, and FSR's own exposure.
    private const uint ContextFlags = (1 << 0) | (1 << 3) | (1 << 4) | (1 << 5);

    // FfxApiResourceState and FfxApiResourceUsage
    private const uint StateUnorderedAccess = 1 << 1;
    private const uint StateComputeRead = 1 << 2;
    private const uint UsageRenderTarget = 1 << 0;
    private const uint UsageUav = 1 << 1;

    private readonly IVulkanNativeAccess? _vk;
    private readonly nint _library;
    private readonly delegate* unmanaged<nint*, Header*, nint, uint> _createContext;
    private readonly delegate* unmanaged<nint*, nint, uint> _destroyContext;
    private readonly delegate* unmanaged<nint*, Header*, uint> _query;
    private readonly delegate* unmanaged<nint*, Header*, uint> _dispatch;
    private readonly ulong _versionId;

    private nint _context;
    private Vector2i _contextSize;

    public FfxUpscaler(IGraphicsDevice device)
    {
        CheckLayouts();
        _vk = device as IVulkanNativeAccess;
        if (_vk is null)
        {
            UnavailableReason = "FSR 4 needs the Vulkan backend";
            return;
        }

        var path = SundexEnvironment.FfxLibrary ??
                   Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? WindowsLibrary : LinuxLibrary);
        if (!NativeLibrary.TryLoad(path, out _library) ||
            !NativeLibrary.TryGetExport(_library, "ffxCreateContext", out var create) ||
            !NativeLibrary.TryGetExport(_library, "ffxDestroyContext", out var destroy) ||
            !NativeLibrary.TryGetExport(_library, "ffxQuery", out var query) ||
            !NativeLibrary.TryGetExport(_library, "ffxDispatch", out var dispatch))
        {
            UnavailableReason = "FSR 4 library not found";
            return;
        }

        _createContext = (delegate* unmanaged<nint*, Header*, nint, uint>)create;
        _destroyContext = (delegate* unmanaged<nint*, nint, uint>)destroy;
        _query = (delegate* unmanaged<nint*, Header*, uint>)query;
        _dispatch = (delegate* unmanaged<nint*, Header*, uint>)dispatch;
        _versionId = FindVersion4();
        if (_versionId == 0) UnavailableReason = "This GPU doesn't support FSR 4";
    }

    public string? UnavailableReason { get; private set; }

    /// <summary>The id of the newest upscaler provider with major version 4, or 0 when there is none.</summary>
    private ulong FindVersion4()
    {
        var deviceContext = DeviceContext();
        ulong count = 0;
        var desc = new QueryVersions
        {
            Header = new Header { Type = QueryGetVersions },
            CreateDescType = CreateUpscale,
            Device = &deviceContext,
            OutputCount = &count
        };
        if (_query(null, &desc.Header) != ReturnOk || count == 0) return 0;

        var ids = new ulong[count];
        var names = new nint[count];
        fixed (ulong* pIds = ids)
        fixed (nint* pNames = names)
        {
            desc.VersionIds = pIds;
            desc.VersionNames = pNames;
            if (_query(null, &desc.Header) != ReturnOk) return 0;
        }

        // AMD lists the newest provider first. Names read like "4.0.2", possibly after a product name.
        for (var i = 0; i < (int)count; i++)
        {
            var name = Marshal.PtrToStringUTF8(names[i]) ?? "";
            var digit = name.AsSpan().IndexOfAnyInRange('0', '9');
            if (digit >= 0 && name.AsSpan(digit).StartsWith("4.")) return ids[i];
        }

        return 0;
    }

    private VkDeviceContext DeviceContext() => new()
    {
        Device = _vk!.Device,
        PhysicalDevice = _vk.PhysicalDevice,
        GetDeviceProcAddr = _vk.GetDeviceProcAddr
    };

    public void Dispatch(ICommandList commands, in UpscaleInputs inputs)
    {
        if (UnavailableReason is not null) return;
        // The context is sized for the output; any render size up to it works without recreating it.
        if (_context == 0 || _contextSize != inputs.OutputSize)
        {
            DestroyContext();
            if (!CreateContext(inputs.OutputSize)) return;
        }

        var desc = new DispatchDesc
        {
            Header = new Header { Type = DispatchUpscale },
            Color = Resource(inputs.Color, false),
            Depth = Resource(inputs.Depth, false),
            MotionVectors = Resource(inputs.Velocity, false),
            Reactive = Resource(inputs.Reactive, false),
            Output = Resource(inputs.Output, true),
            Jitter = inputs.Jitter,
            // The renderer's motion vectors are current minus previous UV; FSR wants previous minus current pixels.
            MotionVectorScale = new Vector2(-inputs.RenderSize.X, -inputs.RenderSize.Y),
            RenderSize = new Dimensions(inputs.RenderSize),
            UpscaleSize = new Dimensions(inputs.OutputSize),
            EnableSharpening = (byte)(inputs.Sharpness > 0f ? 1 : 0),
            Sharpness = inputs.Sharpness,
            FrameTimeDeltaMs = inputs.DeltaTime * 1000f,
            PreExposure = 1f,
            Reset = (byte)(inputs.Reset ? 1 : 0),
            CameraNear = inputs.Near,
            // Infinite far plane: FSR only needs it beyond the near plane.
            CameraFar = float.MaxValue,
            CameraFovAngleVertical = inputs.VerticalFov,
            ViewSpaceToMetersFactor = 1f
        };

        var context = _context;
        uint result = ReturnOk;
        commands.RecordNative(
            [
                new NativeTextureAccess(inputs.Color, false), new NativeTextureAccess(inputs.Depth, false),
                new NativeTextureAccess(inputs.Velocity, false), new NativeTextureAccess(inputs.Reactive, false),
                new NativeTextureAccess(inputs.Output, true)
            ],
            commandBuffer =>
            {
                var d = desc;
                var c = context;
                d.CommandList = commandBuffer;
                result = _dispatch(&c, &d.Header);
            });
        if (result != ReturnOk) UnavailableReason = $"FSR 4 failed to run (error {result})";
    }

    private bool CreateContext(Vector2i outputSize)
    {
        var version = new VersionOverride { Header = new Header { Type = OverrideVersion }, VersionId = _versionId };
        var backend = new BackendVkDesc
        {
            Header = new Header { Type = CreateBackendVk, Next = &version.Header },
            DeviceContext = DeviceContext()
        };
        var create = new CreateUpscaleDesc
        {
            Header = new Header { Type = CreateUpscale, Next = &backend.Header },
            Flags = ContextFlags,
            MaxRenderSize = new Dimensions(outputSize),
            MaxUpscaleSize = new Dimensions(outputSize)
        };
        nint context = 0;
        var result = _createContext(&context, &create.Header, 0);
        if (result != ReturnOk)
        {
            UnavailableReason = $"FSR 4 failed to start (error {result})";
            return false;
        }

        _context = context;
        _contextSize = outputSize;
        return true;
    }

    private void DestroyContext()
    {
        if (_context == 0) return;
        // The context's own textures may still be in use by frames in flight.
        _vk!.WaitIdle();
        var context = _context;
        _destroyContext(&context, 0);
        _context = 0;
    }

    private FfxResource Resource(GPUTexture texture, bool write) => new()
    {
        Handle = (nint)_vk!.Image(texture),
        Description = new ResourceDescription
        {
            Type = 2, // FFX_API_RESOURCE_TYPE_TEXTURE2D
            Format = texture.Format switch
            {
                TextureFormat.Rgba16Float => 4,
                TextureFormat.Rg16Float => 18,
                TextureFormat.R16Float => 21,
                TextureFormat.R8Unorm => 25,
                TextureFormat.R32Float => 28,
                _ => throw new NotSupportedException($"FSR 4 isn't given {texture.Format} textures.")
            },
            Width = (uint)texture.Width,
            Height = (uint)texture.Height,
            Depth = 1,
            MipCount = (uint)Math.Max(1, texture.MipLevels),
            Usage = (texture.Usage.HasFlag(TextureUsage.Storage) ? UsageUav : 0) |
                    (texture.Usage.HasFlag(TextureUsage.RenderTarget) ? UsageRenderTarget : 0)
        },
        State = write ? StateUnorderedAccess : StateComputeRead
    };

    public void Dispose()
    {
        DestroyContext();
        if (_library != 0) NativeLibrary.Free(_library);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public ulong Type;
        public Header* Next;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkDeviceContext
    {
        public nint Device, PhysicalDevice, GetDeviceProcAddr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryVersions
    {
        public Header Header;
        public ulong CreateDescType;
        public VkDeviceContext* Device;
        public ulong* OutputCount;
        public ulong* VersionIds;
        public nint* VersionNames;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VersionOverride
    {
        public Header Header;
        public ulong VersionId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BackendVkDesc
    {
        public Header Header;
        public VkDeviceContext DeviceContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dimensions(Vector2i size)
    {
        public uint Width = (uint)size.X, Height = (uint)size.Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CreateUpscaleDesc
    {
        public Header Header;
        public uint Flags;
        public Dimensions MaxRenderSize, MaxUpscaleSize;
        public nint MessageCallback;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceDescription
    {
        public uint Type, Format, Width, Height, Depth, MipCount, Flags, Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FfxResource
    {
        public nint Handle;
        public ResourceDescription Description;
        public uint State;
    }

    // C bools are one byte, so they are bytes here.
    [StructLayout(LayoutKind.Sequential)]
    private struct DispatchDesc
    {
        public Header Header;
        public nint CommandList;
        public FfxResource Color, Depth, MotionVectors, Exposure, Reactive, TransparencyAndComposition, Output;
        public Vector2 Jitter, MotionVectorScale;
        public Dimensions RenderSize, UpscaleSize;
        public byte EnableSharpening;
        public float Sharpness, FrameTimeDeltaMs, PreExposure;
        public byte Reset;
        public float CameraNear, CameraFar, CameraFovAngleVertical, ViewSpaceToMetersFactor;
        public uint Flags;
    }

    /// <summary>Checks the mirrored structs against the C layouts on 64-bit targets.</summary>
    internal static void CheckLayouts()
    {
        Check(sizeof(Header) == 16, nameof(Header));
        Check(sizeof(CreateUpscaleDesc) == 48, nameof(CreateUpscaleDesc));
        Check(sizeof(FfxResource) == 48, nameof(FfxResource));
        Check(Marshal.OffsetOf<DispatchDesc>(nameof(DispatchDesc.Jitter)) == 360, "DispatchDesc.Jitter");
        Check(Marshal.OffsetOf<DispatchDesc>(nameof(DispatchDesc.EnableSharpening)) == 392, "DispatchDesc.EnableSharpening");
        Check(Marshal.OffsetOf<DispatchDesc>(nameof(DispatchDesc.Reset)) == 408, "DispatchDesc.Reset");
        Check(sizeof(DispatchDesc) == 432, nameof(DispatchDesc));
        Check(sizeof(QueryVersions) == 56, nameof(QueryVersions));

        static void Check(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException($"FSR 4 interop layout mismatch: {what}");
        }
    }
}
