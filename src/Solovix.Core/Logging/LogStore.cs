using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Solovix.Core.Models;

namespace Solovix.Core.Logging;

public sealed class LogStore
{
    private static readonly JsonSerializerOptions JsonOpts = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var o = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, TypeInfoResolver = CoreJson.Resolver };
        CoreJson.AddEnumConverters(o, naming: null);
        return o;
    }

    private const int MaxInMemoryEntries = 2000;

    // JSON Lines readers (jq, pandas, ...) choke on a byte order mark, which Encoding.UTF8 writes.
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly int _retentionDays;
    private DateOnly _lastPruneDay;

    private readonly object _reqGate = new();
    private readonly object _lifeGate = new();
    private readonly List<RequestLogEntry> _requests = [];
    private readonly List<LifecycleLogEntry> _lifecycle = [];

    public string LogDirectory { get; }

    public event Action<RequestLogEntry>? RequestLogged;
    public event Action<LifecycleLogEntry>? LifecycleLogged;

    /// <param name="retentionDays">Daily log files older than this are deleted; 0 keeps them forever.</param>
    public LogStore(string? logDirectory = null, int retentionDays = 30)
    {
        LogDirectory = logDirectory ?? Path.Combine(SettingsStore.GetDefaultDataDirectory(), "logs");
        _retentionDays = Math.Max(0, retentionDays);
        Directory.CreateDirectory(LogDirectory);
        PruneOldFiles();
        LoadRecentFromDisk();
    }

    /// <summary>Deletes requests-/lifecycle- files whose date is past the retention window. Runs once a day.</summary>
    private void PruneOldFiles()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_retentionDays == 0 || _lastPruneDay == today) return;
        _lastPruneDay = today;

        var cutoff = today.AddDays(-_retentionDays);
        try
        {
            foreach (var file in Directory.EnumerateFiles(LogDirectory, "*.jsonl"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var dash = name.IndexOf('-');
                if (dash < 0) continue;
                var prefix = name[..dash];
                if (prefix is not ("requests" or "lifecycle")) continue;
                if (DateOnly.TryParseExact(name[(dash + 1)..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) &&
                    day < cutoff)
                {
                    try { File.Delete(file); } catch { /* locked by a viewer: try again tomorrow */ }
                }
            }
        }
        catch
        {
            // Never fail logging because of cleanup.
        }
    }

    public void LogRequest(RequestLogEntry entry)
    {
        var line = CoreJson.Serialize(entry, JsonOpts);
        var path = Path.Combine(LogDirectory, $"requests-{entry.TimestampUtc.LocalDateTime:yyyy-MM-dd}.jsonl");

        lock (_reqGate)
        {
            _requests.Add(entry);
            if (_requests.Count > MaxInMemoryEntries)
            {
                _requests.RemoveRange(0, _requests.Count - MaxInMemoryEntries);
            }
            PruneOldFiles();
            File.AppendAllText(path, line + Environment.NewLine, Utf8NoBom);
        }

        RequestLogged?.Invoke(entry);
    }

    public void LogLifecycle(LifecycleLogEntry entry)
    {
        var line = CoreJson.Serialize(entry, JsonOpts);
        var path = Path.Combine(LogDirectory, $"lifecycle-{entry.TimestampUtc.LocalDateTime:yyyy-MM-dd}.jsonl");

        lock (_lifeGate)
        {
            _lifecycle.Add(entry);
            if (_lifecycle.Count > MaxInMemoryEntries)
            {
                _lifecycle.RemoveRange(0, _lifecycle.Count - MaxInMemoryEntries);
            }
            PruneOldFiles();
            File.AppendAllText(path, line + Environment.NewLine, Utf8NoBom);
        }

        LifecycleLogged?.Invoke(entry);
    }

    public IReadOnlyList<RequestLogEntry> GetRecentRequests(int maxCount = 500)
    {
        lock (_reqGate)
        {
            return _requests
                .OrderByDescending(x => x.TimestampUtc)
                .Take(maxCount)
                .ToList();
        }
    }

    public IReadOnlyList<LifecycleLogEntry> GetRecentLifecycle(int maxCount = 500)
    {
        lock (_lifeGate)
        {
            return _lifecycle
                .OrderByDescending(x => x.TimestampUtc)
                .Take(maxCount)
                .ToList();
        }
    }

    public string ExportRequestsCsv(IEnumerable<RequestLogEntry>? items = null) => ToRequestsCsv(items ?? GetRecentRequests(2000));

    public static string ToRequestsCsv(IEnumerable<RequestLogEntry> items)
    {
        var rows = items.ToList();
        var sb = new StringBuilder();
        sb.AppendLine("TimestampLocal,ReqId,ClientIp,ClientApp,Method,Path,RequestedModel,ResolvedModel,Engine,QueuePolicy,WasPrioritized,QueueWaitMs,DurationMs,HttpStatus,Outcome,RequestSummary,ErrorMessage");
        foreach (var r in rows)
        {
            sb.AppendLine(string.Join(",",
                Csv(r.TimestampUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)),
                r.ReqId.ToString(CultureInfo.InvariantCulture),
                Csv(r.ClientIp),
                Csv(r.ClientApp),
                Csv(r.Method),
                Csv(r.Path),
                Csv(r.RequestedModel),
                Csv(r.ResolvedModel),
                Csv(r.Engine),
                Csv(r.QueuePolicy.ToString()),
                r.WasPrioritized ? "true" : "false",
                r.QueueWaitMs.ToString(CultureInfo.InvariantCulture),
                r.DurationMs.ToString(CultureInfo.InvariantCulture),
                r.HttpStatus.ToString(CultureInfo.InvariantCulture),
                Csv(r.Outcome),
                Csv(r.RequestSummary),
                Csv(r.ErrorMessage)));
        }
        return sb.ToString();
    }

    public string ExportLifecycleCsv(IEnumerable<LifecycleLogEntry>? items = null) => ToLifecycleCsv(items ?? GetRecentLifecycle(2000));

    public static string ToLifecycleCsv(IEnumerable<LifecycleLogEntry> items)
    {
        var rows = items.ToList();
        var sb = new StringBuilder();
        sb.AppendLine("TimestampLocal,Category,EventType,Engine,Model,Residency,VramUsedMb,RamAvailableMb,Details");
        foreach (var l in rows)
        {
            sb.AppendLine(string.Join(",",
                Csv(l.TimestampUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)),
                Csv(l.Category),
                Csv(l.EventType),
                Csv(l.Engine),
                Csv(l.Model),
                Csv(l.Residency),
                l.VramUsedMb?.ToString("F0", CultureInfo.InvariantCulture) ?? "",
                l.RamAvailableMb?.ToString("F0", CultureInfo.InvariantCulture) ?? "",
                Csv(l.Details)));
        }
        return sb.ToString();
    }

    private static string Csv(string? value)
    {
        var v = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
        return $"\"{v.Replace("\"", "\"\"")}\"";
    }

    private void LoadRecentFromDisk()
    {
        try
        {
            foreach (var file in Directory.GetFiles(LogDirectory, "requests-*.jsonl").OrderByDescending(f => f).Take(3).Reverse())
            {
                foreach (var line in File.ReadLines(file))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var entry = CoreJson.Deserialize<RequestLogEntry>(line, JsonOpts);
                        if (entry is not null) _requests.Add(entry);
                    }
                    catch { }
                }
            }
            if (_requests.Count > MaxInMemoryEntries)
                _requests.RemoveRange(0, _requests.Count - MaxInMemoryEntries);

            foreach (var file in Directory.GetFiles(LogDirectory, "lifecycle-*.jsonl").OrderByDescending(f => f).Take(3).Reverse())
            {
                foreach (var line in File.ReadLines(file))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var entry = CoreJson.Deserialize<LifecycleLogEntry>(line, JsonOpts);
                        if (entry is not null) _lifecycle.Add(entry);
                    }
                    catch { }
                }
            }
            if (_lifecycle.Count > MaxInMemoryEntries)
                _lifecycle.RemoveRange(0, _lifecycle.Count - MaxInMemoryEntries);
        }
        catch
        {
            // Ignore startup read errors
        }
    }
}
