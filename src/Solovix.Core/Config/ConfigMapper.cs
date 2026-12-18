using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Solovix.Core.Models;

namespace Solovix.Core.Config;

/// <summary>Converts between the in-memory <see cref="AppSettings"/> and the split config files.</summary>
public static class ConfigMapper
{
    public const string ConfigSchemaRef = "./schema/config.schema.json";
    public const string PinsSchemaRef = "./schema/pins.schema.json";
    public const string EngineSchemaRef = "../schema/engine.schema.json";

    /// <summary>snake_case names and enum values, strict about unknown keys and nulls.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = true,
            IndentSize = 2,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = CoreJson.Resolver
        };
        CoreJson.AddEnumConverters(o, JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false);
        o.MakeReadOnly();
        return o;
    }

    /// <summary>Replaces characters a file name cannot carry, so every engine id maps to one file.</summary>
    public static string SafeEngineId(string? id)
    {
        if (ConfigPaths.IsValidEngineId(id)) return id!;
        var chars = (id ?? string.Empty).Trim()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-')
            .ToArray();
        var safe = new string(chars).TrimStart('.');
        if (safe.Length > 100) safe = safe[..100];
        return ConfigPaths.IsValidEngineId(safe) ? safe : Guid.NewGuid().ToString("N");
    }

    public static (ConfigDocument Config, IReadOnlyList<(string Id, EngineDocument Doc)> Engines, PinsDocument Pins) ToDocuments(AppSettings s)
    {
        var config = new ConfigDocument
        {
            Schema = ConfigSchemaRef,
            Gateway = new GatewaySection
            {
                Host = s.Host,
                Port = s.Port,
                RefreshSec = s.AutoRefreshSec,
                UnloadTimeoutSec = s.UnloadTimeoutSec,
                UnloadSettleSec = s.UnloadSettleSec,
                UpstreamTimeoutSec = s.UpstreamTimeoutSec,
                TagModels = s.TagModels,
                IgnorePorts = [.. s.IgnorePorts],
                AllowedOrigins = [.. s.AllowedOrigins],
                AutoSyncStrataPresets = s.AutoSyncStrataPresets
            },
            Queue = new QueueSection { Policy = s.QueuePolicy, MaxSkip = s.MaxSkipCount },
            Memory = new MemorySection
            {
                Eviction = s.EvictionPolicy,
                SafeParking = s.SafeParkingEnabled,
                SafetyMarginMb = s.MemorySafetyMarginMb,
                UnknownSizePolicy = s.UnknownSizePolicy,
                DefaultModelSizeMb = s.DefaultModelSizeEstimateMb,
                OllamaParkKeepAlive = s.OllamaParkKeepAlive
            },
            Gaming = new GamingSection { Enabled = s.GamingModeEnabled },
            Logs = new LogsSection { RetentionDays = s.LogRetentionDays, PromptPreview = s.LogPromptPreview },
            Ui = new UiSection
            {
                Language = s.Language,
                Theme = s.Theme,
                MinimizeToTray = s.MinimizeToTrayOnClose,
                StartMinimized = s.StartMinimized
            }
        };

        var engines = s.ManualEngines
            .Select(e => (Id: SafeEngineId(e.Id), Doc: ToDocument(e)))
            .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pins = new PinsDocument
        {
            Schema = PinsSchemaRef,
            Pins = s.PinnedListeners.Select(ToDocument).ToList()
        };

        return (config, engines, pins);
    }

    public static EngineDocument ToDocument(ManualEngineConfig e) => new()
    {
        Schema = EngineSchemaRef,
        Name = e.Name,
        Type = e.EngineType,
        Host = e.Host,
        Port = e.Port,
        Enabled = e.Enabled,
        Models = [.. e.ManualModels],
        EstimatedSizeMb = e.EstimatedModelSizeMb,
        AutoStart = e.AutoStartEnabled,
        StartMode = e.StartMode,
        StartCommand = e.StartCommand,
        StartArguments = e.StartArguments,
        WorkingDirectory = e.WorkingDirectory,
        ServiceName = e.WindowsServiceName,
        StartupTimeoutSec = e.StartupTimeoutSec,
        RestoreAfterRequest = e.RestoreAfterRequest,
        IdleStopDelaySec = e.IdleStopDelaySec
    };

    public static ManualEngineConfig FromDocument(string id, EngineDocument d) => new()
    {
        Id = id,
        Name = d.Name,
        EngineType = d.Type,
        Host = d.Host,
        Port = d.Port,
        Enabled = d.Enabled,
        ManualModels = [.. d.Models],
        EstimatedModelSizeMb = d.EstimatedSizeMb,
        AutoStartEnabled = d.AutoStart,
        StartMode = d.StartMode,
        StartCommand = d.StartCommand,
        StartArguments = d.StartArguments,
        WorkingDirectory = d.WorkingDirectory,
        WindowsServiceName = d.ServiceName,
        StartupTimeoutSec = d.StartupTimeoutSec,
        RestoreAfterRequest = d.RestoreAfterRequest,
        IdleStopDelaySec = d.IdleStopDelaySec
    };

    public static PinDocument ToDocument(PinnedListenerConfig p) => new()
    {
        Name = p.Name,
        Port = p.Port,
        TargetHost = p.TargetHost,
        TargetPort = p.TargetPort,
        Enabled = p.Enabled
    };

    public static PinnedListenerConfig FromDocument(PinDocument p) => new()
    {
        Name = p.Name,
        Port = p.Port,
        TargetHost = p.TargetHost,
        TargetPort = p.TargetPort,
        Enabled = p.Enabled
    };

    public static AppSettings FromDocuments(ConfigDocument c, IEnumerable<(string Id, EngineDocument Doc)> engines, PinsDocument pins)
    {
        return new AppSettings
        {
            Host = c.Gateway.Host,
            Port = c.Gateway.Port,
            AutoRefreshSec = c.Gateway.RefreshSec,
            UnloadTimeoutSec = c.Gateway.UnloadTimeoutSec,
            UnloadSettleSec = c.Gateway.UnloadSettleSec,
            UpstreamTimeoutSec = c.Gateway.UpstreamTimeoutSec,
            TagModels = c.Gateway.TagModels,
            IgnorePorts = [.. c.Gateway.IgnorePorts],
            AllowedOrigins = [.. c.Gateway.AllowedOrigins],
            AutoSyncStrataPresets = c.Gateway.AutoSyncStrataPresets,
            QueuePolicy = c.Queue.Policy,
            MaxSkipCount = c.Queue.MaxSkip,
            EvictionPolicy = c.Memory.Eviction,
            SafeParkingEnabled = c.Memory.SafeParking,
            MemorySafetyMarginMb = c.Memory.SafetyMarginMb,
            UnknownSizePolicy = c.Memory.UnknownSizePolicy,
            DefaultModelSizeEstimateMb = c.Memory.DefaultModelSizeMb,
            OllamaParkKeepAlive = c.Memory.OllamaParkKeepAlive,
            GamingModeEnabled = c.Gaming.Enabled,
            LogRetentionDays = c.Logs.RetentionDays,
            LogPromptPreview = c.Logs.PromptPreview,
            Language = c.Ui.Language,
            Theme = c.Ui.Theme,
            MinimizeToTrayOnClose = c.Ui.MinimizeToTray,
            StartMinimized = c.Ui.StartMinimized,
            ManualEngines = engines
                .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .Select(e => FromDocument(e.Id, e.Doc))
                .ToList(),
            PinnedListeners = pins.Pins.Select(FromDocument).ToList()
        };
    }
}
