using System.Diagnostics;

namespace Moculi.Internal;

/// <summary>
/// CPU and memory for heartbeats, as the Moculi SKILL defines them: CPU is this process's CPU time
/// since the last sample over the wall time, as a percent of one core (may pass 100); memory is the
/// resident set in MB. No CPU on the first sample, when there is nothing to compare with.
/// </summary>
internal sealed class ProcessSampler
{
    private TimeSpan _lastCpu;
    private long _lastTicks;
    private bool _hasSample;

    public (double? CpuPercent, double? MemoryMb) Sample()
    {
        double? cpu = null, memory = null;
        try
        {
            using var process = Process.GetCurrentProcess();
            var cpuTime = process.TotalProcessorTime;
            long now = Stopwatch.GetTimestamp();
            if (_hasSample)
            {
                double wall = Stopwatch.GetElapsedTime(_lastTicks, now).TotalMilliseconds;
                if (wall > 0) cpu = Math.Round(Math.Max(0, (cpuTime - _lastCpu).TotalMilliseconds) / wall * 100, 1);
            }
            _lastCpu = cpuTime;
            _lastTicks = now;
            _hasSample = true;
            // The working set is the resident memory on Linux (VmRSS) and Windows alike.
            memory = Math.Round(process.WorkingSet64 / (1024.0 * 1024.0), 1);
        }
        catch (Exception e) when (e is InvalidOperationException or PlatformNotSupportedException or NotSupportedException)
        {
            // Some sandboxes hide process counters: leave the fields out rather than send 0.
        }
        return (cpu, memory);
    }
}
