using Solovix.Core.Control;
using Solovix.Core.Engines;

namespace Solovix.Core.Connections;

public enum ClientState { NotInstalled, NotConnected, Connected, OtherAddress }

public enum ClientAction { Connect, Disconnect, Reset }

/// <summary>
/// Where the tools keep their settings. The real locations by default; SOLOVIX_CLIENT_HOME (or a test)
/// points everything at another folder, and then the tools' own variables (CLAUDE_CONFIG_DIR, CODEX_HOME,
/// OPENCODE_CONFIG) and PATH are ignored so nothing outside that folder is read or written.
/// </summary>
public sealed record ClientPaths(string Home, string AppData, IReadOnlyList<string> PathDirs, IReadOnlyDictionary<string, string> Variables)
{
    private static readonly string[] ToolVariables = ["CLAUDE_CONFIG_DIR", "CODEX_HOME", "OPENCODE_CONFIG"];

    public static ClientPaths ForHome(string home)
        => new(home, Path.Combine(home, "AppData", "Roaming"), [], new Dictionary<string, string>());

    public static ClientPaths FromEnvironment()
    {
        var over = Environment.GetEnvironmentVariable("SOLOVIX_CLIENT_HOME");
        if (!string.IsNullOrWhiteSpace(over)) return ForHome(over);
        var vars = ToolVariables
            .Select(n => (Name: n, Value: Environment.GetEnvironmentVariable(n)))
            .Where(v => !string.IsNullOrWhiteSpace(v.Value))
            .ToDictionary(v => v.Name, v => v.Value!);
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new ClientPaths(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            pathDirs, vars);
    }

    public string? Variable(string name) => Variables.TryGetValue(name, out var v) ? v : null;

    public bool OnPath(params string[] exeNames)
        => PathDirs.Any(d => exeNames.Any(e => File.Exists(Path.Combine(d, e))));
}

/// <summary>One engine's models inside a grouped tool (VS Code, opencode).</summary>
public sealed record EngineGroup(string? EngineKey, string ProviderKey, string GroupName, IReadOnlyList<string> Models);

/// <summary>The Solovix gateway a tool is pointed at, and the model names it may use.</summary>
public sealed record GatewayTarget(int Port, IReadOnlyList<string> Models, string? Model = null, IReadOnlyDictionary<string, string>? Engines = null)
{
    /// <summary>Lowercase engine key for a model ("ollama", "strata", ...), or null if unknown.</summary>
    public string? EngineKey(string model)
    {
        if (Engines?.GetValueOrDefault(model) is { Length: > 0 } engine) return ProviderGroups.Key(engine);
        return ModelTagging.ParseModelId(model).EngineHint is { Length: > 0 } hint ? ProviderGroups.Key(hint) : null;
    }

    /// <summary>The model name without the trailing " (engine)" tag: "gemma4:12b".</summary>
    public string RawName(string model) => ModelTagging.ParseModelId(model).RawId;

    /// <summary>Flat display name for tools without provider grouping (Continue): "gemma4:12b (Ollama)".</summary>
    public string Label(string model)
    {
        var raw = RawName(model);
        return EngineKey(model) is { Length: > 0 } key ? $"{raw} ({ProviderGroups.DisplayName(key)})" : raw;
    }

    /// <summary>Provider key for a model in opencode: "solovix-ollama", or "solovix" if the engine is unknown.</summary>
    public string ProviderKey(string model) => ProviderKeyFor(EngineKey(model));

    /// <summary>Models grouped by engine in provider order (Ollama, Strata, ...).</summary>
    public IReadOnlyList<EngineGroup> Groups() => Models
        .GroupBy(EngineKey, StringComparer.OrdinalIgnoreCase)
        .OrderBy(g => g.Key is null ? int.MaxValue : ProviderGroups.Order(g.Key))
        .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
        .Select(g => new EngineGroup(g.Key, ProviderKeyFor(g.Key), GroupNameFor(g.Key), g.ToList()))
        .ToList();

