using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using OpenTK.Graphics.OpenGL;
using OpenTK.Mathematics;
using Serilog;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using GLBufferUsage = OpenTK.Graphics.OpenGL.BufferUsage;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Backends.OpenGL;

internal sealed class GLCommandList(GLGraphicsDevice device, ILogger logger) : ICommandList
{
    private readonly ConditionalWeakTable<Pipeline, VertexArrayCache> _arrays = new();
    private readonly Dictionary<int, GLResource> _uniforms = [];
    private readonly Dictionary<int, GLResource> _boundUniforms = [];
    private readonly GLResource?[] _samplers = new GLResource[3];
    private readonly Dictionary<int, int> _boundSamplers = [];
    private readonly List<string> _labels = [];
    private GLResource?[] _vertices = [];
    private int[] _vertexOffsets = [];
    private GLResource? _indices;
    private GLResource? _program;
    private Pipeline? _pipeline;
    private VertexArrayCache? _vertexArrays;
    private Matrix4 _view;
    private bool _hasView;
    private bool _viewBound;
    private bool _frame;
    private bool _pass;
    private int _boundProgram;
    private int _boundUniformBuffer;
    private int _boundArray;
    private GLResource? _indexUploadArray;
    private int _activeTexture = -1;
    private BlendMode? _blend;
    private Box2i? _scissor;
    private GPUTexture? _target;
    // Passes suspended by a pass begun inside them, innermost on top.
    private readonly Stack<(GPUTexture? Target, Box2i? Scissor)> _suspended = [];
    private int _framebuffer;
    private GLResource? _frameTexture;
    private GLResource? _frameFbo;
    private int _frameWidth;
    private int _frameHeight;
    private bool _loggedShaderGenerated;

    public Vector2i TargetSize { get; private set; }

    /// <summary>The framebuffer and size of the last pass, which ReadPixels reads.</summary>
    internal int ReadFramebuffer { get; private set; }
    internal Vector2i ReadSize { get; private set; }

    public void BeginFrame()
    {
        if (_frame) throw new InvalidOperationException("A frame is already open.");
        _frame = true;
        InvalidateBindings();
    }

