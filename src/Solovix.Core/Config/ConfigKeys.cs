using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Solovix.Core.Models;

namespace Solovix.Core.Config;

public sealed class ConfigOpException(string code, string message) : Exception(message)
{
    public const string NotFound = "not_found";
    public const string InvalidValue = "invalid_value";
    public const string InvalidOp = "invalid_op";

    public string Code { get; } = code;
}

public enum ConfigValueKind { Bool, Int, Long, Double, String, Enum, IntList, StringList }

/// <summary>One dotted config key (e.g. "queue.policy") with how to read and write it on AppSettings.</summary>
public sealed record ConfigKey(
    string Name,
    ConfigValueKind Kind,
    string Description,
    Func<AppSettings, JsonNode?> Get,
    Action<AppSettings, string> Set,
    IReadOnlyList<string>? Values = null);

/// <summary>The dotted keys used by `solovix config get|set`, the daemon and the GUI diff.</summary>
public static class ConfigKeys
{
    private static readonly string[] QueueValues = ["strict_fifo", "loaded_model_priority", "engine_affinity", "smallest_model_first"];
    private static readonly string[] EvictionValues = ["full_unload", "park_to_ram"];
    private static readonly string[] UnknownValues = ["use_estimate", "block_conservatively"];
    private static readonly string[] ThemeValues = ["system", "dark", "light"];

    public static IReadOnlyList<ConfigKey> All { get; } =
    [
        Str("gateway.host", "Address the gateway listens on.", s => s.Host, (s, v) => s.Host = v),
        Int("gateway.port", "Gateway port.", s => s.Port, (s, v) => s.Port = v),
        Dbl("gateway.refresh_sec", "Seconds between background engine rescans.", s => s.AutoRefreshSec, (s, v) => s.AutoRefreshSec = v),
        Dbl("gateway.unload_timeout_sec", "Seconds to wait for an unload.", s => s.UnloadTimeoutSec, (s, v) => s.UnloadTimeoutSec = v),
        Dbl("gateway.unload_settle_sec", "Seconds to wait after an unload.", s => s.UnloadSettleSec, (s, v) => s.UnloadSettleSec = v),
        Dbl("gateway.upstream_timeout_sec", "Longest an engine may take to answer.", s => s.UpstreamTimeoutSec, (s, v) => s.UpstreamTimeoutSec = v),
        Bool("gateway.tag_models", "Show models as 'name (engine)'.", s => s.TagModels, (s, v) => s.TagModels = v),
        new("gateway.ignore_ports", ConfigValueKind.IntList, "Ports engine discovery never probes.",
            s => new JsonArray(s.IgnorePorts.Select(p => (JsonNode?)p).ToArray()),
            (s, v) => s.IgnorePorts = ParseIntList(v)),
        new("gateway.allowed_origins", ConfigValueKind.StringList, "Browser origins allowed to call the gateway.",
            s => new JsonArray(s.AllowedOrigins.Select(p => (JsonNode?)p).ToArray()),
            (s, v) => s.AllowedOrigins = ParseStringList(v).Select(ConfigOps.NormalizeOrigin).ToList()),
        Bool("gateway.auto_sync_strata_presets", "Keep Strata engines in step with Strata's launch presets.", s => s.AutoSyncStrataPresets, (s, v) => s.AutoSyncStrataPresets = v),
        new("queue.policy", ConfigValueKind.Enum, "fifo | loaded | affinity | smallest",
            s => EnumValue(s.QueuePolicy), (s, v) => s.QueuePolicy = ParseQueuePolicy(v), QueueValues),
        Int("queue.max_skip", "How many times a request may be skipped.", s => s.MaxSkipCount, (s, v) => s.MaxSkipCount = v),
        new("memory.eviction", ConfigValueKind.Enum, "unload | park",
            s => EnumValue(s.EvictionPolicy), (s, v) => s.EvictionPolicy = ParseEviction(v), EvictionValues),
        Bool("memory.safe_parking", "Check RAM before parking a model.", s => s.SafeParkingEnabled, (s, v) => s.SafeParkingEnabled = v),
        Lng("memory.safety_margin_mb", "Memory kept free, in MB.", s => s.MemorySafetyMarginMb, (s, v) => s.MemorySafetyMarginMb = v),
        new("memory.unknown_size_policy", ConfigValueKind.Enum, "estimate | block",
            s => EnumValue(s.UnknownSizePolicy), (s, v) => s.UnknownSizePolicy = ParseUnknown(v), UnknownValues),
        Lng("memory.default_model_size_mb", "Size assumed for a model of unknown size, in MB.", s => s.DefaultModelSizeEstimateMb, (s, v) => s.DefaultModelSizeEstimateMb = v),
        Str("memory.ollama_park_keep_alive", "Ollama keep_alive used when parking, e.g. 30m.", s => s.OllamaParkKeepAlive, (s, v) => s.OllamaParkKeepAlive = v),
        Bool("gaming.enabled", "Reject all inference requests while on.", s => s.GamingModeEnabled, (s, v) => s.GamingModeEnabled = v),
        Int("logs.retention_days", "Days of log files to keep; 0 keeps them forever.", s => s.LogRetentionDays, (s, v) => s.LogRetentionDays = v),
        Bool("logs.prompt_preview", "Store a short preview of each prompt in the request log.", s => s.LogPromptPreview, (s, v) => s.LogPromptPreview = v),
        new("ui.language", ConfigValueKind.Enum, "tr | en", s => s.Language, (s, v) => s.Language = ParseLanguage(v), ["tr", "en"]),
        new("ui.theme", ConfigValueKind.Enum, "system | dark | light",
            s => EnumValue(s.Theme), (s, v) => s.Theme = ParseEnum<AppThemeMode>(v, "ui.theme"), ThemeValues),
        Bool("ui.minimize_to_tray", "Closing the window hides it to the tray.", s => s.MinimizeToTrayOnClose, (s, v) => s.MinimizeToTrayOnClose = v),
        Bool("ui.start_minimized", "Start the GUI in the tray.", s => s.StartMinimized, (s, v) => s.StartMinimized = v)
    ];

