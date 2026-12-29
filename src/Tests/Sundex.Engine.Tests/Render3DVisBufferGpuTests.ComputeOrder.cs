using OpenTK.Mathematics;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using static Sundex.Engine.Tests.Render3DVisBufferPrerequisitesGpuTests;

namespace Sundex.Engine.Tests;

/// <summary>
///     The passes that async compute gives to the compute queue, in the order it needs, but all run on the graphics queue: these
///     tests need a device without a compute queue and never overlap anything.
/// </summary>
public partial class Render3DVisBufferGpuTests
{
    private static TestScene SceneWithParticles(IGraphicsDevice device, bool custom)
    {
        var scene = MixedScene(device, Detail.All, withLods: true, particles: true);
        if (custom) scene.Data.CustomGeometry.Add(CustomTriangles());
        return scene;
    }

    private static Action<ReferenceRenderer3D> ComputeOrder(int samples, bool forced, bool contactShadows = false) => WithGi(samples, r =>
    {
        r.ContactShadows = contactShadows;
        r.Atmosphere.Enabled = true;
        r.ShadowTiles = true;
        r.CustomOcclusionCulling = CustomOcclusion.TwoPhase;
        r.ForceComputeOrder = forced;
    });

    [Theory]
    [InlineData(OpaquePipelineMode.VisibilityBuffer, 1, true)]
    [InlineData(OpaquePipelineMode.VisibilityBuffer, 1, false)]
    [InlineData(OpaquePipelineMode.VisibilityBuffer, 4, true)]
    [InlineData(OpaquePipelineMode.ForwardPlus, 4, true)]
    public void OrderOfAsyncCompute_ShowsTheSamePicture(OpaquePipelineMode mode, int samples, bool custom) => RunOnGpu(64, device =>
    {
        Assert.SkipWhen(device.Capabilities.SupportsAsyncCompute, "Would run on the compute queue.");
        var usual = Render(device, d => SceneWithParticles(d, custom), mode, ComputeOrder(samples, false));
        var ordered = Render(device, d => SceneWithParticles(d, custom), mode, ComputeOrder(samples, true));
        Assert.Equal(mode == OpaquePipelineMode.VisibilityBuffer, ordered.Active);
        Assert.Equal(usual.Normals, ordered.Normals);
        Assert.Equal(usual.Velocity, ordered.Velocity);
        Assert.Equal(usual.DominantDepth, ordered.DominantDepth);
        Assert.Equal(usual.Hdr, ordered.Hdr);
    });

    /// <summary>
    ///     Watches what each pass really binds, as schedules only know what it declares. What the shaders reach by address or
    ///     bindless index isn't seen here.
    /// </summary>
    [Theory]
    [InlineData(OpaquePipelineMode.VisibilityBuffer, 1)]
    [InlineData(OpaquePipelineMode.VisibilityBuffer, 4)]
    [InlineData(OpaquePipelineMode.ForwardPlus, 1)]
    [InlineData(OpaquePipelineMode.ForwardPlus, 4)]
    public void PassesThatWouldOverlap_ShareNothingThatEitherWrites(OpaquePipelineMode mode, int samples) => RunOnGpu(64, device =>
    {
        Assert.SkipWhen(device.Capabilities.SupportsAsyncCompute, "Would run on the compute queue.");
        var frames = new List<string>();
        Render(device, d => SceneWithParticles(d, true), mode, ComputeOrder(samples, true, contactShadows: true),
            wrap: commands => new ScheduleProbe((VkCommandList)commands, frames));
        string[] vis = mode == OpaquePipelineMode.VisibilityBuffer ? ["VisClassify", "VisBuildArgs", "VisCompact"] : [];
        string[] screenDepth = samples > 1 ? ["ScreenDepth"] : [];
        string[] emit = mode == OpaquePipelineMode.VisibilityBuffer ? ["VisEmitNormalRoughness"] : [];
        var batch = string.Join(" ", [.. vis, .. screenDepth, "ContactShadows", "XeGTAO", "ClusterDepthBounds", "ClusterLights", .. emit, "ParticleSim"]);
        Log(frames[0]);
        Log(frames[^1]);
        Assert.StartsWith($"{batch} | ShadowCascade0 ShadowCascade1 ShadowCascade2 ShadowCascade3 ShadowTiles SkyLut", frames[0]);
        Assert.All(frames, frame => Assert.StartsWith($"{batch} | ", frame));
        Assert.All(frames, frame => Assert.EndsWith(" VolumetricClouds", frame));
    });

    /// <summary>Records the passes one after another, notes what they bind, and compares passes that a compute queue would run at the same time.</summary>
    private sealed class ScheduleProbe(VkCommandList inner, List<string> frames) : ICommandList, IRenderGraphExecutor
    {
        private readonly List<(string Pass, bool Compute, object Resource, bool Write, bool Sampled)> _uses = [];
        private readonly ICommandList _inner = inner;
        private string _pass = "";
        private bool _compute;

