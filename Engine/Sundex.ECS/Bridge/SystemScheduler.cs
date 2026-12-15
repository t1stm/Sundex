using Arch.Core;

namespace Sundex.ECS;

/// <summary>
///     Lightweight ordered ECS system scheduler running <see cref="EcsPhase.FixedUpdate" /> at a fixed 60 Hz step,
///     followed by <see cref="EcsPhase.Update" />, <see cref="EcsPhase.LateUpdate" />, and <see cref="EcsPhase.SyncToRender" />.
/// </summary>
public sealed class SystemScheduler
{
    public const float DefaultFixedDeltaTime = 1f / 60f;
    public const int DefaultMaxFixedStepsPerFrame = 4;

    private readonly List<IEcsSystem>[] _phases = [[], [], [], []];
    private float _accumulator;

    public float FixedDeltaTime { get; set; } = DefaultFixedDeltaTime;
    public int MaxFixedStepsPerFrame { get; set; } = DefaultMaxFixedStepsPerFrame;

    public SystemScheduler Add(IEcsSystem system)
    {
        ArgumentNullException.ThrowIfNull(system);
        _phases[(int)system.Phase].Add(system);
        return this;
    }

    public SystemScheduler Add(EcsPhase phase, Action<World, float> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _phases[(int)phase].Add(new DelegateSystem(phase, action));
        return this;
    }

    public bool Remove(IEcsSystem system) => _phases[(int)system.Phase].Remove(system);

    /// <summary>Advances fixed-step and variable-step phases for one frame.</summary>
    public void Step(World world, float dt)
    {
        var clampedDt = MathF.Max(0f, dt);
        if (FixedDeltaTime > 0f && _phases[(int)EcsPhase.FixedUpdate].Count > 0)
        {
            _accumulator = MathF.Min(_accumulator + clampedDt, FixedDeltaTime * MaxFixedStepsPerFrame);
            while (_accumulator >= FixedDeltaTime)
            {
                RunPhase(world, EcsPhase.FixedUpdate, FixedDeltaTime);
                _accumulator -= FixedDeltaTime;
            }
        }

        RunPhase(world, EcsPhase.Update, clampedDt);
        RunPhase(world, EcsPhase.LateUpdate, clampedDt);
        RunPhase(world, EcsPhase.SyncToRender, clampedDt);
    }

    /// <summary>Executes all systems registered for <paramref name="phase" /> in insertion order.</summary>
    public void RunPhase(World world, EcsPhase phase, float dt)
    {
        var list = _phases[(int)phase];
        for (var i = 0; i < list.Count; i++)
            list[i].Execute(world, dt);
    }

    /// <summary>Executes a parallel chunk query via Arch's shared job scheduler.</summary>
    public static void RunParallelChunkQuery<TJob>(World world, in QueryDescription query, ref TJob job)
        where TJob : struct, IChunkJob
    {
        world.InlineParallelChunkQuery(in query, in job);
    }

    private sealed class DelegateSystem(EcsPhase phase, Action<World, float> action) : IEcsSystem
    {
        public EcsPhase Phase { get; } = phase;
        public void Execute(World world, float dt) => action(world, dt);
    }
}
