using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Backends.Vulkan;

internal static unsafe class VertexPulling
{
    public static bool ShouldPull(VkGraphicsDevice vk, Pipeline pipeline, VkShaderResource shader)
    {
        if (shader.MeshModule != VkShaderModule.Zero) return false;
        if (pipeline.Fetch == VertexFetch.ShaderGenerated)
        {
            ValidatePullable(vk, pipeline, shader);
            return true;
        }

        var totalBindings = 0;
        foreach (var layout in pipeline.VertexBuffers)
        {
            if (layout.Arrangement == VertexArrangement.AoSoA ||
                (layout.Divisor > 1 && !vk.SupportsDivisor))
            {
                ValidatePullable(vk, pipeline, shader);
                return true;
            }

            var elements = layout.GetElements();
            totalBindings += layout.Arrangement == VertexArrangement.AoS ? 1 : elements.Count;
            if (totalBindings > vk.MaxVertexInputBindings)
            {
                ValidatePullable(vk, pipeline, shader);
                return true;
            }

            foreach (var elem in elements)
            {
                var fmt = VkPipelineManager.MapVertexFormat(elem.Format, elem.Count);
                VkFormatProperties props;
                Vk.GetPhysicalDeviceFormatProperties(vk.PhysicalDevice, fmt, &props);
                if (props.bufferFeatures.HasFlag(VkFormatFeatureFlagBits.FormatFeatureVertexBufferBit)) continue;
                ValidatePullable(vk, pipeline, shader);
                return true;
            }
        }

        return false;
    }

    private static void ValidatePullable(VkGraphicsDevice vk, Pipeline pipeline, VkShaderResource shader)
    {
        if (!vk.SupportsInt64)
            throw new NotSupportedException("Vertex pulling requires Vulkan shaderInt64 support.");
        if (pipeline.VertexBuffers.Length > 8)
            throw new NotSupportedException("Generated vertex pulling supports at most 8 vertex streams.");
        if (shader.PulledVertexModule == VkShaderModule.Zero)
            throw new NotSupportedException($"Shader '{shader.VertexEntry}' has no pulled SPIR-V variant.");
    }

    public static void BuildSpecializationData(
        Pipeline pipeline,
        ShaderReflection reflection,
        out VkSpecializationMapEntry[] entries,
        out uint[] data)
    {
        // Map each resolved location -> (streamIdx, attrIdx, element)
        var byLocation = new Dictionary<int, (int StreamIdx, int AttrIdx, VertexBufferElement Element)>();
        for (var s = 0; s < pipeline.VertexBuffers.Length; s++)
        {
            var elements = pipeline.VertexBuffers[s].GetElements();
            for (var a = 0; a < elements.Count; a++)
                byLocation[elements[a].Location] = (s, a, elements[a]);
        }

        var entryList = new List<VkSpecializationMapEntry>();
        var dataList = new List<uint>();

        foreach (var vi in reflection.VertexInputs)
        {
            var cols = Math.Max((byte)1, vi.Columns);
            for (var c = 0; c < cols; c++)
            {
                var loc = vi.Location + c;
                if (!byLocation.TryGetValue(loc, out var found))
                {
                    throw new InvalidOperationException(
                        $"Vertex input '{vi.Name}' at location {loc} is not provided by any stream in the pipeline.");
                }

                var layout = pipeline.VertexBuffers[found.StreamIdx];
                var offOrPrefix = layout.Arrangement == VertexArrangement.AoS
                    ? (uint)found.Element.Offset
                    : (uint)layout.AttributePrefix(found.AttrIdx);
                var attrSize = (uint)layout.AttributeSize(found.AttrIdx);

                var baseId = (uint)(1000 + loc * 4);
                AddConst(baseId + 0, (uint)found.StreamIdx);
                AddConst(baseId + 1, (uint)found.Element.Format);
                AddConst(baseId + 2, offOrPrefix);
                AddConst(baseId + 3, attrSize);
            }
        }

        for (var s = 0; s < pipeline.VertexBuffers.Length; s++)
        {
            var layout = pipeline.VertexBuffers[s];
            var strideOrRec = layout.Arrangement == VertexArrangement.AoS
                ? (uint)layout.GetStride()
                : (uint)layout.RecordSize;
            var baseId = (uint)(1100 + s * 5);
            AddConst(baseId + 0, (uint)layout.Arrangement);
            AddConst(baseId + 1, strideOrRec);
            AddConst(baseId + 2, (uint)Math.Max(1, layout.BlockSize));
            AddConst(baseId + 3, layout.StepRate == VertexStepRate.Instance ? 1u : 0u);
            AddConst(baseId + 4, (uint)layout.Divisor);
        }

        entries = [.. entryList];
        data = [.. dataList];
        return;

        void AddConst(uint id, uint value)
        {
            entryList.Add(new VkSpecializationMapEntry
            {
                constantID = id,
                offset = (uint)(dataList.Count * sizeof(uint)),
                size = sizeof(uint)
            });
            dataList.Add(value);
        }
    }
}
