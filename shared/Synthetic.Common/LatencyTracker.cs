namespace Synthetic.Common;

/// <summary>
/// Thread-safe sliding window percentile tracker (p50 / p95 / p99) for UI observability.
/// </summary>
public sealed class LatencyTracker(int capacity = 500)
{
    private readonly double[] _samples = new double[capacity];
    private int _index;
    private int _count;
    private readonly object _lock = new();

    public void Record(double durationMs)
    {
        lock (_lock)
        {
            _samples[_index] = durationMs;
            _index = (_index + 1) % _samples.Length;
            if (_count < _samples.Length) _count++;
        }
    }

    public LatencySnapshot GetSnapshot()
    {
        double[] copy;
        lock (_lock)
        {
            if (_count == 0) return new LatencySnapshot(0, 0, 0, 0, 0);
            copy = new double[_count];
            Array.Copy(_samples, copy, _count);
        }

        Array.Sort(copy);
        return new LatencySnapshot(
            Count: copy.Length,
            AvgMs: Math.Round(copy.Average(), 1),
            P50Ms: Math.Round(Percentile(copy, 50), 1),
            P95Ms: Math.Round(Percentile(copy, 95), 1),
            P99Ms: Math.Round(Percentile(copy, 99), 1));
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var rank = (p / 100.0) * (sorted.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        if (lower == upper) return sorted[lower];
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (rank - lower);
    }
}

public sealed record LatencySnapshot(int Count, double AvgMs, double P50Ms, double P95Ms, double P99Ms);
