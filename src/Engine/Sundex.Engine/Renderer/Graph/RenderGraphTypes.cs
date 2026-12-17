using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer.Graph;

public enum GraphResourceKind { Texture, Buffer, AccelerationStructure }
public enum PassQueue { Graphics, AsyncCompute }
public enum BufferAccess { Storage, StorageWrite, Vertex, Index, Indirect, TransferRead, TransferWrite, AccelerationStructureInput }
public enum GraphAccessKind { None, Read, Write, ReadWrite }

public readonly record struct TransientTexture(
    int Width,
    int Height,
    TextureFormat Format = TextureFormat.Rgba8Unorm,
    TextureUsage Usage = TextureUsage.Sampled | TextureUsage.RenderTarget,
    int Samples = 1,
    MipmapMode MipmapMode = MipmapMode.Disabled,
    TextureDimension Dimension = TextureDimension.Texture2D,
    int DepthOrLayers = 1);

public readonly record struct TransientBuffer(BufferUsage Usage, int ByteSize);

public readonly record struct TextureHandle(int Index);
public readonly record struct BufferHandle(int Index);
public readonly record struct AccelerationStructureHandle(int Index);

public delegate void PassSetup<TState>(ref PassBuilder builder, in TState state);
public delegate void PassExecute<TState>(ICommandList commands, in PassResources resources, in TState state);

internal interface IRenderGraphExecutor
{
    void ExecuteGraph(RenderGraph graph);
}
