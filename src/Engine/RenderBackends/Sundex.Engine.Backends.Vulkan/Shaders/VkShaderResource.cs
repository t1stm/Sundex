using OpenTK.Graphics.Vulkan;
using Serilog;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe partial class VkShaderResource : IDisposable
{
    private readonly VkGraphicsDevice _vk;
    private bool _disposed;

    public int Version { get; }
    public VkShaderModule VertexModule { get; }
    public VkShaderModule PulledVertexModule { get; }
    public VkShaderModule FragmentModule { get; }
    public VkShaderModule ComputeModule { get; }
    public VkShaderModule TaskModule { get; }
    public VkShaderModule MeshModule { get; }
    public string VertexEntry { get; }
    public string PulledVertexEntry { get; }
    public string FragmentEntry { get; }
    public string ComputeEntry { get; }
    public string TaskEntry { get; }
    public string MeshEntry { get; }
    public VkDescriptorSetLayout Set0Layout { get; }
    public VkPipelineLayout PipelineLayout { get; }
    public VkPipelineLayout PulledPipelineLayout { get; }
    public VkPipelineLayout ComputePipelineLayout { get; }
    public ShaderReflection Reflection { get; }
    public bool UsesBindless { get; }

    private VkShaderResource(
        VkGraphicsDevice vk,
        int version,
        VkShaderModule vertexModule,
        VkShaderModule pulledVertexModule,
        VkShaderModule fragmentModule,
        VkShaderModule computeModule,
        VkShaderModule taskModule,
        VkShaderModule meshModule,
        string vertexEntry,
        string pulledVertexEntry,
        string fragmentEntry,
        string computeEntry,
        string taskEntry,
        string meshEntry,
        VkDescriptorSetLayout set0Layout,
        VkPipelineLayout pipelineLayout,
        VkPipelineLayout pulledPipelineLayout,
        VkPipelineLayout computePipelineLayout,
        ShaderReflection reflection,
        bool usesBindless)
    {
        _vk = vk;
        Version = version;
        VertexModule = vertexModule;
        PulledVertexModule = pulledVertexModule;
        FragmentModule = fragmentModule;
        ComputeModule = computeModule;
        TaskModule = taskModule;
        MeshModule = meshModule;
        VertexEntry = vertexEntry;
        PulledVertexEntry = pulledVertexEntry;
        FragmentEntry = fragmentEntry;
        ComputeEntry = computeEntry;
        TaskEntry = taskEntry;
        MeshEntry = meshEntry;
        Set0Layout = set0Layout;
        PipelineLayout = pipelineLayout;
        PulledPipelineLayout = pulledPipelineLayout;
        ComputePipelineLayout = computePipelineLayout;
        Reflection = reflection;
        UsesBindless = usesBindless;
    }

    public static VkShaderResource GetOrCreate(VkGraphicsDevice vk, Shader shader, ILogger logger)
    {
        lock (shader.Backing)
        {
            var existing = shader.Backing.Get<VkShaderResource>(vk);
            if (existing is not null && existing.Version == shader.Version)
                return existing;

            try
            {
                var created = Create(vk, shader);
                if (existing is not null)
                {
                    vk.Pipelines.WaitForWarming();
                    existing.Dispose();
                }
                return shader.Backing.Set(vk, created);
            }
            catch (Exception ex) when (existing is not null)
            {
                logger.Error(ex, "Vulkan shader reload failed for {Shader}. Keeping previous shader.", shader.Location);
                return existing;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var vert = VertexModule;
        var pulledVert = PulledVertexModule;
        var frag = FragmentModule;
        var comp = ComputeModule;
        var task = TaskModule;
        var mesh = MeshModule;
        var set0 = Set0Layout;
        var layout = PipelineLayout;
        var pulledLayout = PulledPipelineLayout;
        var compLayout = ComputePipelineLayout;
        _vk.Retire(() =>
        {
            if (compLayout != VkPipelineLayout.Zero) Vk.DestroyPipelineLayout(_vk.Device, compLayout, null);
            if (pulledLayout != VkPipelineLayout.Zero) Vk.DestroyPipelineLayout(_vk.Device, pulledLayout, null);
            if (layout != VkPipelineLayout.Zero) Vk.DestroyPipelineLayout(_vk.Device, layout, null);
            if (set0 != VkDescriptorSetLayout.Zero) Vk.DestroyDescriptorSetLayout(_vk.Device, set0, null);
            if (mesh != VkShaderModule.Zero) Vk.DestroyShaderModule(_vk.Device, mesh, null);
            if (task != VkShaderModule.Zero) Vk.DestroyShaderModule(_vk.Device, task, null);
            if (comp != VkShaderModule.Zero) Vk.DestroyShaderModule(_vk.Device, comp, null);
            if (frag != VkShaderModule.Zero) Vk.DestroyShaderModule(_vk.Device, frag, null);
            if (pulledVert != VkShaderModule.Zero) Vk.DestroyShaderModule(_vk.Device, pulledVert, null);
            if (vert != VkShaderModule.Zero) Vk.DestroyShaderModule(_vk.Device, vert, null);
        });
    }
}
