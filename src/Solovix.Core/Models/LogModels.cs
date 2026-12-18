namespace Solovix.Core.Models;

public sealed record RequestLogEntry(
    DateTimeOffset TimestampUtc,
    long ReqId,
    string ClientIp,
    string ClientApp,
    string Method,
    string Path,
    string RequestedModel,
    string? ResolvedModel,
    string? Engine,
    string RequestSummary,
    QueuePolicy QueuePolicy,
    bool WasPrioritized,
    long QueueWaitMs,
    long DurationMs,
    int HttpStatus,
    string Outcome,
    string? ErrorMessage = null);

public sealed record LifecycleLogEntry(
    DateTimeOffset TimestampUtc,
    string Category,
    string EventType,
    string? Engine,
    string? Model,
    string? Residency,
    double? VramUsedMb,
    double? RamAvailableMb,
    string Details)
{
    /// <summary>An entry stamped now, with the memory state taken from <paramref name="memory"/>.</summary>
    public static LifecycleLogEntry Now(MemorySnapshot memory, string category, string eventType, string details,
        string? engine = null, string? model = null, string? residency = null)
        => new(DateTimeOffset.UtcNow, category, eventType, engine, model, residency,
            memory.HasGpu ? memory.UsedVramBytes / (1024.0 * 1024.0) : null,
            memory.AvailableRamBytes / (1024.0 * 1024.0),
            details);
}
