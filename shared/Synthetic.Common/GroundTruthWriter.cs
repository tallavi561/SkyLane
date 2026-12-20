using System.Text.Json;
using System.Text.Json.Serialization;

namespace Synthetic.Common;

/// <summary>
/// Writes Ground Truth incident events to a separate JSONL file outside the monitoring log stream.
/// Allows automated calculation of Detection Time and Root Cause Accuracy.
/// </summary>
public sealed class GroundTruthWriter
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly List<GroundTruthRecord> _recent = new();
    private const int MaxRecent = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public GroundTruthWriter(string system, string? explicitPath = null)
    {
        _filePath = explicitPath
            ?? Environment.GetEnvironmentVariable("GROUND_TRUTH_PATH")
            ?? ResolveDefaultPath(system);

        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
    }

    public string FilePath => _filePath;

    public void Record(GroundTruthRecord record)
    {
        var line = JsonSerializer.Serialize(record, JsonOptions) + Environment.NewLine;
        lock (_lock)
        {
            File.AppendAllText(_filePath, line);
            _recent.Add(record);
            if (_recent.Count > MaxRecent)
                _recent.RemoveAt(0);
        }
    }

    public IReadOnlyList<GroundTruthRecord> GetRecent(int take = 50)
    {
        lock (_lock)
        {
            return _recent.TakeLast(take).Reverse().ToList();
        }
    }

    private static string ResolveDefaultPath(string system)
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SyntheticMonitoring.sln")) ||
                Directory.Exists(Path.Combine(dir.FullName, "ground-truth")))
            {
                return Path.Combine(dir.FullName, "ground-truth", $"{system}.jsonl");
            }
            dir = dir.Parent;
        }
        return Path.Combine(Directory.GetCurrentDirectory(), "ground-truth", $"{system}.jsonl");
    }
}
