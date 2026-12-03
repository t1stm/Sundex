using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal partial class VkPipelineManager
{
    private void BuildVertexInput(
        Pipeline pipeline,
        out VkVertexInputBindingDescription[] bindings,
        out VkVertexInputAttributeDescription[] attributes,
        out VkVertexInputBindingDivisorDescription[] divisors)
    {
        var bindingList = new List<VkVertexInputBindingDescription>();
        var attrList = new List<VkVertexInputAttributeDescription>();
        var divisorList = new List<VkVertexInputBindingDivisorDescription>();

        foreach (var layout in pipeline.VertexBuffers)
        {
            var rate = layout.StepRate == VertexStepRate.Instance
                ? VkVertexInputRate.VertexInputRateInstance
                : VkVertexInputRate.VertexInputRateVertex;
            var elements = layout.GetElements();

            switch (layout.Arrangement)
            {
                case VertexArrangement.AoS:
                {
                    var bindingIdx = (uint)bindingList.Count;
                    bindingList.Add(new VkVertexInputBindingDescription
                    {
                        binding = bindingIdx,
                        stride = (uint)layout.GetStride(),
                        inputRate = rate
                    });
                    if (layout.Divisor > 1 && vk.SupportsDivisor)
                    {
                        divisorList.Add(new VkVertexInputBindingDivisorDescription
                        {
                            binding = bindingIdx,
                            divisor = (uint)layout.Divisor
                        });
                    }

                    foreach (var e in elements)
                    {
                        attrList.Add(new VkVertexInputAttributeDescription
                        {
                            location = (uint)e.Location,
                            binding = bindingIdx,
                            format = MapVertexFormat(e.Format, e.Count),
                            offset = (uint)e.Offset
                        });
                    }

                    break;
                }
                case VertexArrangement.SoA:
                {
                    for (var i = 0; i < elements.Count; i++)
                    {
                        var e = elements[i];
                        var bindingIdx = (uint)bindingList.Count;
                        bindingList.Add(new VkVertexInputBindingDescription
                        {
                            binding = bindingIdx,
                            stride = (uint)layout.AttributeSize(i),
                            inputRate = rate
                        });
                        if (layout.Divisor > 1 && vk.SupportsDivisor)
                        {
                            divisorList.Add(new VkVertexInputBindingDivisorDescription
                            {
                                binding = bindingIdx,
                                divisor = (uint)layout.Divisor
                            });
                        }

                        attrList.Add(new VkVertexInputAttributeDescription
                        {
                            location = (uint)e.Location,
                            binding = bindingIdx,
                            format = MapVertexFormat(e.Format, e.Count),
                            offset = 0
                        });
                    }

                    break;
                }
                default:
                    throw new NotSupportedException(
                        $"Fixed-function Vulkan vertex input does not support {layout.Arrangement}; generated pulling lands in V6.");
            }
        }

        bindings = [.. bindingList];
        attributes = [.. attrList];
        divisors = [.. divisorList];
    }

    internal static VkFormat MapVertexFormat(VertexFormat format, int count) => (format, count) switch
    {
        (VertexFormat.Float, 1) => VkFormat.FormatR32Sfloat,
        (VertexFormat.Float, 2) => VkFormat.FormatR32g32Sfloat,
        (VertexFormat.Float, 3) => VkFormat.FormatR32g32b32Sfloat,
        (VertexFormat.Float, 4) => VkFormat.FormatR32g32b32a32Sfloat,
        (VertexFormat.UInt, 1) => VkFormat.FormatR32Uint,
        (VertexFormat.UInt, 2) => VkFormat.FormatR32g32Uint,
        (VertexFormat.UInt, 3) => VkFormat.FormatR32g32b32Uint,
        (VertexFormat.UInt, 4) => VkFormat.FormatR32g32b32a32Uint,
        (VertexFormat.UShort, 1) => VkFormat.FormatR16Uint,
        (VertexFormat.UShort, 2) => VkFormat.FormatR16g16Uint,
        (VertexFormat.UShort, 3) => VkFormat.FormatR16g16b16Uint,
        (VertexFormat.UShort, 4) => VkFormat.FormatR16g16b16a16Uint,
        (VertexFormat.Byte, 1) => VkFormat.FormatR8Uint,
        (VertexFormat.Byte, 2) => VkFormat.FormatR8g8Uint,
        (VertexFormat.Byte, 3) => VkFormat.FormatR8g8b8Uint,
        (VertexFormat.Byte, 4) => VkFormat.FormatR8g8b8a8Uint,
        (VertexFormat.NormalizedByte, 1) => VkFormat.FormatR8Unorm,
        (VertexFormat.NormalizedByte, 2) => VkFormat.FormatR8g8Unorm,
        (VertexFormat.NormalizedByte, 3) => VkFormat.FormatR8g8b8Unorm,
        (VertexFormat.NormalizedByte, 4) => VkFormat.FormatR8g8b8a8Unorm,
        (VertexFormat.Half, 1) => VkFormat.FormatR16Sfloat,
        (VertexFormat.Half, 2) => VkFormat.FormatR16g16Sfloat,
        (VertexFormat.Half, 3) => VkFormat.FormatR16g16b16Sfloat,
        (VertexFormat.Half, 4) => VkFormat.FormatR16g16b16a16Sfloat,
        (VertexFormat.SignedNormalizedShort, 1) => VkFormat.FormatR16Snorm,
        (VertexFormat.SignedNormalizedShort, 2) => VkFormat.FormatR16g16Snorm,
        (VertexFormat.SignedNormalizedShort, 3) => VkFormat.FormatR16g16b16Snorm,
        (VertexFormat.SignedNormalizedShort, 4) => VkFormat.FormatR16g16b16a16Snorm,
        _ => throw new ArgumentOutOfRangeException(nameof(format), $"Unsupported vertex attribute ({format}, {count}).")
    };
}
