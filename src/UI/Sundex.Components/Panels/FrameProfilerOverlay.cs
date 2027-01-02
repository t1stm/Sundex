using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Attributes;
using Sundex.Components.Labels;
using Sundex.Core.Renderer.Planes;
using Sundex.Engine.Renderer;
using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Components.Panels;

/// <summary>Snapshot of per-frame GPU/CPU timings and scene counters consumed by <see cref="FrameProfilerOverlay" />.</summary>
public sealed class FrameProfilerSnapshot
{
    public double FrameGpuMs { get; init; }

    /// <summary>The time the CPU took to record and submit the frame; see <see cref="IGraphicsDevice.LastFrameCpuMs" />.</summary>
    public double FrameCpuMs { get; init; }

    /// <summary>The time from one frame to the next, waits included.</summary>
    public double TotalMs { get; init; }

    public double Fps { get; init; }
    public long VramUsedBytes { get; init; }
    public long VramBudgetBytes { get; init; }
    public int InstanceCount { get; init; }
    public long TriangleCount { get; init; }
    public IReadOnlyList<GpuPassTiming> Passes { get; init; } = [];
    public IReadOnlyList<double> HistoryMs { get; init; } = [];
}

/// <summary>Maintains a rolling 120-frame timing ring buffer and builds <see cref="FrameProfilerSnapshot" /> values.</summary>
public sealed class FrameProfilerRecorder
{
    public const int HistoryCapacity = 120;

    private readonly double[] _historyRing = new double[HistoryCapacity];
    private readonly double[] _historyOrdered = new double[HistoryCapacity];
    private int _head;
    private int _count;

    public int Count => _count;

    public FrameProfilerSnapshot Record(
        IGraphicsDevice device,
        double totalMs,
        int instanceCount = 0,
        long triangleCount = 0)
    {
        var frameGpuMs = device.LastFrameGpuMs;
        var passes = device.LastPassTimings;
        if (frameGpuMs <= 0.0 && passes.Count > 0)
        {
            for (var i = 0; i < passes.Count; i++)
                frameGpuMs += passes[i].GpuMs;
        }

        var sampleMs = frameGpuMs > 0.0 ? frameGpuMs : totalMs;
        _historyRing[_head] = sampleMs;
        _head = (_head + 1) % HistoryCapacity;
        if (_count < HistoryCapacity) _count++;

        var start = _count == HistoryCapacity ? _head : 0;
        var ordered = new double[_count];
        for (var i = 0; i < _count; i++)
            ordered[i] = _historyRing[(start + i) % HistoryCapacity];

        long vramUsed = 0;
        long vramBudget = 0;
        foreach (var heap in device.MemoryStats)
        {
            if (!heap.DeviceLocal) continue;
            vramUsed += heap.Usage;
            vramBudget += heap.Budget > 0 ? heap.Budget : heap.Size;
        }

        var fps = totalMs > 0.001 ? 1000.0 / totalMs : 0.0;
        var passCopy = new GpuPassTiming[passes.Count];
        for (var i = 0; i < passes.Count; i++) passCopy[i] = passes[i];

        return new FrameProfilerSnapshot
        {
            FrameGpuMs = frameGpuMs,
            FrameCpuMs = device.LastFrameCpuMs,
            TotalMs = totalMs,
            Fps = fps,
            VramUsedBytes = vramUsed,
            VramBudgetBytes = vramBudget,
            InstanceCount = instanceCount,
            TriangleCount = triangleCount,
            Passes = passCopy,
            HistoryMs = ordered
        };
    }

    public ReadOnlySpan<double> CopyOrderedHistory()
    {
        var start = _count == HistoryCapacity ? _head : 0;
        for (var i = 0; i < _count; i++)
            _historyOrdered[i] = _historyRing[(start + i) % HistoryCapacity];
        return _historyOrdered.AsSpan(0, _count);
    }
}

/// <summary>
///     Reusable Markup 2.0 frame profiler HUD panel displaying CPU, GPU and total frame times, FPS,
///     a rolling 120-frame sparkline bar graph, queue-colored per-pass timing bars, and VRAM/scene counters.
/// </summary>
[MarkupTag("frame-profiler")]
public sealed class FrameProfilerOverlay : FlexPanel
{
    public const int MaxSparklineBars = FrameProfilerRecorder.HistoryCapacity;
    public const int MaxPassRows = 14;
    private const float SparklineHeightPx = 36f;
    private const float MaxBarWidthPx = 116f;

    private static readonly Vector4 PanelBg = new ColorValue("#10141de8").Vector;
    private static readonly Vector4 TrackBg = new ColorValue("#1b2230c0").Vector;
    private static readonly Vector4 TextInk = new ColorValue("#e6ebf0").Vector;
    private static readonly Vector4 TextDim = new ColorValue("#98a3ad").Vector;
    private static readonly Vector4 GraphicsColor = new ColorValue("#5b8def").Vector;
    private static readonly Vector4 AsyncComputeColor = new ColorValue("#38c993").Vector;
    private static readonly Vector4 ParallelBatchColor = new ColorValue("#f2b94b").Vector;
    private static readonly Vector4 SparkFastColor = new ColorValue("#38c993").Vector;
    private static readonly Vector4 SparkMidColor = new ColorValue("#f2b94b").Vector;
    private static readonly Vector4 SparkSlowColor = new ColorValue("#e05a5a").Vector;
    private static readonly Vector4 SparkEmptyColor = new ColorValue("#1d2433").Vector;