        public void ExecuteGraph(RenderGraph graph)
        {
            var steps = new List<ScheduleStep>();
            GraphSchedule.Build(graph, hasComputeQueue: true, serialize: false, steps);
            var resources = new PassResources(graph);
            var (batch, beside) = (new List<string>(), new List<string>());
            var declared = new HashSet<object>();
            foreach (var step in steps)
            {
                if (step.Kind == ScheduleStepKind.Join)
                {
                    AssertApart(declared);
                    frames.Add($"{string.Join(" ", batch)} | {string.Join(" ", beside)}");
                }
                for (var i = step.First; step.Kind != ScheduleStepKind.Join && i < step.First + step.Count; i++)
                {
                    var pass = graph.Passes[graph.CurrentCompiled.LivePassIndices[i]];
                    (_pass, _compute) = (pass.Name, step.Kind == ScheduleStepKind.Compute);
                    if (_compute) batch.Add(pass.Name);
                    else if (batch.Count > 0 && frames.Count == _framesBefore) beside.Add(pass.Name);
                    for (var a = pass.AccessStart; _compute && a < pass.AccessStart + pass.AccessCount; a++)
                        if (graph.Accesses[a].Kind == GraphResourceKind.Texture) declared.Add(graph.ResolveTexture(graph.Accesses[a].ResourceIndex));
                    if (_compute) inner.FlushPendingForSplit();
                    inner.ForgetComputePipeline();
                    pass.Invoke!(this, resources);
                    if (_compute) inner.FlushPendingForSplit();
                }
            }
        }

        private readonly int _framesBefore = frames.Count;

        private void AssertApart(HashSet<object> declared)
        {
            var from = _uses.FindIndex(use => use.Compute);
            var compute = _uses.Skip(from).Where(use => use.Compute).ToList();
            foreach (var use in _uses.Skip(from).Where(use => !use.Compute))
                foreach (var other in compute.Where(other => other.Resource == use.Resource && (other.Write || use.Write)))
                    Assert.Fail($"{use.Pass} and {other.Pass} share a {use.Resource.GetType().Name}, and one of them writes it.");
            // The batch changes no layouts of what another queue could read, so the graph has to know of its textures.
            foreach (var use in compute.Where(use => use.Sampled && !declared.Contains(use.Resource)))
                Assert.Contains(compute, other => other.Write && other.Resource == use.Resource);
        }

        private void Use(object? resource, bool write = false, bool sampled = false)
        {
            if (resource is not null) _uses.Add((_pass, _compute, resource, write, sampled));
        }

        private void GraphicsOnly() => Assert.False(_compute, $"{_pass} can't run on a compute queue.");

        public void BeginPass(in PassDescription pass)
        {
            GraphicsOnly();
            Use(pass.Target, write: true);
            for (var i = 0; i < pass.ColorCount; i++)
            {
                Use(pass.Colors[i].Texture, write: true);
                Use(pass.Colors[i].Resolve, write: true);
            }
            Use(pass.Depth?.Texture, write: true);
            Use(pass.Depth?.Resolve, write: true);
            Use(pass.ShadingRate);
            _inner.BeginPass(pass);
        }

