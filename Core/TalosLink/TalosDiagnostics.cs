using System.Diagnostics;

namespace TalosDesk.TalosLink;

public sealed record TalosStageTiming(int Count, double P50Milliseconds, double P95Milliseconds, double P99Milliseconds);
public sealed record TalosPerformance(long Captured, long Sent, long Decoded, long Submitted, long RenderCallbacks,
    long ReplacedCaptures, long Bytes, int PendingFrames, int TargetFramesPerSecond,
    IReadOnlyDictionary<string, TalosStageTiming> Stages);

/// <summary>有界阶段采样；只计独立画面，不把刷新请求或 InvalidateVisual 当作上屏帧。</summary>
internal sealed class TalosDiagnostics
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<double>> _stages = [];
    public long Captured, Sent, Decoded, Submitted, RenderCallbacks, ReplacedCaptures, Bytes;
    public void Measure(string stage, long started)
    {
        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        lock (_gate)
        {
            if (!_stages.TryGetValue(stage, out var samples)) _stages[stage] = samples = new();
            if (samples.Count == 2048) samples.Dequeue(); samples.Enqueue(ms);
        }
    }
    public TalosPerformance Snapshot(int pending = 0, int target = 120)
    {
        lock (_gate)
        {
            var timings = new Dictionary<string, TalosStageTiming>();
            foreach (var (name, samples) in _stages)
            {
                var sorted = samples.Order().ToArray();
                double Percentile(double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
                if (sorted.Length != 0) timings[name] = new(sorted.Length, Percentile(0.5), Percentile(0.95), Percentile(0.99));
            }
            return new(Interlocked.Read(ref Captured), Interlocked.Read(ref Sent), Interlocked.Read(ref Decoded),
                Interlocked.Read(ref Submitted), Interlocked.Read(ref RenderCallbacks), Interlocked.Read(ref ReplacedCaptures),
                Interlocked.Read(ref Bytes), pending, target, timings);
        }
    }
}
