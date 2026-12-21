using System.Collections.Concurrent;
using System.Diagnostics;

namespace Sundex.Reactive;

/// <summary>
///     The UI thread's run loop: a <see cref="SynchronizationContext" /> so <c>await</c> comes back
///     to it, timers, per-frame tickers, and the effect flush. The host calls <see cref="Install" />
///     once on the UI thread and <see cref="Pump" /> once per frame.
/// </summary>
public static class Frame
{
    private static readonly ConcurrentQueue<Action> Posted = new();
    private static readonly List<Timer> Timers = [];
    private static readonly List<Func<bool>> Tickers = [];
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static Thread? _uiThread;

    public static int TimerCount => Timers.Count;
    public static int TickerCount => Tickers.Count;

    /// <summary>How long the last <see cref="Pump" /> took, and the flush that ends it: a probe's frame timings.</summary>
    public static double LastPumpMs { get; private set; }

    public static double LastFlushMs { get; private set; }
    public static int PostedCount => Posted.Count;

    /// <summary>Whether the last <see cref="Pump" /> ran any posted action, timer, ticker, or reactive flush.</summary>
    public static bool LastPumpActive { get; private set; }

    /// <summary>
    ///     Called when work is posted from any thread so an event-driven host can wake its wait loop.
    ///     Must be thread-safe.
    /// </summary>
    public static Action? Wake { get; set; }

    /// <summary>
    ///     Earliest <see cref="Now" /> reading at which an active timer is due, or
    ///     <see cref="double.PositiveInfinity" /> when no active timers exist.
    /// </summary>
    public static double NextDue
    {
        get
        {
            var next = double.PositiveInfinity;
            foreach (var timer in Timers)
                if (!timer.Disposed && timer.Due < next)
                    next = timer.Due;
            return next;
        }
    }

    /// <summary>Milliseconds since start.</summary>
    public static double Now => Clock.Elapsed.TotalMilliseconds;

    /// <summary>
    ///     How fast <see cref="AnimationNow" /> runs against <see cref="Now" />: 0.1 plays every tween,
    ///     transition and keyframe ten times slower, 0 holds them. Timers keep real time.
    /// </summary>
    public static double TimeScale
    {
        get => _anchor.Scale;
        set => _anchor = new ClockAnchor(AnimationNow, Now, Math.Max(0, value));
    }

    /// <summary>Milliseconds on the animation clock: <see cref="Now" /> at <see cref="TimeScale" />.</summary>
    public static double AnimationNow
    {
        get
        {
            // One read: a scale set from another thread swaps the whole anchor.
            var anchor = _anchor;
            return anchor.Animation + (Now - anchor.Real) * anchor.Scale;
        }
    }

    private static ClockAnchor _anchor = new(0, 0, 1);

    /// <summary>How long the posted actions of one <see cref="Pump" /> may take before the rest wait a frame.</summary>
    public static double PostedBudgetMs { get; set; } = 8;

    /// <summary>Makes the calling thread the UI thread.</summary>
    public static void Install()
    {
        _uiThread = Thread.CurrentThread;
        SynchronizationContext.SetSynchronizationContext(new FrameContext());
    }

    /// <summary>Forgets the UI thread: for tests, and for a host shutting down.</summary>
    public static void Uninstall()
    {
        if (ReferenceEquals(Thread.CurrentThread, _uiThread)) SynchronizationContext.SetSynchronizationContext(null);
        _uiThread = null;
    }

    public static bool OnUiThread => _uiThread == null || ReferenceEquals(Thread.CurrentThread, _uiThread);

    /// <summary>In development, rejects state writes made off the UI thread.</summary>
    public static void AssertUiThread()
    {
        if (SundexDevelopment.Enabled && !OnUiThread)
            throw new InvalidOperationException(
                "Reactive state was written off the UI thread. Post the write with Frame.Post.");
    }

    /// <summary>Runs <paramref name="action" /> on the UI thread at the next <see cref="Pump" />. Safe from any thread.</summary>
    public static void Post(Action action)
    {
        Posted.Enqueue(action);
        Wake?.Invoke();
    }

    /// <summary><c>setTimeout</c>, ended with the current scope.</summary>
    public static IDisposable After(double milliseconds, Action action)
    {
        var timer = new Timer(Now + milliseconds, 0, action);
        Timers.Add(timer);
        Scope.Current?.OnDispose(timer.Dispose);
        return timer;
    }

    /// <summary><c>setInterval</c>, ended with the current scope.</summary>
    public static IDisposable Every(double milliseconds, Action action)
    {
        var timer = new Timer(Now + milliseconds, milliseconds, action);
        Timers.Add(timer);
        Scope.Current?.OnDispose(timer.Dispose);
        return timer;
    }

    /// <summary>Runs every frame until it returns false or the current scope ends.</summary>
    public static void Tick(Func<bool> ticker)
    {
        var scope = Scope.Current;
        Tickers.Add(scope == null ? ticker : () => !scope.Disposed && ticker());
    }

    /// <summary>Posted actions, timers, tickers, then the effect flush.</summary>
    public static void Pump()
    {
        var budget = Stopwatch.StartNew();
        var active = false;
        // A burst of worker results must not take a whole frame: the rest wait for the next one.
        while (budget.Elapsed.TotalMilliseconds < PostedBudgetMs && Posted.TryDequeue(out var action))
        {
            active = true;
            try
            {
                action();
            }
            catch (Exception exception)
            {
                Rx.OnError(exception, "a posted action");
            }
        }

        var now = Now;
        for (var index = Timers.Count - 1; index >= 0; index--)
        {
            var timer = Timers[index];
            if (timer.Disposed)
            {
                Timers.RemoveAt(index);
                continue;
            }

            if (now < timer.Due) continue;
            active = true;
            if (timer.Interval > 0) timer.Due = now + timer.Interval;
            else Timers.RemoveAt(index);
            try
            {
                timer.Action();
            }
            catch (Exception exception)
            {
                Rx.OnError(exception, "a timer");
            }
        }

        for (var index = Tickers.Count - 1; index >= 0; index--)
        {
            active = true;
            bool keep;
            try
            {
                keep = Tickers[index]();
            }
            catch (Exception exception)
            {
                Rx.OnError(exception, "a ticker");
                keep = false;
            }

            if (!keep) Tickers.RemoveAt(index);
        }

        var flushing = budget.Elapsed.TotalMilliseconds;
        if (Rx.PendingCount > 0) active = true;
        Rx.Flush();
        LastPumpActive = active;
        LastPumpMs = budget.Elapsed.TotalMilliseconds;
        LastFlushMs = LastPumpMs - flushing;
    }

    /// <summary>Where the animation clock last changed speed: its reading then, the real one, and the new speed.</summary>
    private sealed record ClockAnchor(double Animation, double Real, double Scale);

    private sealed class Timer(double due, double interval, Action action) : IDisposable
    {
        public double Due = due;
        public double Interval { get; } = interval;
        public Action Action { get; } = action;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FrameContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => Frame.Post(() => d(state));

        public override void Send(SendOrPostCallback d, object? state) =>
            throw new NotSupportedException("Nothing waits on the UI thread.");

        public override SynchronizationContext CreateCopy() => this;
    }
}

/// <summary>Fire-and-forget <c>async</c> for event handlers, with the error reported rather than lost.</summary>
public static class Async
{
    public static void Run(Func<Task> work) => _ = Guard(work);

    private static async Task Guard(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Rx.OnError(exception, "an async handler");
        }
    }
}
