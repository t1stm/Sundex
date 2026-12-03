using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    private void Bloom(ICommandList cmd, in PassResources res)
    {
        cmd.BeginPass(new PassDescription(res.GetTexture(_hBloom[0]), Vector4.Zero));
        cmd.SetPipeline(_bloomPrefilter);
        cmd.SetTexture(2, res.GetTexture(_hHdr), Sampler.LinearClamp);
        cmd.PushConstants(new BloomPush { Threshold = BloomThreshold, Knee = BloomThreshold * 0.5f, Clamp = 64f });
        cmd.Draw(3);
        cmd.EndPass();

        for (var level = 1; level < BloomLevels; level++)
            Kawase(cmd, res.GetTexture(_hBloom[level - 1]), res.GetTexture(_hBloom[level]), up: false);
        for (var level = BloomLevels - 1; level >= 1; level--)
            Kawase(cmd, res.GetTexture(_hBloom[level]), res.GetTexture(_hBloom[level - 1]), up: true);
    }

    // One pass of the 2D path's dual Kawase shader, into a target half or twice the source's size.
    private void Kawase(ICommandList cmd, GPUTexture source, GPUTexture target, bool up)
    {
        cmd.BeginPass(new PassDescription(target));
        cmd.SetPipeline(_kawase);
        cmd.SetVertexBuffer(0, _quadPositions);
        cmd.SetIndexBuffer(_quadIndices);
        cmd.SetTexture(2, source, Sampler.LinearClamp);
        cmd.PushUniforms(1, new Vector4(BloomOffset, up ? 1f : 0f, 0f, 0f));
        cmd.DrawIndexed(6);
        cmd.EndPass();
    }

    private void Tonemap(ICommandList cmd, in PassResources res)
    {
        cmd.BeginPass(new PassDescription(_target, new Vector4(0, 0, 0, 1)));
        cmd.SetPipeline(_tonemap);
        cmd.SetTexture(2, res.GetTexture(_hHdr), Sampler.LinearClamp);
        cmd.SetTexture(3, res.GetTexture(_hBloom[0]), Sampler.LinearClamp);
        cmd.PushConstants(new TonemapPush { Exposure = Exposure, BloomIntensity = BloomIntensity });
        cmd.Draw(3);
        cmd.EndPass();
    }
}
