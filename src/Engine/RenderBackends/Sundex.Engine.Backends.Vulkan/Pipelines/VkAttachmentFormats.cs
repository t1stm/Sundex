using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal readonly record struct VkAttachmentFormats(
    int ColorCount,
    VkFormat Color0,
    VkFormat Color1,
    VkFormat Color2,
    VkFormat Color3,
    VkFormat Color4,
    VkFormat Color5,
    VkFormat Color6,
    VkFormat Color7,
    VkFormat DepthFormat,
    uint SampleCount,
    bool ShadingRate = false)
{
    public static VkAttachmentFormats Single(VkFormat color, VkFormat depth, uint samples) =>
        new(1, color, 0, 0, 0, 0, 0, 0, 0, depth, samples);

    public VkFormat this[int index] => index switch
    {
        0 => Color0,
        1 => Color1,
        2 => Color2,
        3 => Color3,
        4 => Color4,
        5 => Color5,
        6 => Color6,
        7 => Color7,
        _ => VkFormat.FormatUndefined
    };
}
