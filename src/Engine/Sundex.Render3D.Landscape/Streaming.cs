namespace Sundex.Render3D.Landscape;

/// <summary>
///     Runs what's built in the background as the camera moves. It never takes more than half of the thread pool, so that a frame
///     finds threads for its own work at once.
/// </summary>
public static class Streaming
{
    private static readonly TaskScheduler Scheduler =
        new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, Math.Max(1, Environment.ProcessorCount / 2)).ConcurrentScheduler;

    /// <summary>For loops that belong to such work.</summary>
    public static readonly ParallelOptions Parallel = new() { TaskScheduler = Scheduler };

    public static ParallelOptions ParallelUntil(CancellationToken cancelled) => new() { TaskScheduler = Scheduler, CancellationToken = cancelled };

    private static int _pending;

    /// <summary>How much of such work isn't done yet.</summary>
    public static int Pending => Volatile.Read(ref _pending);

    public static Task Run(Action work, CancellationToken cancelled = default) =>
        Counted(Task.Factory.StartNew(work, cancelled, TaskCreationOptions.DenyChildAttach, Scheduler));

    public static Task<T> Run<T>(Func<T> work, CancellationToken cancelled = default) =>
        Counted(Task.Factory.StartNew(work, cancelled, TaskCreationOptions.DenyChildAttach, Scheduler));

    private static T Counted<T>(T task) where T : Task
    {
        Interlocked.Increment(ref _pending);
        task.ContinueWith(static _ => Interlocked.Decrement(ref _pending), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }
}
