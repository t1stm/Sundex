using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    /// <summary>
    ///     Screen-space contact shadows for the sun (Bend Studio's technique, Apache-2.0): after the depth prepass, each
    ///     pixel marches the depth buffer towards the sun, and the opaque lit shaders multiply the sun's shadow by the
    ///     result. They catch the small shadows that the cascades are too coarse for.
    /// </summary>
    public bool ContactShadows { get; set; }

    /// <summary>How thick each depth-buffer pixel is taken to be, as a fraction of its view distance.</summary>
    public float ContactShadowThickness { get; set; } = 0.005f;

    /// <summary>The contrast boost on the transition into contact shadow; 1 or more.</summary>
    public float ContactShadowContrast { get; set; } = 4f;

    [StructLayout(LayoutKind.Sequential)]
    private struct ContactShadowPush
    {
        public Vector4 LightCoordinate;
        public Vector2i WaveOffset;
        public Vector2i DepthSize;
        public float SurfaceThickness, BilinearThreshold, ShadowContrast, Pad;
    }

    private GPUTexture? _contactShadows;
    private ComputePipeline? _contactShadowsPipeline;
    private TextureHandle _hContactShadows;
    private bool _contactShadowsActive;
    private readonly ContactShadows3D.Dispatch[] _contactDispatches = new ContactShadows3D.Dispatch[ContactShadows3D.MaxDispatches];
    private int _contactDispatchCount;
    private Vector4 _contactLightCoordinate;

    // Plans this frame's contact shadows for a render target of width by height.
    private void PrepareContactShadows(int width, int height, Vector3 sunDirection, bool sunOff)
    {
        if (!ContactShadows)
        {
            _contactShadowsActive = false;
            _contactShadows?.Dispose();
            _contactShadows = null;
            return;
        }
        _contactShadowsActive = !sunOff;
        if (!_contactShadowsActive) return;
        if (_contactShadows is null || _contactShadows.Width != width || _contactShadows.Height != height)
        {
            _contactShadows?.Dispose();
            _contactShadows = new GPUTexture
            {
                Width = width,
                Height = height,
                Format = TextureFormat.R32Float,
                Usage = TextureUsage.Storage | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            _device.RegisterBindless(_contactShadows);
        }
        if (_contactShadows.BindlessIndex < 0)
        {
            _contactShadowsActive = false;
            return;
        }
        // The light at infinity, towards the sun, through the same jittered view-projection as the depth.
        var towardsSun = -sunDirection.Normalized();
        _contactDispatchCount = ContactShadows3D.BuildDispatchList(new Vector4(towardsSun, 0f) * _viewProj, width, height,
            _contactDispatches, out _contactLightCoordinate);
    }

    private void DrawContactShadows(ICommandList cmd, GPUTexture depth)
    {
        cmd.SetComputePipeline(_contactShadowsPipeline ??= new ComputePipeline(_shaders.ContactShadows));
        cmd.SetTexture(2, depth, Sampler.NearestClamp);
        cmd.SetStorageTexture(3, _contactShadows!);
        for (var i = 0; i < _contactDispatchCount; i++)
        {
            ref readonly var d = ref _contactDispatches[i];
            cmd.PushConstants(new ContactShadowPush
            {
                LightCoordinate = _contactLightCoordinate,
                WaveOffset = d.WaveOffset,
                DepthSize = new Vector2i(depth.Width, depth.Height),
                SurfaceThickness = ContactShadowThickness,
                BilinearThreshold = 0.02f,
                ShadowContrast = MathF.Max(1f, ContactShadowContrast)
            });
            cmd.Dispatch(d.WaveCountX, d.WaveCountY, d.WaveCountZ);
        }
    }
}
