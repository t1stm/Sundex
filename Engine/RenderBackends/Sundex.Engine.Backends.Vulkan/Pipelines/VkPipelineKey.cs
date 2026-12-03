namespace Sundex.Engine.Backends.Vulkan;

internal readonly record struct VkPipelineKey(
    VkAttachmentFormats Attachments,
    bool Pulled,
    int ShaderVersion);