        public void EndPass() => _inner.EndPass();
        public Vector2i TargetSize => _inner.TargetSize;
        public void SetPipeline(Pipeline pipeline) => _inner.SetPipeline(pipeline);
        public void SetView(in Matrix4 viewProjection) => _inner.SetView(viewProjection);
        public void PushUniforms(int binding, ReadOnlySpan<byte> data) => _inner.PushUniforms(binding, data);
        public void PushConstants(ReadOnlySpan<byte> data) => _inner.PushConstants(data);
        public void SetUniformBuffer(int binding, GpuBuffer buffer) { Use(buffer); _inner.SetUniformBuffer(binding, buffer); }
        public void SetTexture(int binding, GPUTexture texture, Sampler sampler) { Use(texture, sampled: true); _inner.SetTexture(binding, texture, sampler); }
        public void SetVertexBuffer(int slot, GpuBuffer buffer, int byteOffset = 0) { Use(buffer); _inner.SetVertexBuffer(slot, buffer, byteOffset); }
        public void SetIndexBuffer(GpuBuffer<int> buffer) { Use(buffer); _inner.SetIndexBuffer(buffer); }
        public void SetIndexBuffer(GpuBuffer<ushort> buffer) { Use(buffer); _inner.SetIndexBuffer(buffer); }
        public void SetIndexBuffer(GpuBuffer buffer, bool index16 = false) { Use(buffer); _inner.SetIndexBuffer(buffer, index16); }
        public void SetScissor(Box2i? physicalPixels) => _inner.SetScissor(physicalPixels);
        public void SetViewport(Box2 physicalPixels, float minDepth = 0f, float maxDepth = 1f) => _inner.SetViewport(physicalPixels, minDepth, maxDepth);
        public void SetDepthBias(float constant, float slope, float clamp = 0f) => _inner.SetDepthBias(constant, slope, clamp);
        public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0) => _inner.Draw(vertexCount, instanceCount, firstVertex, firstInstance);
        public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int vertexOffset = 0, int firstInstance = 0) =>
            _inner.DrawIndexed(indexCount, instanceCount, firstIndex, vertexOffset, firstInstance);
        public void DrawIndexedIndirect(GpuBuffer arguments, int byteOffset, int drawCount, int stride = 20) { Use(arguments); _inner.DrawIndexedIndirect(arguments, byteOffset, drawCount, stride); }
        public void DrawIndexedIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset, int maxDrawCount, int stride = 20)
        {
            Use(arguments);
            Use(count);
            _inner.DrawIndexedIndirectCount(arguments, byteOffset, count, countOffset, maxDrawCount, stride);
        }
        public void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1) => _inner.DrawMeshTasks(groupsX, groupsY, groupsZ);
        public void DrawMeshTasksIndirect(GpuBuffer arguments, int byteOffset, int drawCount = 1, int stride = 12) { Use(arguments); _inner.DrawMeshTasksIndirect(arguments, byteOffset, drawCount, stride); }
        public void DrawMeshTasksIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset, int maxDrawCount, int stride = 12)
        {
            Use(arguments);
            Use(count);
            _inner.DrawMeshTasksIndirectCount(arguments, byteOffset, count, countOffset, maxDrawCount, stride);
        }
        public void SetComputePipeline(ComputePipeline pipeline)
        {
            // A sliced pipeline submits between its slices.
            if (pipeline.Sliced) GraphicsOnly();
            _inner.SetComputePipeline(pipeline);
        }
        public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1) => _inner.Dispatch(groupsX, groupsY, groupsZ);
        public void DispatchIndirect(GpuBuffer arguments, int byteOffset) { Use(arguments); _inner.DispatchIndirect(arguments, byteOffset); }
        public void SetStorageBuffer(int binding, GpuBuffer buffer, bool writable) { Use(buffer, writable); _inner.SetStorageBuffer(binding, buffer, writable); }
        public void SetStorageTexture(int binding, GPUTexture texture, int mip = 0) { Use(texture, write: true); _inner.SetStorageTexture(binding, texture, mip); }
        public void BuildBlas(GpuAccelerationStructure blas, ReadOnlySpan<BlasTriangleGeometry> geometries,
            AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace, bool update = false) { GraphicsOnly(); _inner.BuildBlas(blas, geometries, flags, update); }
        public void RequestBlasCompaction(GpuAccelerationStructure blas) { GraphicsOnly(); _inner.RequestBlasCompaction(blas); }
        public void CompactPendingBlases() { GraphicsOnly(); _inner.CompactPendingBlases(); }
        public void BuildTlas(GpuAccelerationStructure tlas, GpuBuffer instanceBuffer, int instanceCount,
            AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace, bool update = false) { GraphicsOnly(); _inner.BuildTlas(tlas, instanceBuffer, instanceCount, flags, update); }
        public void SetAccelerationStructure(int binding, GpuAccelerationStructure tlas) { GraphicsOnly(); _inner.SetAccelerationStructure(binding, tlas); }
        public void EmitAccelerationStructureBarrier() { GraphicsOnly(); _inner.EmitAccelerationStructureBarrier(); }
        public void CopyBuffer(GpuBuffer source, int sourceOffset, GpuBuffer destination, int destinationOffset, int byteCount)
        {
            Use(source);
            Use(destination, write: true);
            _inner.CopyBuffer(source, sourceOffset, destination, destinationOffset, byteCount);
        }
        public void CopyToReadback(GpuBuffer source, int sourceOffset, ReadbackBuffer destination, int byteCount) { Use(source); _inner.CopyToReadback(source, sourceOffset, destination, byteCount); }
        public void FillBuffer(GpuBuffer buffer, int byteOffset, int byteCount, uint value) { Use(buffer, write: true); _inner.FillBuffer(buffer, byteOffset, byteCount, value); }
        public void ClearTexture(GPUTexture texture, Vector4 color) { Use(texture, write: true); _inner.ClearTexture(texture, color); }
        public void CopyFromTarget(Box2i physicalPixels, GPUTexture destination) { GraphicsOnly(); Use(destination, write: true); _inner.CopyFromTarget(physicalPixels, destination); }
        public void CopyToTarget(GPUTexture source) { GraphicsOnly(); Use(source, write: true); _inner.CopyToTarget(source); }
        public void GenerateMipmaps(GPUTexture texture) { GraphicsOnly(); Use(texture, write: true); _inner.GenerateMipmaps(texture); }
        public void PushLabel(ReadOnlySpan<char> name) => _inner.PushLabel(name);
        public void PopLabel() => _inner.PopLabel();
    }
}
