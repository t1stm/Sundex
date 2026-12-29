using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer.Graph;

public sealed partial class RenderGraph : IDisposable
{
    internal sealed class PassRecord
    {
        public string Name = "";
        public PassQueue Queue;
        public bool IsParallel;
        public bool OverlapsCompute;
        public bool HasSideEffects;
        public bool IsLive;
        public int AccessStart;
        public int AccessCount;
        public Action<ICommandList, PassResources>? Invoke;
    }

    private interface IPassPool
    {
        void Reset();
    }

    private sealed class TypedPassPool<TState> : IPassPool where TState : struct
    {
        private readonly List<TypedBox> _boxes = [];
        private int _used;

        private sealed class TypedBox
        {
            public TState State;
            public PassExecute<TState>? Callback;
            public readonly Action<ICommandList, PassResources> Runner;

            public TypedBox() => Runner = Run;
            private void Run(ICommandList cmds, PassResources res) => Callback!(cmds, res, in State);
        }

        public Action<ICommandList, PassResources> Rent(in TState state, PassExecute<TState> callback)
        {
            if (_used == _boxes.Count)
                _boxes.Add(new TypedBox());
            var box = _boxes[_used++];
            box.State = state;
            box.Callback = callback;
            return box.Runner;
        }

        public void Reset() => _used = 0;
    }

    private readonly List<GraphResourceDesc> _resources = [];
    private readonly List<PassRecord> _passes = [];
    private readonly List<PassRecord> _passPool = [];
    private readonly List<GraphResourceAccess> _accesses = [];
    private readonly Dictionary<Type, IPassPool> _typedPools = [];
    private readonly List<IPassPool> _poolList = [];

    private ulong _lastScheduleHash;
    private bool _hasCompiled;

    public int CacheHits { get; private set; }
    internal IReadOnlyList<GraphResourceDesc> Resources => _resources;
    internal IReadOnlyList<PassRecord> Passes => _passes;
    internal IReadOnlyList<GraphResourceAccess> Accesses => _accesses;
    public CompiledGraph CurrentCompiled { get; } = new();

    public TextureHandle CreateTexture(in TransientTexture description)
    {
        var idx = _resources.Count;
        _resources.Add(new GraphResourceDesc(GraphResourceKind.Texture, false, null, null, description, default));
        return new TextureHandle(idx);
    }

    public BufferHandle CreateBuffer(in TransientBuffer description)
    {
        var idx = _resources.Count;
        _resources.Add(new GraphResourceDesc(GraphResourceKind.Buffer, false, null, null, default, description));
        return new BufferHandle(idx);
    }

    public TextureHandle Import(GPUTexture texture)
    {
        var idx = _resources.Count;
        _resources.Add(new GraphResourceDesc(GraphResourceKind.Texture, true, texture, null, default, default));
        return new TextureHandle(idx);
    }

    public BufferHandle Import(GpuBuffer buffer)
    {
        var idx = _resources.Count;
        _resources.Add(new GraphResourceDesc(GraphResourceKind.Buffer, true, null, buffer, default, default));
        return new BufferHandle(idx);
    }

    public AccelerationStructureHandle CreateAccelerationStructure()
    {
        var idx = _resources.Count;
        _resources.Add(new GraphResourceDesc(GraphResourceKind.AccelerationStructure, false, null, null, default, default));
        return new AccelerationStructureHandle(idx);
    }

    public AccelerationStructureHandle Import(GpuAccelerationStructure accelerationStructure)
    {
        var idx = _resources.Count;
        _resources.Add(new GraphResourceDesc(GraphResourceKind.AccelerationStructure, true, null, null, default, default,
            accelerationStructure));
        return new AccelerationStructureHandle(idx);
    }

    public void AddPass<TState>(
        string name,
        in TState state,
        PassSetup<TState> setup,
        PassExecute<TState> execute) where TState : struct =>
        AddPass(name, PassQueue.Graphics, in state, setup, execute);

    public void AddPass<TState>(
        string name,
        PassQueue queue,
        in TState state,
        PassSetup<TState> setup,
        PassExecute<TState> execute) where TState : struct
    {
        var passIdx = _passes.Count;
        if (passIdx == _passPool.Count)
            _passPool.Add(new PassRecord());
        var pass = _passPool[passIdx];
        pass.Name = name;
        pass.Queue = queue;
        pass.IsParallel = false;
        pass.OverlapsCompute = false;
        pass.HasSideEffects = false;
        pass.IsLive = false;
        pass.AccessStart = _accesses.Count;
        pass.AccessCount = 0;

        if (!_typedPools.TryGetValue(typeof(TState), out var pool))
        {
            pool = new TypedPassPool<TState>();
            _typedPools[typeof(TState)] = pool;
            _poolList.Add(pool);
        }
        pass.Invoke = ((TypedPassPool<TState>)pool).Rent(in state, execute);
        _passes.Add(pass);

        var builder = new PassBuilder(this, pass);
        setup(ref builder, in state);
    }

    internal void AddAccess(
        PassRecord pass,
        int resourceIndex,
        GraphResourceKind kind,
        GraphAccessKind access,
        BufferAccess bufAccess,
        bool isColor,
        bool isDepth,
        bool isDepthRo,
        Vector4? clearColor,
        float? clearDepth)
    {
        _accesses.Add(new GraphResourceAccess(
            resourceIndex, kind, access, bufAccess, isColor, isDepth, isDepthRo, clearColor, clearDepth));
        pass.AccessCount++;
    }

    public void Execute(ICommandList commands)
    {
        Compile();
        PreparePooledResources();

        if (commands is IRenderGraphExecutor executor)
        {
            executor.ExecuteGraph(this);
        }
        else
        {
            var res = new PassResources(this);
            foreach (var passIndex in CurrentCompiled.LivePassIndices)
                _passes[passIndex].Invoke?.Invoke(commands, res);
        }

        Reset();
    }

    public void Reset()
    {
        _resources.Clear();
        _passes.Clear();
        _accesses.Clear();
        foreach (var pool in _poolList)
            pool.Reset();
    }

    /// <summary>Releases the pooled transient textures and buffers.</summary>
    public void Dispose()
    {
        foreach (var bucket in _texBuckets)
            foreach (var texture in bucket.Items) texture.Dispose();
        foreach (var bucket in _bufBuckets)
            foreach (var buffer in bucket.Items) buffer.Dispose();
        _texPool.Clear();
        _bufPool.Clear();
        _texBuckets.Clear();
        _bufBuckets.Clear();
    }

    internal GPUTexture ResolveTexture(int index) => _resolvedTextures[index]!;
    internal GpuBuffer ResolveBuffer(int index) => _resolvedBuffers[index]!;
    internal GpuAccelerationStructure ResolveAccelerationStructure(int index) => _resolvedAccelerationStructures[index]!;
}