    private readonly Label _headerLabel;
    private readonly Label _countersLabel;
    private readonly Panel[] _sparkBars = new Panel[MaxSparklineBars];
    private readonly ColoredPlane[] _sparkPlanes = new ColoredPlane[MaxSparklineBars];
    private readonly FlexPanel[] _passRows = new FlexPanel[MaxPassRows];
    private readonly Label[] _passNameLabels = new Label[MaxPassRows];
    private readonly Panel[] _passBarPanels = new Panel[MaxPassRows];
    private readonly ColoredPlane[] _passBarPlanes = new ColoredPlane[MaxPassRows];
    private readonly Label[] _passMsLabels = new Label[MaxPassRows];

    private FrameProfilerSnapshot? _snapshot;

    public FrameProfilerOverlay(UIContext context) : base(context)
    {
        Direction = LayoutDirection.Vertical;
        Spacing = 4;
        Padding = 8;
        Width = new LiteralOrComputable(376);
        BorderRadius = 6;
        Background = new ColoredPlane { Color = PanelBg };
        PointerEvents = PointerEvents.None;

        _headerLabel = new Label(context, "CPU 0.00 ms | GPU 0.00 ms | Total 0.00 ms | 0 fps")
        {
            FontSizePx = 12f,
            Color = TextInk,
            PointerEvents = PointerEvents.None
        };
        AddChild(_headerLabel);

        _countersLabel = new Label(context, "VRAM 0 / 0 MB | Inst 0 | Tris 0")
        {
            FontSizePx = 11f,
            Color = TextDim,
            PointerEvents = PointerEvents.None
        };
        AddChild(_countersLabel);

        // Legend row for queue colors
        var legend = new FlexPanel(context)
        {
            Direction = LayoutDirection.Horizontal,
            VerticalAlign = Align.Center,
            Spacing = 8,
            PointerEvents = PointerEvents.None
        };
        legend.AddChild(BuildLegendChip(context, "Graphics", GraphicsColor));
        legend.AddChild(BuildLegendChip(context, "Async Compute", AsyncComputeColor));
        legend.AddChild(BuildLegendChip(context, "Parallel", ParallelBatchColor));
        AddChild(legend);

        // Rolling 120-frame sparkline bar graph
        var sparkline = new FlexPanel(context)
        {
            Direction = LayoutDirection.Horizontal,
            VerticalAlign = Align.End,
            Spacing = 1,
            Width = new LiteralOrComputable(360),
            Height = new LiteralOrComputable(SparklineHeightPx),
            Background = new ColoredPlane { Color = TrackBg },
            BorderRadius = 3,
            PointerEvents = PointerEvents.None
        };
        for (var i = 0; i < MaxSparklineBars; i++)
        {
            var plane = new ColoredPlane { Color = SparkEmptyColor };
            var bar = new Panel(context)
            {
                Width = new LiteralOrComputable(2),
                Height = new LiteralOrComputable(2),
                Background = plane,
                PointerEvents = PointerEvents.None
            };
            _sparkPlanes[i] = plane;
            _sparkBars[i] = bar;
            sparkline.AddChild(bar);
        }
        AddChild(sparkline);

        // Pre-allocated per-pass horizontal timing bar rows
        for (var i = 0; i < MaxPassRows; i++)
        {
            var row = new FlexPanel(context)
            {
                Direction = LayoutDirection.Horizontal,
                VerticalAlign = Align.Center,
                Spacing = 6,
                Width = new LiteralOrComputable(360),
                Height = new LiteralOrComputable(15),
                Visible = false,
                PointerEvents = PointerEvents.None
            };
            var nameLabel = new Label(context, "")
            {
                Width = new LiteralOrComputable(176),
                FontSizePx = 11f,
                Color = TextInk,
                PointerEvents = PointerEvents.None
            };
            var barPlane = new ColoredPlane { Color = GraphicsColor };
            var barTrack = new FlexPanel(context)
            {
                Direction = LayoutDirection.Horizontal,
                VerticalAlign = Align.Center,
                Width = new LiteralOrComputable(MaxBarWidthPx),
                Height = new LiteralOrComputable(8),
                Background = new ColoredPlane { Color = TrackBg },
                BorderRadius = 2,
                PointerEvents = PointerEvents.None
            };
            var barFill = new Panel(context)
            {
                Width = new LiteralOrComputable(2),
                Height = new LiteralOrComputable(8),
                Background = barPlane,
                BorderRadius = 2,
                PointerEvents = PointerEvents.None
            };
            barTrack.AddChild(barFill);

            var msLabel = new Label(context, "")
            {
                Width = new LiteralOrComputable(56),
                FontSizePx = 11f,
                Color = TextDim,
                PointerEvents = PointerEvents.None
            };

            row.AddChild(nameLabel);
            row.AddChild(barTrack);
            row.AddChild(msLabel);

            _passRows[i] = row;
            _passNameLabels[i] = nameLabel;
            _passBarPanels[i] = barFill;
            _passBarPlanes[i] = barPlane;
            _passMsLabels[i] = msLabel;
            AddChild(row);
        }
    }

