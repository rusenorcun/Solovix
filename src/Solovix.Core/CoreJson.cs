using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Models;
using Solovix.Core.Takeover;

namespace Solovix.Core;

/// <summary>
/// Every type Solovix writes or reads as JSON, generated at build time (no reflection), so the daemon
/// can be published as NativeAOT. The control pipe, the config files and the logs each use it with
/// their own options (names, enum values, indentation).
/// </summary>
[JsonSerializable(typeof(ErrorBody))]
[JsonSerializable(typeof(OkResult))]
[JsonSerializable(typeof(StatusDto))]
[JsonSerializable(typeof(List<ModelDto>))]
[JsonSerializable(typeof(List<LoadedModelDto>))]
[JsonSerializable(typeof(List<EngineDto>))]
[JsonSerializable(typeof(List<PinDto>))]
[JsonSerializable(typeof(List<BackendDto>))]
[JsonSerializable(typeof(BackendDto))]
[JsonSerializable(typeof(ConfigView))]
[JsonSerializable(typeof(ConfigOpsRequest))]
[JsonSerializable(typeof(ConfigOpsResult))]
[JsonSerializable(typeof(ModelRequest))]
[JsonSerializable(typeof(GamingRequest))]
[JsonSerializable(typeof(GamingState))]
[JsonSerializable(typeof(LogQuery))]
[JsonSerializable(typeof(DaemonInfo))]
[JsonSerializable(typeof(RequestLogEntry))]
[JsonSerializable(typeof(LifecycleLogEntry))]
[JsonSerializable(typeof(List<RequestLogEntry>))]
[JsonSerializable(typeof(List<LifecycleLogEntry>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(JsonElement))] // OkResult.Data as read back by the client
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(ConfigDocument))]
[JsonSerializable(typeof(EngineDocument))]
[JsonSerializable(typeof(PinsDocument))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(PortConflictInfo))]
[JsonSerializable(typeof(TakeoverPortMap))]
[JsonSerializable(typeof(TakeoverEngineStatus))]
[JsonSerializable(typeof(List<TakeoverEngineStatus>))]
[JsonSerializable(typeof(TakeoverPreview))]
[JsonSerializable(typeof(List<TakeoverPreview>))]
[JsonSerializable(typeof(TakeoverStepOutcome))]
[JsonSerializable(typeof(List<TakeoverStepOutcome>))]
[JsonSerializable(typeof(TakeoverOverviewDto))]
[JsonSerializable(typeof(TakeoverRequest))]
[JsonSerializable(typeof(TakeoverPreviewResponse))]
[JsonSerializable(typeof(TakeoverApplyResponse))]
[JsonSerializable(typeof(TakeoverState))]
[JsonSerializable(typeof(TakeoverEntry))]
[JsonSerializable(typeof(StrataPresetBackup))]
[JsonSerializable(typeof(ManualPortBackup))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;

public static class CoreJson
{
    /// <summary>Enum values as strings (the generic converters need no runtime code generation).</summary>
    internal static void AddEnumConverters(JsonSerializerOptions o, JsonNamingPolicy? naming, bool allowIntegerValues = true)
    {
        o.Converters.Add(new JsonStringEnumConverter<QueuePolicy>(naming, allowIntegerValues));
        o.Converters.Add(new JsonStringEnumConverter<MemoryEvictionPolicy>(naming, allowIntegerValues));
        o.Converters.Add(new JsonStringEnumConverter<UnknownModelSizePolicy>(naming, allowIntegerValues));
        o.Converters.Add(new JsonStringEnumConverter<EngineStartMode>(naming, allowIntegerValues));
        o.Converters.Add(new JsonStringEnumConverter<ModelResidency>(naming, allowIntegerValues));
        o.Converters.Add(new JsonStringEnumConverter<AppThemeMode>(naming, allowIntegerValues));
        o.Converters.Add(new JsonStringEnumConverter<TakeoverStatusKind>(naming, allowIntegerValues));
    }

    internal static IJsonTypeInfoResolver Resolver => CoreJsonContext.Default;

    public static string Serialize<T>(T value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(value, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));

    public static T? Deserialize<T>(string json, JsonSerializerOptions options)
        => JsonSerializer.Deserialize(json, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));

    public static ValueTask<T?> DeserializeAsync<T>(Stream json, JsonSerializerOptions options, CancellationToken ct)
        => JsonSerializer.DeserializeAsync(json, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)), ct);
}