    public static ConfigKey? Find(string name)
        => All.FirstOrDefault(k => string.Equals(k.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static ConfigKey Require(string name)
        => Find(name) ?? throw new ConfigOpException(ConfigOpException.NotFound,
            $"Unknown config key '{name}'. Known keys: {string.Join(", ", All.Select(k => k.Name))}");

    public static JsonNode? Get(AppSettings s, string name) => Require(name).Get(s);

    /// <summary>Sets one key and checks the result against the same rules as the config files.</summary>
    public static void Set(AppSettings s, string name, string value)
    {
        var key = Require(name);
        var probe = s.Clone();
        try
        {
            key.Set(probe, value ?? string.Empty);
        }
        catch (ConfigOpException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or JsonException)
        {
            throw new ConfigOpException(ConfigOpException.InvalidValue, $"{key.Name}: '{value}' is not a valid {Describe(key)}.");
        }

        var errors = ConfigValidator.Validate(ConfigMapper.ToDocuments(probe).Config)
            .Where(e => e.StartsWith(key.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (errors.Count > 0) throw new ConfigOpException(ConfigOpException.InvalidValue, string.Join("; ", errors));

        key.Set(s, value ?? string.Empty);
    }

    private static string Describe(ConfigKey k) => k.Kind switch
    {
        ConfigValueKind.Bool => "true/false",
        ConfigValueKind.Int or ConfigValueKind.Long => "whole number",
        ConfigValueKind.Double => "number",
        ConfigValueKind.Enum => "value (" + string.Join(" | ", k.Values ?? []) + ")",
        ConfigValueKind.IntList => "comma separated list of ports",
        ConfigValueKind.StringList => "comma separated list",
        _ => "text"
    };

    public static string EnumValue<T>(T value) where T : struct, Enum
        => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    public static T ParseEnum<T>(string value, string key) where T : struct, Enum
    {
        var v = Canon(value);
        foreach (var e in Enum.GetValues<T>())
        {
            if (Canon(e.ToString()) == v) return e;
        }
        throw new ConfigOpException(ConfigOpException.InvalidValue,
            $"{key}: '{value}' is not one of {string.Join(", ", Enum.GetValues<T>().Select(x => EnumValue(x)))}.");
    }

    private static string Canon(string s) => new((s ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    public static QueuePolicy ParseQueuePolicy(string value) => Canon(value) switch
    {
        "fifo" or "strict" => QueuePolicy.StrictFifo,
        "loaded" or "loadedpriority" => QueuePolicy.LoadedModelPriority,
        "affinity" or "engine" => QueuePolicy.EngineAffinity,
        "smallest" or "smallestfirst" => QueuePolicy.SmallestModelFirst,
        _ => ParseEnum<QueuePolicy>(value, "queue.policy")
    };

    public static MemoryEvictionPolicy ParseEviction(string value) => Canon(value) switch
    {
        "unload" or "full" => MemoryEvictionPolicy.FullUnload,
        "park" or "ram" => MemoryEvictionPolicy.ParkToRam,
        _ => ParseEnum<MemoryEvictionPolicy>(value, "memory.eviction")
    };

    private static UnknownModelSizePolicy ParseUnknown(string value) => Canon(value) switch
    {
        "estimate" => UnknownModelSizePolicy.UseEstimate,
        "block" => UnknownModelSizePolicy.BlockConservatively,
        _ => ParseEnum<UnknownModelSizePolicy>(value, "memory.unknown_size_policy")
    };

    private static string ParseLanguage(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        return v is "tr" or "en" ? v : throw new ConfigOpException(ConfigOpException.InvalidValue, $"ui.language: '{value}' is not one of tr, en.");
    }

    public static bool ParseBool(string value) => value.Trim().ToLowerInvariant() switch
    {
        "true" or "on" or "yes" or "1" or "evet" or "açık" or "acik" => true,
        "false" or "off" or "no" or "0" or "hayır" or "hayir" or "kapalı" or "kapali" => false,
        _ => throw new FormatException()
    };

    private static List<string> ParseStringList(string value)
    {
        var t = value.Trim();
        if (t.StartsWith('['))
        {
            var arr = JsonNode.Parse(t) as JsonArray ?? throw new FormatException();
            return arr.Select(x => x is JsonValue v && v.TryGetValue<string>(out var str) ? str : x?.ToJsonString() ?? string.Empty)
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }
        return t.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    private static List<int> ParseIntList(string value)
        => ParseStringList(value).Select(x => int.Parse(x, NumberStyles.Integer, CultureInfo.InvariantCulture)).Distinct().ToList();

    private static ConfigKey Bool(string n, string d, Func<AppSettings, bool> g, Action<AppSettings, bool> s)
        => new(n, ConfigValueKind.Bool, d, x => g(x), (x, v) => s(x, ParseBool(v)));

    private static ConfigKey Int(string n, string d, Func<AppSettings, int> g, Action<AppSettings, int> s)
        => new(n, ConfigValueKind.Int, d, x => g(x), (x, v) => s(x, int.Parse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture)));

    private static ConfigKey Lng(string n, string d, Func<AppSettings, long> g, Action<AppSettings, long> s)
        => new(n, ConfigValueKind.Long, d, x => g(x), (x, v) => s(x, long.Parse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture)));

    private static ConfigKey Dbl(string n, string d, Func<AppSettings, double> g, Action<AppSettings, double> s)
        => new(n, ConfigValueKind.Double, d, x => g(x), (x, v) =>
        {
            var d2 = double.Parse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
            if (!double.IsFinite(d2)) throw new FormatException();
            s(x, d2);
        });

    private static ConfigKey Str(string n, string d, Func<AppSettings, string> g, Action<AppSettings, string> s)
        => new(n, ConfigValueKind.String, d, x => g(x), (x, v) =>
        {
            if (string.IsNullOrWhiteSpace(v)) throw new ConfigOpException(ConfigOpException.InvalidValue, $"{n}: must not be empty.");
            s(x, v.Trim());
        });
}