    public override string Tag => "frame-profiler";

    [NamedSetting("snapshot")]
    public FrameProfilerSnapshot? Snapshot
    {
        get => _snapshot;
        set
        {
            _snapshot = value;
            if (value is not null) ApplySnapshot(value);
        }
    }

    public void ApplySnapshot(FrameProfilerSnapshot snapshot)
    {
        _snapshot = snapshot;
        _headerLabel.Value = string.Create(CultureInfo.InvariantCulture,
            $"CPU {snapshot.FrameCpuMs:F2} ms | GPU {snapshot.FrameGpuMs:F2} ms | Total {snapshot.TotalMs:F2} ms | {snapshot.Fps:F0} fps");

        var usedMb = snapshot.VramUsedBytes / (1024.0 * 1024.0);
        var budgetMb = snapshot.VramBudgetBytes / (1024.0 * 1024.0);
        _countersLabel.Value = string.Create(CultureInfo.InvariantCulture,
            $"VRAM {usedMb:F0} / {budgetMb:F0} MB  |  Inst {snapshot.InstanceCount:N0}  |  Tris {snapshot.TriangleCount:N0}");

        // Update rolling 120-frame sparkline
        var history = snapshot.HistoryMs;
        var scaleMaxMs = 16.67;
        for (var i = 0; i < history.Count; i++)
            if (history[i] > scaleMaxMs) scaleMaxMs = history[i];

        var offset = MaxSparklineBars - Math.Min(history.Count, MaxSparklineBars);
        for (var i = 0; i < MaxSparklineBars; i++)
        {
            if (i < offset)
            {
                _sparkBars[i].Height = new LiteralOrComputable(2);
                _sparkPlanes[i].Color = SparkEmptyColor;
                continue;
            }
            var sample = history[i - offset];
            var h = Math.Clamp((float)(sample / scaleMaxMs) * (SparklineHeightPx - 2f), 2f, SparklineHeightPx - 2f);
            _sparkBars[i].Height = new LiteralOrComputable(h);
            _sparkPlanes[i].Color = sample <= 8.33 ? SparkFastColor : sample <= 16.67 ? SparkMidColor : SparkSlowColor;
        }

        // Update queue-colored per-pass timing rows (sorted descending by GPU ms)
        var passes = snapshot.Passes;
        var sorted = new List<GpuPassTiming>(passes.Count);
        for (var i = 0; i < passes.Count; i++) sorted.Add(passes[i]);
        sorted.Sort((a, b) => b.GpuMs.CompareTo(a.GpuMs));

        var barRefMs = Math.Max(snapshot.FrameGpuMs, 0.1);
        if (sorted.Count > 0 && sorted[0].GpuMs > barRefMs) barRefMs = sorted[0].GpuMs;

        var visibleCount = Math.Min(MaxPassRows, sorted.Count);
        for (var i = 0; i < MaxPassRows; i++)
        {
            if (i >= visibleCount)
            {
                _passRows[i].Visible = false;
                continue;
            }
            var p = sorted[i];
            _passRows[i].Visible = true;
            _passNameLabels[i].Value = p.Name.Length > 26 ? p.Name[..25] + "…" : p.Name;
            _passMsLabels[i].Value = string.Create(CultureInfo.InvariantCulture, $"{p.GpuMs,5:F2} ms");
            var w = Math.Clamp((float)(p.GpuMs / barRefMs) * MaxBarWidthPx, 2f, MaxBarWidthPx);
            _passBarPanels[i].Width = new LiteralOrComputable(w);
            _passBarPlanes[i].Color = QueueColor(p.Queue);
        }

        InvalidateLayout();
    }

    public static Vector4 QueueColor(GpuPassQueue queue) => queue switch
    {
        GpuPassQueue.AsyncCompute => AsyncComputeColor,
        GpuPassQueue.ParallelBatch => ParallelBatchColor,
        _ => GraphicsColor
    };

    private static FlexPanel BuildLegendChip(UIContext context, string text, Vector4 color)
    {
        var chip = new FlexPanel(context)
        {
            Direction = LayoutDirection.Horizontal,
            VerticalAlign = Align.Center,
            Spacing = 4,
            PointerEvents = PointerEvents.None
        };
        chip.AddChild(new Panel(context)
        {
            Width = new LiteralOrComputable(8),
            Height = new LiteralOrComputable(8),
            BorderRadius = 2,
            Background = new ColoredPlane { Color = color },
            PointerEvents = PointerEvents.None
        });
        chip.AddChild(new Label(context, text)
        {
            FontSizePx = 10f,
            Color = TextDim,
            PointerEvents = PointerEvents.None
        });
        return chip;
    }
}