    private static string ProviderKeyFor(string? engineKey) => string.IsNullOrEmpty(engineKey) ? "solovix" : $"solovix-{engineKey}";
    private static string GroupNameFor(string? engineKey) => string.IsNullOrEmpty(engineKey) ? "Solovix" : $"{ProviderGroups.DisplayName(engineKey)} (Solovix)";

    /// <summary>For Anthropic-style clients (they add /v1/messages themselves).</summary>
    public string Root => $"http://127.0.0.1:{Port}";

    /// <summary>For OpenAI-style clients.</summary>
    public string OpenAi => Root + "/v1";

    /// <summary>The URL points at this machine's gateway port (127.0.0.1, localhost or ::1).</summary>
    public static bool IsOurs(string? url, int port)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Port == port
           && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
}

/// <summary>One line of a preview: a key, its value before and after (null: not set).</summary>
public sealed record ClientChange(string Key, string? Old, string? New);

/// <summary>A tool's new file text with what changed; Previous/Written are kept so the change can be undone.</summary>
public sealed class ClientEdit(string text)
{
    public string Text { get; set; } = text;
    public List<ClientChange> Changes { get; } = [];

    /// <summary>Key → value before Solovix set it (raw text, null = it was not set).</summary>
    public Dictionary<string, string?> Previous { get; } = new(StringComparer.Ordinal);

    /// <summary>Key → value Solovix wrote (raw text).</summary>
    public Dictionary<string, string> Written { get; } = new(StringComparer.Ordinal);
}

/// <summary>What the state file remembers about one connected tool.</summary>
public sealed record ClientRecord(IReadOnlyDictionary<string, string?> Previous, IReadOnlyDictionary<string, string> Written)
{
    public static readonly ClientRecord None = new(new Dictionary<string, string?>(), new Dictionary<string, string>());

    /// <summary>
    /// Should Solovix put key back? Yes if it still holds what Solovix wrote; with no record, when
    /// <paramref name="looksOurs"/> says the value is Solovix's.
    /// </summary>
    public bool Owns(string key, string? current, bool looksOurs)
        => current is not null && (Written.TryGetValue(key, out var w) ? w == current : looksOurs);

    public string? PreviousOf(string key) => Previous.TryGetValue(key, out var p) ? p : null;
}

/// <summary>Model ids as tools write them: always "raw (engine)" for known engines, bare otherwise.</summary>
public static class GatewayModels
{
    public static string ConfigName(ModelName model)
    {
        var (parsedRaw, parsedEngine) = ModelTagging.ParseModelId(model.Id);
        var raw = !string.IsNullOrWhiteSpace(model.RawId) ? model.RawId.Trim() : parsedRaw;
        var engine = !string.IsNullOrWhiteSpace(model.Engine) ? model.Engine : parsedEngine;
        if (string.IsNullOrWhiteSpace(raw)) return model.Id;
        if (string.IsNullOrWhiteSpace(engine)) return raw;
        var key = ProviderGroups.Key(engine);
        return ModelTagging.KnownEngines.Contains(key) ? ModelTagging.FormatModelId(raw, key, tagged: true) : raw;
    }

    public static IReadOnlyList<string> ConfigNames(IReadOnlyList<ModelName> all) => all.Select(ConfigName).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Config id → lowercase engine key ("ollama", "strata", ...).</summary>
    public static IReadOnlyDictionary<string, string> Engines(IReadOnlyList<ModelName> all)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in all)
        {
            var engine = !string.IsNullOrWhiteSpace(m.Engine) ? m.Engine : ModelTagging.ParseModelId(m.Id).EngineHint;
            if (!string.IsNullOrWhiteSpace(engine)) map.TryAdd(ConfigName(m), ProviderGroups.Key(engine));
        }
        return map;
    }
}
