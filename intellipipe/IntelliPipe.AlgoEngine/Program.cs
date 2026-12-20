using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using IntelliPipe.Contracts;
using Synthetic.Common;

var builder = ServiceBootstrap.CreateBuilder(
    args,
    system: "intellipipe",
    serviceName: "intellipipe-algo-engine",
    description: "Synthetic CPU/Memory compute engine; simulates memory leak (bounded RSS growth) and CPU throttling",
    defaultPort: 4202);

builder.Services.AddSingleton(new FaultRegistry("intellipipe"));
builder.Services.AddSingleton<MemoryLeakSimulator>();

var app = builder.Build();
app.ConfigureApp("intellipipe", "intellipipe-algo-engine");

app.MapPost("/internal/faults", (List<ActiveFault> snapshot, FaultRegistry faults, MemoryLeakSimulator leak) =>
{
    faults.ReplaceFromSnapshot(snapshot);
    if (!faults.IsActive("memory_cpu_spike"))
        leak.Release();
    return Results.Ok(new { synced = snapshot.Count });
});

app.MapGet("/metrics", (MemoryLeakSimulator leak) =>
{
    using var proc = Process.GetCurrentProcess();
    return Results.Ok(new
    {
        rssMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
        leakedMb = leak.LeakedMb,
        gcHeapMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1),
    });
});

app.MapPost("/compute", (PipelineRequest req, FaultRegistry faults, MemoryLeakSimulator leak, StructuredLogger log) =>
{
    var sw = Stopwatch.StartNew();
    var isLarge = string.Equals(req.Size, "large", StringComparison.OrdinalIgnoreCase);
    var iterations = isLarge ? 3500 : 700;
    string? faultNote = null;

    if (faults.IsActive("memory_cpu_spike", req.TenantId, req.Region))
    {
        var allocatedMb = leak.LeakStepMb(isLarge ? 16 : 8, maxTotalMb: 256);
        iterations *= 12; // CPU spike / throttling
        faultNote = $"memory_cpu_spike (retained={allocatedMb}MB)";
        log.Warn($"ALGO_RESOURCE_SPIKE retainedMb={allocatedMb} iterations={iterations} size={req.Size}",
            tenantId: req.TenantId, region: req.Region,
            extra: new() { ["leakedMb"] = allocatedMb, ["size"] = req.Size });
    }

    // Synthetic CPU-bound hashing loop
    var buffer = Encoding.UTF8.GetBytes($"{req.TenantId}:{req.IdempotencyKey}:{req.Size}");
    for (var i = 0; i < iterations; i++)
        buffer = SHA256.HashData(buffer);

    sw.Stop();
    using var proc = Process.GetCurrentProcess();
    var rssMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);

    log.Info($"ALGO_COMPUTED size={req.Size} durationMs={sw.ElapsedMilliseconds} rssMb={rssMb}",
        tenantId: req.TenantId, region: req.Region,
        extra: new() { ["durationMs"] = sw.ElapsedMilliseconds, ["rssMb"] = rssMb });

    return Results.Ok(new AlgoResult(
        ScoreHash: Convert.ToHexString(buffer)[..16].ToLowerInvariant(),
        DurationMs: Math.Round(sw.Elapsed.TotalMilliseconds, 1),
        MemoryMb: rssMb,
        CpuEstimatePct: faultNote is not null ? 92.5 : isLarge ? 38.0 : 14.0,
        FaultNote: faultNote));
});

app.Run();

sealed class MemoryLeakSimulator
{
    private readonly List<byte[]> _retained = new();
    private readonly object _lock = new();
    private int _totalMb;

    public int LeakedMb => Volatile.Read(ref _totalMb);

    public int LeakStepMb(int stepMb, int maxTotalMb)
    {
        lock (_lock)
        {
            if (_totalMb < maxTotalMb)
            {
                var chunk = new byte[stepMb * 1024 * 1024];
                // Touch pages so OS commits RSS
                for (var i = 0; i < chunk.Length; i += 4096) chunk[i] = 1;
                _retained.Add(chunk);
                _totalMb += stepMb;
            }
            return _totalMb;
        }
    }

    public void Release()
    {
        lock (_lock)
        {
            if (_retained.Count == 0) return;
            _retained.Clear();
            _totalMb = 0;
        }
        GC.Collect(2, GCCollectionMode.Forced, blocking: false);
    }
}
