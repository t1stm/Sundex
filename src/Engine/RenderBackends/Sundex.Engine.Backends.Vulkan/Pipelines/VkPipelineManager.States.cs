using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal partial class VkPipelineManager
{
    private static VkPipelineColorBlendAttachmentState BuildBlendAttachment(BlendMode mode) => mode switch
    {
        BlendMode.Opaque => new VkPipelineColorBlendAttachmentState
        {
            blendEnable = 0,
            colorWriteMask = VkColorComponentFlagBits.ColorComponentRBit | VkColorComponentFlagBits.ColorComponentGBit |
                             VkColorComponentFlagBits.ColorComponentBBit | VkColorComponentFlagBits.ColorComponentABit
        },
        BlendMode.Additive => new VkPipelineColorBlendAttachmentState
        {
            blendEnable = 1,
            srcColorBlendFactor = VkBlendFactor.BlendFactorSrcAlpha,
            dstColorBlendFactor = VkBlendFactor.BlendFactorOne,
            colorBlendOp = VkBlendOp.BlendOpAdd,
            srcAlphaBlendFactor = VkBlendFactor.BlendFactorOne,
            dstAlphaBlendFactor = VkBlendFactor.BlendFactorOne,
            alphaBlendOp = VkBlendOp.BlendOpAdd,
            colorWriteMask = VkColorComponentFlagBits.ColorComponentRBit | VkColorComponentFlagBits.ColorComponentGBit |
                             VkColorComponentFlagBits.ColorComponentBBit | VkColorComponentFlagBits.ColorComponentABit
        },
        BlendMode.Premultiplied => new VkPipelineColorBlendAttachmentState
        {
            blendEnable = 1,
            srcColorBlendFactor = VkBlendFactor.BlendFactorOne,
            dstColorBlendFactor = VkBlendFactor.BlendFactorOneMinusSrcAlpha,
            colorBlendOp = VkBlendOp.BlendOpAdd,
            srcAlphaBlendFactor = VkBlendFactor.BlendFactorOne,
            dstAlphaBlendFactor = VkBlendFactor.BlendFactorOneMinusSrcAlpha,
            alphaBlendOp = VkBlendOp.BlendOpAdd,
            colorWriteMask = VkColorComponentFlagBits.ColorComponentRBit | VkColorComponentFlagBits.ColorComponentGBit |
                             VkColorComponentFlagBits.ColorComponentBBit | VkColorComponentFlagBits.ColorComponentABit
        },
        _ => new VkPipelineColorBlendAttachmentState
        {
            blendEnable = 1,
            srcColorBlendFactor = VkBlendFactor.BlendFactorSrcAlpha,
            dstColorBlendFactor = VkBlendFactor.BlendFactorOneMinusSrcAlpha,
            colorBlendOp = VkBlendOp.BlendOpAdd,
            srcAlphaBlendFactor = VkBlendFactor.BlendFactorSrcAlpha,
            dstAlphaBlendFactor = VkBlendFactor.BlendFactorOneMinusSrcAlpha,
            alphaBlendOp = VkBlendOp.BlendOpAdd,
            colorWriteMask = VkColorComponentFlagBits.ColorComponentRBit | VkColorComponentFlagBits.ColorComponentGBit |
                             VkColorComponentFlagBits.ColorComponentBBit | VkColorComponentFlagBits.ColorComponentABit
        }
    };

    private static VkPrimitiveTopology MapTopology(PrimitiveTopology value) => value switch
    {
        PrimitiveTopology.Triangles => VkPrimitiveTopology.PrimitiveTopologyTriangleList,
        PrimitiveTopology.TriangleStrip => VkPrimitiveTopology.PrimitiveTopologyTriangleStrip,
        PrimitiveTopology.Lines => VkPrimitiveTopology.PrimitiveTopologyLineList,
        PrimitiveTopology.LineStrip => VkPrimitiveTopology.PrimitiveTopologyLineStrip,
        PrimitiveTopology.Points => VkPrimitiveTopology.PrimitiveTopologyPointList,
        _ => VkPrimitiveTopology.PrimitiveTopologyTriangleList
    };

    private static VkCullModeFlagBits MapCullMode(CullMode value) => value switch
    {
        CullMode.None => VkCullModeFlagBits.CullModeNone,
        CullMode.Back => VkCullModeFlagBits.CullModeBackBit,
        CullMode.Front => VkCullModeFlagBits.CullModeFrontBit,
        _ => VkCullModeFlagBits.CullModeNone
    };

    private static VkCompareOp MapCompareOp(CompareOp value) => value switch
    {
        CompareOp.Never => VkCompareOp.CompareOpNever,
        CompareOp.Less => VkCompareOp.CompareOpLess,
        CompareOp.LessOrEqual => VkCompareOp.CompareOpLessOrEqual,
        CompareOp.Equal => VkCompareOp.CompareOpEqual,
        CompareOp.GreaterOrEqual => VkCompareOp.CompareOpGreaterOrEqual,
        CompareOp.Greater => VkCompareOp.CompareOpGreater,
        CompareOp.Always => VkCompareOp.CompareOpAlways,
        _ => VkCompareOp.CompareOpGreaterOrEqual
    };
}
