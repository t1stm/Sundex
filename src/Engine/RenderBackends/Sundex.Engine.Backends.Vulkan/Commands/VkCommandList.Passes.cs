using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    public void BeginPass(in PassDescription pass)
    {
        if (pass.Target is { } t && !t.Usage.HasFlag(TextureUsage.RenderTarget))
            throw new ArgumentException("The pass target needs TextureUsage.RenderTarget.", nameof(pass));

        if (InPass)
        {
            if (!_skipPass) Vk.CmdEndRendering(MainCommandBuffer);
            _suspended.Push((_activePass, _scissor));
            _scissor = null;
        }
        else
        {
            EmitUploadBarrier();
            FlushPendingBufferBarriersForPass();
        }

        _activePass = pass;
        _target = pass.Target;
        StartRendering(pass.ClearColor, forceLoad: false);
        InPass = true;
    }

    public void EndPass()
    {
        if (!InPass) throw new InvalidOperationException("No render pass is open.");
        if (!_skipPass)
        {
            Vk.CmdEndRendering(MainCommandBuffer);
            TransitionPassOutputsForSampling();
        }

        LastPassTarget = _activePass.ColorCount > 0
            ? _activePass.Colors[0].Resolve ?? _activePass.Colors[0].Texture
            : _target;
        LastPassSize = TargetSize;
        _scissor = null;

        if (_suspended.TryPop(out var outer))
        {
            _activePass = outer.Pass;
            _target = outer.Pass.Target;
            _scissor = outer.Scissor;
            StartRendering(clearColor: null, forceLoad: true);
            return;
        }

        _activePass = default;
        _target = null;
        InPass = false;
        _skipPass = false;
    }

    private void TransitionPassOutputsForSampling()
    {
        if (_activePass is { ColorCount: 0, Depth: null })
        {
            if (_target is not { } finishedTarget) return;

            lock (finishedTarget.Backing)
            {
                var texRes = finishedTarget.Backing.Get<VkTextureResource>(device);
                texRes?.Transition(MainCommandBuffer,
                    VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                    VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit |
                    VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                    VkAccessFlagBits2.Access2ShaderReadBit);
            }

            return;
        }

        for (var i = 0; i < _activePass.ColorCount; i++)
        {
            var ca = _activePass.Colors[i];
            if (ca.Texture.Usage.HasFlag(TextureUsage.Sampled))
            {
                lock (ca.Texture.Backing)
                {
                    ca.Texture.Backing.Get<VkTextureResource>(device)?.Transition(MainCommandBuffer,
                        VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                        VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit |
                        VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                        VkAccessFlagBits2.Access2ShaderReadBit);
                }
            }

            if (ca.Resolve is not { } resTex || !resTex.Usage.HasFlag(TextureUsage.Sampled)) continue;
            lock (resTex.Backing)
            {
                resTex.Backing.Get<VkTextureResource>(device)?.Transition(MainCommandBuffer,
                    VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                    VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit |
                    VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                    VkAccessFlagBits2.Access2ShaderReadBit);
            }
        }

        if (_activePass.Depth is not { Store: true } da) return;
        if (da.Texture.Usage.HasFlag(TextureUsage.Sampled))
        {
            lock (da.Texture.Backing)
            {
                var depthRes = da.Texture.Backing.Get<VkTextureResource>(device);
                if (da.Texture.DepthOrLayers > 1)
                {
                    depthRes?.TransitionLayer(MainCommandBuffer, da.Layer,
                        VkImageLayout.ImageLayoutDepthReadOnlyOptimal,
                        VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit |
                        VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                        VkAccessFlagBits2.Access2ShaderReadBit);
                }
                else
                {
                    depthRes?.Transition(MainCommandBuffer,
                        VkImageLayout.ImageLayoutDepthReadOnlyOptimal,
                        VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit |
                        VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                        VkAccessFlagBits2.Access2ShaderReadBit);
                }
            }
        }

        if (da.Resolve is not { } depthResolve || !depthResolve.Usage.HasFlag(TextureUsage.Sampled)) return;
        lock (depthResolve.Backing)
        {
            depthResolve.Backing.Get<VkTextureResource>(device)?.Transition(MainCommandBuffer,
                VkImageLayout.ImageLayoutDepthReadOnlyOptimal,
                VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit |
                VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                VkAccessFlagBits2.Access2ShaderReadBit);
        }
    }

    public void SetScissor(Box2i? physicalPixels)
    {
        RequirePass();
        if (_scissor == physicalPixels) return;
        _scissor = physicalPixels;
        if (!_skipPass) ApplyScissor();
    }

    public void SetViewport(Box2 physicalPixels, float minDepth = 0f, float maxDepth = 1f)
    {
        RequirePass();
        if (_skipPass) return;
        var vp = new VkViewport
        {
            x = physicalPixels.Min.X,
            y = physicalPixels.Max.Y,
            width = physicalPixels.Size.X,
            height = -physicalPixels.Size.Y,
            minDepth = minDepth,
            maxDepth = maxDepth
        };
        Vk.CmdSetViewport(MainCommandBuffer, 0, 1, &vp);
    }

    public void SetDepthBias(float constant, float slope, float clamp = 0f)
    {
        RequirePass();
        if (_skipPass) return;
        Vk.CmdSetDepthBias(MainCommandBuffer, constant, clamp, slope);
    }

    private void SetNegativeViewport(int width, int height)
    {
        var vp = new VkViewport
        {
            x = 0,
            y = height,
            width = width,
            height = -height,
            minDepth = 0.0f,
            maxDepth = 1.0f
        };
        Vk.CmdSetViewport(MainCommandBuffer, 0, 1, &vp);
    }

    private void ApplyScissor()
    {
        var box = _scissor ?? new Box2i(0, 0, TargetSize.X, TargetSize.Y);
        var minX = Math.Clamp(box.Min.X, 0, TargetSize.X);
        var minY = Math.Clamp(box.Min.Y, 0, TargetSize.Y);
        var maxX = Math.Clamp(box.Max.X, minX, TargetSize.X);
        var maxY = Math.Clamp(box.Max.Y, minY, TargetSize.Y);
        var sc = new VkRect2D
        {
            offset = new VkOffset2D { x = minX, y = minY },
            extent = new VkExtent2D { width = (uint)(maxX - minX), height = (uint)(maxY - minY) }
        };
        Vk.CmdSetScissor(MainCommandBuffer, 0, 1, &sc);
    }

    private void ForgetPipeline()
    {
        _pipeline = null;
        _shaderRes = null;
        _boundPipeline = VkPipeline.Zero;
        _indexBuffer = null;
        _descriptorsDirty = true;
    }
}
