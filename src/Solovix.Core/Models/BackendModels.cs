using System.Text.Json.Nodes;

namespace Solovix.Core.Models;

public sealed record ModelDescriptor(
    string Id,
    string OwnedBy,
    long? SizeBytes = null,
    JsonObject? RawJson = null);

public sealed record BackendInfo(
    string Engine,
    string Host,
    int Port,
    bool IsManual,
    string? ManualConfigId,
    bool IsOnline,
    IReadOnlyList<ModelDescriptor> Models)
{
    public string Key => $"{Engine}:{Port}";
    public string BaseUrl => $"http://{Host}:{Port}";
}

public sealed record LoadedModelInfo(
    string TargetKey,
    BackendInfo Backend,
    string ModelName,
    ModelResidency Residency = ModelResidency.Vram,
    long? SizeBytes = null,
    long? VramBytes = null);

public sealed record MemorySnapshot(
    long TotalRamBytes,
    long AvailableRamBytes,
    long TotalVramBytes,
    long AvailableVramBytes,
    long UsedVramBytes,
    string GpuName,
    bool HasGpu,
    DateTimeOffset SampledAt);

public sealed record SafeParkDecision(
    bool Allowed,
    long LoadedTotalBytes,
    long IncomingBytes,
    long RequiredTotalBytes,
    long AvailableTotalBytes,
    long SafetyMarginBytes,
    long AvailableRamBytes,
    long AvailableVramBytes,
    string Reason);

public enum ParkOutcome
{
    ParkedInRam = 0,
    FellBackToUnload = 1,
    Failed = 2
}
