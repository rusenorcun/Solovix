using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Solovix.Core.Config;
using Solovix.Core.Models;

namespace Solovix.Core.Control;

/// <summary>JSON used on the control pipe and by `solovix --json`: snake_case names and enum values.</summary>
public static class ControlJson
{
    public static JsonSerializerOptions Options { get; } = Create(indented: false);
    public static JsonSerializerOptions Indented { get; } = Create(indented: true);

    private static JsonSerializerOptions Create(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = indented,
            IndentSize = 2,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = CoreJson.Resolver
        };
        CoreJson.AddEnumConverters(o, JsonNamingPolicy.SnakeCaseLower);
        o.MakeReadOnly();
        return o;
    }
}

public static class ControlPipe
{
    /// <summary>One pipe per Windows user: \\.\pipe\solovix-control-&lt;SID&gt;.</summary>
    public static string DefaultName
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return "solovix-control-" + (id.User?.Value ?? Environment.UserName);
        }
    }

    /// <summary>
    /// One daemon per pipe on the whole machine: a daemon the boot task started (session 0) and one started
    /// after sign-in see the same lock. The default pipe name already holds the user's SID.
    /// </summary>
    public static string MutexNameFor(string pipeName) => @"Global\Solovix.Daemon." + pipeName;

    public static string DefaultMutexName => MutexNameFor(DefaultName);
}

public sealed record ErrorBody(ErrorDetail Error);
public sealed record ErrorDetail(string Code, string Message, IReadOnlyList<string>? Candidates = null);

public sealed record OkResult(bool Ok, string? Message = null, object? Data = null);

public sealed record DaemonDto(int Pid, string Version, DateTimeOffset StartedAt, string Pipe, string ConfigDir);
public sealed record GatewayDto(bool Running, string Host, int Port, string Url, string? Error);
public sealed record MemoryDto(double TotalRamMb, double AvailableRamMb, double TotalVramMb, double AvailableVramMb, double UsedVramMb, string Gpu, bool HasGpu);
public sealed record RequestDto(long ReqId, string Model, string Engine, string Target, string Client, bool Prioritized, int SkipCount);
public sealed record LoadedModelDto(string Model, string Id, string Engine, int Port, string Residency, double? SizeMb, double? VramMb, string TargetKey);
/// <summary>Key: the id `engines/{id}/test` accepts for a discovered engine.</summary>
public sealed record BackendDto(string Engine, string Host, int Port, bool Online, bool Manual, string? ManualId, IReadOnlyList<string> Models, string? Key = null);
public sealed record PinDto(string Name, int Port, string Target, bool Enabled, bool Listening, string? Error);
public sealed record ConfigErrorDto(string File, string Message);

public sealed record StatusDto(
    DaemonDto Daemon,
    GatewayDto Gateway,
    bool GamingMode,
    string QueuePolicy,
    string EvictionPolicy,
    bool SafeParking,
    MemoryDto Memory,
    RequestDto? Active,
    IReadOnlyList<RequestDto> Queue,
    IReadOnlyList<LoadedModelDto> Loaded,
    IReadOnlyList<BackendDto> Backends,
    IReadOnlyList<PinDto> Pins,
    IReadOnlyList<ConfigErrorDto> ConfigErrors);

public sealed record ModelDto(string Id, string RawId, string Engine, string Host, int Port, bool Online, bool AutoStart, double? SizeMb);

public sealed record EngineDto(
    string Id,
    string Name,
    string Type,
    string Host,
    int Port,
    bool Manual,
    bool Enabled,
    bool Online,
    bool ManagedRunning,
    bool AutoStart,
    IReadOnlyList<string> Models);

public sealed record ModelRequest(string? Model = null, bool All = false);
public sealed record GamingRequest(bool Enabled);
public sealed record GamingState(bool GamingMode);

public sealed record LogQuery(int Tail = 50, DateTimeOffset? Since = null, string? Filter = null, string? Outcome = null);

/// <summary>The settings as the files hold them, plus any file errors.</summary>
public sealed class ConfigView
{
    public string Directory { get; set; } = string.Empty;
    public ConfigDocument Config { get; set; } = new();
    public SortedDictionary<string, EngineDocument> Engines { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public PinsDocument Pins { get; set; } = new();
    public List<ConfigErrorDto> Errors { get; set; } = [];

    public static ConfigView From(AppSettings s, IEnumerable<ConfigFileError> errors, ConfigPaths paths)
    {
        var docs = ConfigMapper.ToDocuments(s);
        var view = new ConfigView
        {
            Directory = paths.DataDirectory,
            Config = docs.Config,
            Pins = docs.Pins,
            Errors = errors.Select(e => new ConfigErrorDto(e.File, e.Message)).ToList()
        };
        foreach (var (id, doc) in docs.Engines) view.Engines[id] = doc;
        return view;
    }

    public AppSettings ToSettings()
        => ConfigMapper.FromDocuments(Config, Engines.Select(kv => (kv.Key, kv.Value)), Pins);
}

public sealed record ConfigOpsRequest(List<ConfigOp> Ops);
public sealed record ConfigOpsResult(bool Changed, ConfigView Settings);
