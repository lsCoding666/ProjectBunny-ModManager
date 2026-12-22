using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProjectBunny.Core.Services;

public sealed record CrashReportHistoryRecord(
    string UploadedAtUtc,
    string Trigger,
    bool Success,
    bool Deduplicated,
    string? ReportId,
    string? StorageKey,
    string CrashSignature,
    string DetectionSource,
    string? FaultModule,
    string? FaultModuleVersion,
    string Message);

public sealed class CrashReportHistoryService
{
    public const int MaxEntries = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private readonly object _gate = new();
    private readonly string _historyPath;

    public CrashReportHistoryService(string? customHistoryPath = null)
    {
        _historyPath = string.IsNullOrWhiteSpace(customHistoryPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DX12ModManager",
                "crash-report-history.json")
            : customHistoryPath;
    }

    public string HistoryPath => _historyPath;

    public event Action? HistoryChanged;

    public IReadOnlyList<CrashReportHistoryRecord> Load()
    {
        lock (_gate)
        {
            return LoadUnsafe();
        }
    }

    public void Append(CrashReportHistoryRecord record)
    {
        lock (_gate)
        {
            var items = LoadUnsafe();
            items.Insert(0, record);
            if (items.Count > MaxEntries)
            {
                items.RemoveRange(MaxEntries, items.Count - MaxEntries);
            }
            SaveUnsafe(items);
        }

        HistoryChanged?.Invoke();
    }

    public void Clear()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(_historyPath))
                {
                    File.Delete(_historyPath);
                }
            }
            catch
            {
                // Ignore delete errors on cleanup.
            }
        }

        HistoryChanged?.Invoke();
    }

    private List<CrashReportHistoryRecord> LoadUnsafe()
    {
        if (!File.Exists(_historyPath))
        {
            return [];
        }

        try
        {
            var json = File.ReadAllText(_historyPath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<CrashReportHistoryRecord>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveUnsafe(List<CrashReportHistoryRecord> items)
    {
        var dir = Path.GetDirectoryName(_historyPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = _historyPath + ".tmp";
        var json = JsonSerializer.Serialize(items, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _historyPath, overwrite: true);
    }
}