    public void EndFrame()
    {
        ValidateReadback();
        if (device is { Width: > 0, Height: > 0 } && _frameFbo is not null)
        {
            GL.Disable(EnableCap.ScissorTest);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _frameFbo.Handle);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, 0);
            GL.BlitFramebuffer(0, 0, device.Width, device.Height,
                0, device.Height, device.Width, 0,
                ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        }
        _frame = false;
        InvalidateBindings();
    }

    public void BeginPass(in PassDescription pass)
    {
        if (!_pass) ValidateReadback();
        if (pass.ColorCount > 0 || pass.Depth.HasValue)
            throw new NotSupportedException("MRT and depth attachments require the 3D tier (Vulkan).");
        if (pass.Target is { } target && !target.Usage.HasFlag(TextureUsage.RenderTarget))
            throw new ArgumentException("The pass target needs TextureUsage.RenderTarget.", nameof(pass));
        if (_pass)
        {
            _suspended.Push((_target, _scissor));
            SetScissor(null);
        }

        _target = pass.Target;
        BindTarget();
        _pass = true;
        ForgetPipeline();
        if (pass.ClearColor is not { } color) return;
        GL.ClearColor(color.X, color.Y, color.Z, color.W);
        GL.Clear(ClearBufferMask.ColorBufferBit);
    }

    private void BindTarget()
    {
        if (_target is { } target)
        {
            ActivateTexture(0);
            lock (target.Backing) _framebuffer = GetTexture(target).GetFramebuffer(target);
            TargetSize = new Vector2i(target.Width, target.Height);
        }
        else
        {
            EnsureFrameTarget();
            _framebuffer = _frameFbo!.Handle;
            TargetSize = new Vector2i(_frameWidth, _frameHeight);
        }

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _framebuffer);
        GL.Viewport(0, 0, TargetSize.X, TargetSize.Y);
    }

    private void EnsureFrameTarget()
    {
        var width = Math.Max(1, device.Width);
        var height = Math.Max(1, device.Height);
        if (_frameFbo is not null && _frameWidth == width && _frameHeight == height) return;

        if (_frameFbo is not null) device.Destroy(_frameFbo);
        if (_frameTexture is not null) device.Destroy(_frameTexture);

        ActivateTexture(0);
        _frameTexture = device.Track(new GLResource(device, GL.GenTexture(), GL.DeleteTexture));
        GL.BindTexture(TextureTarget.Texture2D, _frameTexture.Handle);
        GL.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, width, height,
            0, PixelFormat.Rgba, PixelType.UnsignedByte, nint.Zero);
        GL.TexParameteri(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameteri(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);

        _frameFbo = device.Track(new GLResource(device, GL.GenFramebuffer(), GL.DeleteFramebuffer));
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _frameFbo.Handle);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, _frameTexture.Handle, 0);
        var status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferStatus.FramebufferComplete)
            throw new InvalidOperationException($"The offscreen frame framebuffer is incomplete: {status}.");

        _frameWidth = width;
        _frameHeight = height;
    }

    private void ForgetPipeline()
    {
        _pipeline = null;
        _program = null;
        _indices = null;
        _vertexArrays = null;
    }

    public void EndPass()
    {
        RequirePass();
        SetScissor(null);
        if (_suspended.TryPop(out var outer))
        {
            _target = outer.Target;
            BindTarget();
            ForgetPipeline();
            SetScissor(outer.Scissor);
            return;
        }

        _pass = false;
        ReadFramebuffer = _framebuffer;
        ReadSize = TargetSize;
    }

    public void SetPipeline(Pipeline pipeline)
    {
        RequirePass();
        var shader = pipeline.Shader;
        lock (shader.Backing)
        {
            var program = shader.Backing.Get<GLShader>(device);
            if (program is null || program.Version != shader.Version)
            {
                try
                {
                    var replacement = Link(shader);
                    if (program is not null) device.Destroy(program);
                    program = shader.Backing.Set(device, replacement);
                }
                catch (InvalidOperationException exception) when (program is not null)
                {
                    logger.Error(exception, "Shader reload failed. Keeping the previous program");
                    program.Version = shader.Version;
                }
            }

            _program = program;
        }

        if (_pipeline != pipeline)
        {
            _pipeline = pipeline;
            if (pipeline.Fetch == VertexFetch.ShaderGenerated && !_loggedShaderGenerated)
            {
                _loggedShaderGenerated = true;
                logger.Information("OpenGL backend does not support VertexFetch.ShaderGenerated; using PreferFixedFunction");
            }
            _vertexArrays = _arrays.GetValue(pipeline, static _ => new VertexArrayCache());
            if (_vertices.Length < pipeline.VertexBuffers.Length)
            {
                Array.Resize(ref _vertices, pipeline.VertexBuffers.Length);
                Array.Resize(ref _vertexOffsets, pipeline.VertexBuffers.Length);
            }
            Array.Clear(_vertices);
            Array.Clear(_vertexOffsets);
            _indices = null;
        }

        ApplyPipeline();
    }

    private GLShader Link(Shader shader)
    {
        var handle = GLProgram.Link(shader.Bundle, device.IsWebGL);
        GL.UseProgram(handle);
        _boundProgram = handle;

        foreach (var entry in shader.Reflection.Bindings)
        {
            switch (entry.Type)
            {
                case ShaderBindingType.UniformBuffer:
                {
                    var index = GL.GetUniformBlockIndex(handle, entry.GlslName);
                    if (index != uint.MaxValue)
                    {
                        GL.UniformBlockBinding(handle, index, (uint)entry.Binding);
                        continue;
                    }

                    break;
                }
                case ShaderBindingType.Texture:
                {
                    var index = GL.GetUniformLocation(handle, entry.GlslName);
                    if (index != -1)
                    {
                        GL.Uniform1i(index, entry.Binding);
                        continue;
                    }

                    break;
                }
            }

            logger.Debug("Shader {Shader} has no active binding named {Name}",
                shader.Location, entry.GlslName);
        }

        return device.Track(new GLShader(device, handle, shader.Version));
    }

    private void ApplyPipeline()
    {
        var handle = _program!.Handle;
        if (_boundProgram != handle)
        {
            GL.UseProgram(handle);
            _boundProgram = handle;
        }

        if (_blend == _pipeline!.Blend) return;
        _blend = _pipeline.Blend;
        switch (_blend)
        {
            case BlendMode.Alpha:
                GL.Enable(EnableCap.Blend);
                GL.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha,
                    BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                break;
            case BlendMode.Premultiplied:
                GL.Enable(EnableCap.Blend);
                GL.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha,
                    BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                break;
            case BlendMode.Additive:
                GL.Enable(EnableCap.Blend);
                GL.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.One,
                    BlendingFactor.One, BlendingFactor.One);
                break;
            default:
                GL.Disable(EnableCap.Blend);
                break;
        }
    }

    public void SetView(in Matrix4 viewProjection)
    {
        RequirePass();
        if (!_hasView || _view != viewProjection)
        {
            _view = viewProjection;
            _hasView = true;
            UploadUniforms(0, MemoryMarshal.AsBytes(new ReadOnlySpan<Matrix4>(in _view)));
            _viewBound = true;
        }
        else
        {
            BindView();
        }
    }

    private void BindView()
    {
        if (!_hasView || _viewBound) return;
        BindUniformBuffer(0, _uniforms[0]);
        _viewBound = true;
    }

    public void PushUniforms(int binding, ReadOnlySpan<byte> data)
    {
        RequirePass();
        ArgumentOutOfRangeException.ThrowIfLessThan(binding, 1);
        ValidateBinding(binding, ShaderBindingType.UniformBuffer);
        UploadUniforms(binding, data);
    }

    public void PushConstants(ReadOnlySpan<byte> data) =>
        throw new NotSupportedException("PushConstants requires the 3D tier (Vulkan).");

    private void UploadUniforms(int binding, ReadOnlySpan<byte> data)
    {
        if (!_uniforms.TryGetValue(binding, out var buffer))
            _uniforms.Add(binding, buffer = NewBuffer());

        if (_boundUniformBuffer != buffer.Handle)
        {
            GL.BindBuffer(BufferTarget.UniformBuffer, buffer.Handle);
            _boundUniformBuffer = buffer.Handle;
        }

        GL.BufferData(BufferTarget.UniformBuffer, data.Length, data, GLBufferUsage.StreamDraw);
        BindUniformBuffer(binding, buffer);
    }

    private void BindUniformBuffer(int binding, GLResource buffer)
    {
        // Base bindings cover the entire store even when BufferData replaces it.
        if (_boundUniforms.TryGetValue(binding, out var previous) && previous == buffer) return;
        GL.BindBufferBase(BufferTarget.UniformBuffer, (uint)binding, buffer.Handle);
        _boundUniforms[binding] = buffer;
        _boundUniformBuffer = buffer.Handle;
    }

    public void SetUniformBuffer(int binding, GpuBuffer buffer)
    {
        RequirePass();
        ArgumentOutOfRangeException.ThrowIfLessThan(binding, 2);
        ValidateBinding(binding, ShaderBindingType.UniformBuffer);
        BindUniformBuffer(binding, UseBuffer(buffer, BufferUsage.Uniform));
    }

    public void SetTexture(int binding, GPUTexture texture, Sampler sampler)
    {
        RequirePass();
        ArgumentOutOfRangeException.ThrowIfLessThan(binding, 2);
        ValidateBinding(binding, ShaderBindingType.Texture);
        ActivateTexture(binding);
        lock (texture.Backing)
        {
            GetTexture(texture).Prepare(texture);
            if (device.Hazards is { } hazards) texture.Backing.MarkRead(hazards, _pipeline, CurrentLabel);
        }

        var native = _samplers[(int)sampler] ??= CreateSampler(sampler);
        if (_boundSamplers.TryGetValue(binding, out var bound) && bound == native.Handle) return;
        GL.BindSampler((uint)binding, native.Handle);
        _boundSamplers[binding] = native.Handle;
    }

    private GLResource CreateSampler(Sampler sampler)
    {
        var native = device.Track(new GLResource(device, GL.GenSampler(), GL.DeleteSampler));
        var min = sampler switch
        {
            Sampler.LinearClamp => TextureMinFilter.Linear,
            Sampler.LinearMipmapClamp => TextureMinFilter.LinearMipmapLinear,
            Sampler.NearestClamp => TextureMinFilter.Nearest,
            _ => throw new ArgumentOutOfRangeException(nameof(sampler))
        };
        GL.SamplerParameteri(native.Handle, SamplerParameterI.TextureMinFilter, (int)min);
        GL.SamplerParameteri(native.Handle, SamplerParameterI.TextureMagFilter,
            (int)(sampler == Sampler.NearestClamp ? TextureMagFilter.Nearest : TextureMagFilter.Linear));
        GL.SamplerParameteri(native.Handle, SamplerParameterI.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.SamplerParameteri(native.Handle, SamplerParameterI.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        return native;
    }

    private void ActivateTexture(int binding)
    {
        if (_activeTexture == binding) return;
        GL.ActiveTexture((TextureUnit)((int)TextureUnit.Texture0 + binding));
        _activeTexture = binding;
    }

    private GLTexture GetTexture(GPUTexture texture) =>
        texture.Backing.Get<GLTexture>(device) ?? texture.Backing.Set(device, device.Track(new GLTexture(device)));

    public void SetVertexBuffer(int slot, GpuBuffer buffer, int byteOffset = 0)
    {
        RequirePass();
        if (_pipeline is null) throw new InvalidOperationException("Select a pipeline before binding vertices.");
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, _pipeline.VertexBuffers.Length);
        ArgumentOutOfRangeException.ThrowIfNegative(byteOffset);
        _vertices[slot] = UseBuffer(buffer, BufferUsage.Vertex);
        _vertexOffsets[slot] = byteOffset;
    }

    public void SetIndexBuffer(GpuBuffer<int> buffer)
    {
        RequirePass();
        _indices = UseBuffer(buffer, BufferUsage.Index);
    }

    public void SetIndexBuffer(GpuBuffer<ushort> buffer) =>
        throw new NotSupportedException("16-bit index buffers require the 3D tier (Vulkan).");

    public void SetIndexBuffer(GpuBuffer buffer, bool index16 = false)
    {
        if (index16) throw new NotSupportedException("16-bit index buffers require the 3D tier (Vulkan).");
        RequirePass();
        _indices = UseBuffer(buffer, BufferUsage.Index);
    }

    private GLResource NewBuffer() => device.Track(new GLResource(device, GL.GenBuffer(), GL.DeleteBuffer));

    private GLResource UseBuffer(GpuBuffer buffer, BufferUsage usage)
    {
        if (!buffer.Usage.HasFlag(usage)) throw new ArgumentException($"Expected a {usage} buffer.", nameof(buffer));
        lock (buffer.Backing)
        {
            var native = buffer.Backing.Get<GLResource>(device);
            if (native is null)
            {
                native = buffer.Backing.Set(device, NewBuffer());
                if (device.IsWebGL && usage == BufferUsage.Index)
                {
                    // WebGL assigns a buffer's index type on its first bind.
                    _indexUploadArray ??= device.Track(new GLResource(device, GL.GenVertexArray(), GL.DeleteVertexArray));
                    GL.BindVertexArray(_indexUploadArray.Handle);
                    GL.BindBuffer(BufferTarget.ElementArrayBuffer, native.Handle);
                    GL.BindBuffer(BufferTarget.ElementArrayBuffer, 0);
                    GL.BindVertexArray(Math.Max(_boundArray, 0));
                }
            }
            if (device.Hazards is { } hazards) buffer.Backing.MarkRead(hazards, _pipeline, CurrentLabel);
            if (buffer.StreamLayout is { Arrangement: not VertexArrangement.AoS } layout)
            {
                UploadRepacked(native.Handle, buffer, layout, GlUsage(buffer.Placement));
            }
            else
            {
                var sink = new GLUploadSink(native.Handle, GlUsage(buffer.Placement));
                buffer.CollectUploads(ref sink);
            }
            buffer.Uploaded();
            return native;
        }
    }

    private static GLBufferUsage GlUsage(MemoryPlacement placement) => placement switch
    {
        MemoryPlacement.Device => GLBufferUsage.StaticDraw,
        MemoryPlacement.HostCached => GLBufferUsage.StreamRead,
        _ => GLBufferUsage.StreamDraw
    };

    // ponytail: GL repacks non-AoS streams to AoS; bind SoA columns directly if GL profiling shows the repack
    private static void UploadRepacked(int handle, GpuBuffer buffer, VertexBufferLayout layout, GLBufferUsage usage)
    {
        buffer.CollectDirtyElementRange(out var fullReplace, out var fromElement, out var toElement);
        if (!fullReplace && fromElement >= toElement) return;

        var stride = layout.GetStride();
        var count = toElement - fromElement;
        var byteCount = count * stride;
        var src = buffer.RawBytes;
        var capacity = buffer.ElementCapacity;
        var elements = layout.GetElements();

        var scratch = ArrayPool<byte>.Shared.Rent(Math.Max(1, byteCount));
        try
        {
            var dst = scratch.AsSpan(0, byteCount);
            for (var i = 0; i < count; i++)
            {
                var elemIdx = fromElement + i;
                var dstBase = i * stride;
                for (var attr = 0; attr < elements.Count; attr++)
                {
                    var attrSize = layout.AttributeSize(attr);
                    var srcOff = layout.AddressOf(attr, elemIdx, capacity);
                    src.Slice(srcOff, attrSize).CopyTo(dst.Slice(dstBase + elements[attr].Offset, attrSize));
                }
            }

            GL.BindBuffer(BufferTarget.CopyWriteBuffer, handle);
            if (fullReplace)
                GL.BufferData(BufferTarget.CopyWriteBuffer, byteCount, dst, usage);
            else
                GL.BufferSubData(BufferTarget.CopyWriteBuffer, fromElement * stride, byteCount, dst);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private struct GLUploadSink(int handle, GLBufferUsage usage) : IUploadSink
    {
        private bool _bound;

        private void EnsureBound()
        {
            if (_bound) return;
            GL.BindBuffer(BufferTarget.CopyWriteBuffer, handle);
            _bound = true;
        }

        public void Replace(ReadOnlySpan<byte> data, int byteCapacity)
        {
            EnsureBound();
            GL.BufferData(BufferTarget.CopyWriteBuffer, byteCapacity, data, usage);
        }

        public void Update(int byteOffset, ReadOnlySpan<byte> data)
        {
            EnsureBound();
            GL.BufferSubData(BufferTarget.CopyWriteBuffer, byteOffset, data.Length, data);
        }
    }

    public void SetScissor(Box2i? physicalPixels)
    {
        RequirePass();
        if (_scissor == physicalPixels) return;
        var wasEnabled = _scissor.HasValue;
        _scissor = physicalPixels;
        ApplyScissor(wasEnabled);
    }

    private void ApplyScissor(bool wasEnabled)
    {
        if (_scissor is not { } box)
        {
            GL.Disable(EnableCap.ScissorTest);
            return;
        }

        if (!wasEnabled) GL.Enable(EnableCap.ScissorTest);
        GL.Scissor(box.Min.X, box.Min.Y, box.Size.X, box.Size.Y);
    }

    public void SetViewport(Box2 physicalPixels, float minDepth = 0f, float maxDepth = 1f) =>
        throw new NotSupportedException("SetViewport requires the 3D tier (Vulkan).");

    public void SetDepthBias(float constant, float slope, float clamp = 0f) =>
        throw new NotSupportedException("SetDepthBias requires the 3D tier (Vulkan).");

    public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0) =>
        throw new NotSupportedException("Non-indexed Draw requires the 3D tier (Vulkan).");

    public void DrawIndexedIndirect(GpuBuffer arguments, int byteOffset, int drawCount, int stride = 20) =>
        throw new NotSupportedException("Indirect draws require the 3D tier (Vulkan).");

    public void DrawIndexedIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset, int maxDrawCount, int stride = 20) =>
        throw new NotSupportedException("Indirect count draws require the 3D tier (Vulkan).");

    public void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1) =>
        throw new NotSupportedException("Mesh task draws require the 3D tier (Vulkan).");

    public void DrawMeshTasksIndirect(GpuBuffer arguments, int byteOffset, int drawCount = 1, int stride = 12) =>
        throw new NotSupportedException("Mesh task indirect draws require the 3D tier (Vulkan).");

    public void DrawMeshTasksIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset, int maxDrawCount, int stride = 12) =>
        throw new NotSupportedException("Mesh task indirect draws require the 3D tier (Vulkan).");

    public void SetComputePipeline(ComputePipeline pipeline) =>
        throw new NotSupportedException("Compute pipelines require the 3D tier (Vulkan).");

    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1) =>
        throw new NotSupportedException("Compute dispatch requires the 3D tier (Vulkan).");

    public void DispatchIndirect(GpuBuffer arguments, int byteOffset) =>
        throw new NotSupportedException("Compute dispatch requires the 3D tier (Vulkan).");

    public void SetStorageBuffer(int binding, GpuBuffer buffer, bool writable) =>
        throw new NotSupportedException("Storage buffers require the 3D tier (Vulkan).");

    public void SetStorageTexture(int binding, GPUTexture texture, int mip = 0) =>
        throw new NotSupportedException("Storage textures require the 3D tier (Vulkan).");

    public void BuildBlas(GpuAccelerationStructure blas, ReadOnlySpan<BlasTriangleGeometry> geometries,
        AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace, bool update = false) =>
        throw new NotSupportedException("Acceleration structures require the Vulkan ray tracing tier.");

    public void RequestBlasCompaction(GpuAccelerationStructure blas) =>
        throw new NotSupportedException("Acceleration structures require the Vulkan ray tracing tier.");

    public void CompactPendingBlases() { }

    public void BuildTlas(GpuAccelerationStructure tlas, GpuBuffer instanceBuffer, int instanceCount,
        AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace, bool update = false) =>
        throw new NotSupportedException("Acceleration structures require the Vulkan ray tracing tier.");

    public void SetAccelerationStructure(int binding, GpuAccelerationStructure tlas) =>
        throw new NotSupportedException("Acceleration structures require the Vulkan ray tracing tier.");

    public void EmitAccelerationStructureBarrier() { }

    public void CopyBuffer(GpuBuffer source, int sourceOffset, GpuBuffer destination, int destinationOffset, int byteCount) =>
        throw new NotSupportedException("CopyBuffer requires the 3D tier (Vulkan).");

    public void CopyToReadback(GpuBuffer source, int sourceOffset, ReadbackBuffer destination, int byteCount) =>
        throw new NotSupportedException("CopyToReadback requires the 3D tier (Vulkan).");

    public void FillBuffer(GpuBuffer buffer, int byteOffset, int byteCount, uint value) =>
        throw new NotSupportedException("FillBuffer requires the 3D tier (Vulkan).");

    public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int vertexOffset = 0, int firstInstance = 0)
    {
        if (vertexOffset != 0 || firstInstance != 0)
            throw new NotSupportedException("vertexOffset and firstInstance require the 3D tier (Vulkan).");
        ArgumentOutOfRangeException.ThrowIfNegative(indexCount);
        ArgumentOutOfRangeException.ThrowIfNegative(instanceCount);
        ArgumentOutOfRangeException.ThrowIfNegative(firstIndex);
        RequirePass();
        if (indexCount == 0 || instanceCount == 0) return;
        if (_pipeline is not { } pipeline || _indices is not { } indices)
            throw new InvalidOperationException("Select a pipeline and index buffer before drawing.");
        var vertices = _vertices.AsSpan(0, pipeline.VertexBuffers.Length);
        var offsets = _vertexOffsets.AsSpan(0, pipeline.VertexBuffers.Length);
        var hash = indices.Handle;
        for (var i = 0; i < vertices.Length; i++)
        {
            var vertex = vertices[i];
            if (vertex is null) throw new InvalidOperationException("Bind all pipeline vertex buffers before drawing.");
            hash = unchecked((hash * 31 + vertex.Handle) * 31 + offsets[i]);
        }

        ApplyPipeline();
        BindView();
        var array = _vertexArrays!.Get(hash, indices, vertices, offsets);
        if (array is null)
        {
            array = device.Track(new GLVertexArray(device, _program!, indices, vertices, offsets,
                pipeline.VertexBuffers, _vertexArrays, hash));
            _boundArray = array.Handle;
        }
        else if (_boundArray != array.Handle)
        {
            GL.BindVertexArray(array.Handle);
            _boundArray = array.Handle;
        }

        var topology = pipeline.Topology switch
        {
            PrimitiveTopology.Triangles => PrimitiveType.Triangles,
            _ => throw new NotSupportedException($"The {pipeline.Topology} topology isn't supported.")
        };
        var offset = (nint)((long)firstIndex * sizeof(int));
        if (instanceCount == 1 && !pipeline.HasInstanceAttributes)
            GL.DrawElements(topology, indexCount, DrawElementsType.UnsignedInt, offset);
        else
            GL.DrawElementsInstanced(topology, indexCount, DrawElementsType.UnsignedInt, offset, instanceCount);
    }

    public void CopyFromTarget(Box2i physicalPixels, GPUTexture destination)
    {
        RequirePass();
        var (min, max, size) = (physicalPixels.Min, physicalPixels.Max, physicalPixels.Size);
        if (min.X < 0 || min.Y < 0 || max.X > TargetSize.X || max.Y > TargetSize.Y)
            throw new ArgumentOutOfRangeException(nameof(physicalPixels), "The region must lie inside the target.");
        if (size.X > destination.Width || size.Y > destination.Height)
            throw new ArgumentException("The region must fit in the destination.", nameof(destination));
        if (ReferenceEquals(destination, _target))
            throw new ArgumentException("A pass cannot copy into its own target.", nameof(destination));

        ActivateTexture(0);
        lock (destination.Backing)
            GetTexture(destination).CopyFromTarget(destination, min.X, min.Y, size.X, size.Y);
    }

    public void CopyToTarget(GPUTexture source)
    {
        RequirePass();
        if (!source.Usage.HasFlag(TextureUsage.RenderTarget))
            throw new ArgumentException("The source needs TextureUsage.RenderTarget.", nameof(source));
        if (ReferenceEquals(source, _target))
            throw new ArgumentException("A pass cannot copy its own target.", nameof(source));

        ActivateTexture(0);
        int framebuffer;
        lock (source.Backing) framebuffer = GetTexture(source).GetFramebuffer(source);
        var width = Math.Min(source.Width, TargetSize.X);
        var height = Math.Min(source.Height, TargetSize.Y);
        // Blits are scissored, and this copy ignores the scissor.
        if (_scissor.HasValue) GL.Disable(EnableCap.ScissorTest);
        // Creating the source framebuffer may have bound it, so bind both ends.
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, framebuffer);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _framebuffer);
        GL.BlitFramebuffer(0, 0, width, height, 0, 0, width, height, ClearBufferMask.ColorBufferBit,
            BlitFramebufferFilter.Nearest);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _framebuffer);
        if (_scissor.HasValue) GL.Enable(EnableCap.ScissorTest);
    }

    public void GenerateMipmaps(GPUTexture texture)
    {
        RequirePass();
        ActivateTexture(0);
        lock (texture.Backing)
        {
            GetTexture(texture).Prepare(texture);
            GL.GenerateMipmap(TextureTarget.Texture2D);
        }
    }

    private string? CurrentLabel => _labels.Count > 0 ? _labels[^1] : null;

    public unsafe void PushLabel(ReadOnlySpan<char> name)
    {
        if (device.Hazards is not null) _labels.Add(name.ToString());
        if (!device.Capabilities.SupportsDebug) return;
        Span<byte> bytes = stackalloc byte[Encoding.UTF8.GetMaxByteCount(name.Length) + 1];
        var length = Encoding.UTF8.GetBytes(name, bytes);
        bytes[length] = 0;
        fixed (byte* pointer = bytes)
            GL.PushDebugGroup(DebugSource.DebugSourceApplication, 0, length, pointer);
    }

    public void PopLabel()
    {
        if (_labels.Count > 0) _labels.RemoveAt(_labels.Count - 1);
        if (device.Capabilities.SupportsDebug) GL.PopDebugGroup();
    }

    private void ValidateBinding(int binding, ShaderBindingType expected)
    {
        if (!SundexDevelopment.Enabled || _pipeline is null) return;
        if (!_pipeline.Shader.Reflection.TryGetBinding(binding, out var info))
            throw new ArgumentException($"Shader '{_pipeline.Shader.Location}' has no binding at slot {binding}.", nameof(binding));
        if (info.Type != expected)
            throw new ArgumentException($"Shader '{_pipeline.Shader.Location}' binding {binding} is {info.Type}, not {expected}.", nameof(binding));
    }

    private void RequirePass()
    {
        if (!_pass) throw new InvalidOperationException("Open a render pass before issuing commands.");
    }

    internal void ValidateReadback()
    {
        if (!_frame || _pass) throw new InvalidOperationException("This operation requires a frame outside a render pass.");
    }

    internal void InvalidateBindings()
    {
        _boundProgram = -1;
        _boundUniformBuffer = -1;
        _boundUniforms.Clear();
        _boundArray = -1;
        _activeTexture = -1;
        _blend = null;
        _viewBound = false;
        _boundSamplers.Clear();
    }

    internal void InvalidateNativeState()
    {
        InvalidateBindings();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _framebuffer);
        GL.Viewport(0, 0, TargetSize.X, TargetSize.Y);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        ApplyScissor(wasEnabled: false);
    }

    private sealed class GLShader(GLGraphicsDevice device, int handle, int version)
        : GLResource(device, handle, GL.DeleteProgram)
    {
        public int Version { get; set; } = version;
    }
}
