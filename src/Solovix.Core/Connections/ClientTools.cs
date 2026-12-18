using System.Text.Json.Nodes;

namespace Solovix.Core.Connections;

/// <summary>
/// A tool Solovix can point at its gateway by editing the tool's own settings file. Each tool reads its
/// state from the file text and returns edited text; it never touches the disk (see <see cref="ClientConnections"/>).
/// A missing file is passed as "".
/// </summary>
public abstract class ClientTool
{
    public abstract string Id { get; }
    public abstract string Name { get; }
    public virtual IReadOnlyList<string> Aliases => [];

    /// <summary>The tool uses one model, so connecting needs a model name.</summary>
    public virtual bool NeedsModel => false;

    /// <summary>The tool has its own default model/endpoint that Reset can return it to.</summary>
    public virtual bool CanReset => false;

    /// <summary>Processes that may hold the settings in memory while open.</summary>
    public virtual IReadOnlyList<string> ProcessNames => [];

    public abstract string ConfigFile(ClientPaths p);
    public abstract bool IsInstalled(ClientPaths p);

    /// <summary>A reason the file cannot be edited at all (null: it can).</summary>
    public virtual string? Blocker(ClientPaths p) => null;

    /// <summary>Throws <see cref="ClientConfigException"/> if the file cannot be read.</summary>
    public abstract void Validate(string text);

    public abstract ClientState State(string text, int port);
    public abstract ClientEdit Connect(string text, GatewayTarget gw);
    public abstract ClientEdit Disconnect(string text, ClientRecord record, int port);
    public virtual ClientEdit Reset(string text) => throw new NotSupportedException($"{Name} has nothing to reset.");

    protected static ClientState UrlState(string? url, int port)
        => url is null ? ClientState.NotConnected : GatewayTarget.IsOurs(url, port) ? ClientState.Connected : ClientState.OtherAddress;

    protected static string Display(string? raw) => raw is null ? "" : raw.Trim().Trim('"');

    // JSON(C) settings: one value per key path

    protected static void SetJson(ClientEdit e, JsonNode value, params string[] path)
    {
        var key = string.Join(".", path);
        var old = JsoncText.Raw(JsoncText.Get(JsoncText.Parse(e.Text), path));
        var raw = JsoncText.Raw(value)!;
        e.Written[key] = raw;
        if (old == raw) return;
        e.Previous[key] = old;
        e.Text = JsoncText.Set(e.Text, path, value);
        e.Changes.Add(new ClientChange(key, Display(old) is { Length: > 0 } o ? o : null, Display(raw)));
    }

    protected static void RemoveJson(ClientEdit e, params string[] path)
    {
        var old = JsoncText.Raw(JsoncText.Get(JsoncText.Parse(e.Text), path));
        if (old is null) return;
        e.Text = JsoncText.Remove(e.Text, path);
        e.Changes.Add(new ClientChange(string.Join(".", path), Display(old), null));
    }

    /// <summary>Puts a key Solovix set back to its previous value (or removes it) if it still holds Solovix's value.</summary>
    protected static void RestoreJson(ClientEdit e, ClientRecord record, bool looksOurs, params string[] path)
    {
        var key = string.Join(".", path);
        var current = JsoncText.Raw(JsoncText.Get(JsoncText.Parse(e.Text), path));
        if (!record.Owns(key, current, looksOurs)) return;
        var previous = record.PreviousOf(key);
        if (previous is null)
        {
            RemoveJson(e, path);
            return;
        }
        e.Text = JsoncText.Set(e.Text, path, JsonNode.Parse(previous)!);
        e.Changes.Add(new ClientChange(key, Display(current), Display(previous)));
    }

    protected static void ValidateJsonObject(string text)
    {
        if (JsoncText.Parse(text) is not JsonObject) throw new ClientConfigException("The file is not a JSON object.");
    }
}

/// <summary>GitHub Copilot Chat in VS Code: one "customendpoint" provider group per engine in chatLanguageModels.json.</summary>
public sealed class VsCodeTool(string id, string name, string folder, string process, params string[] aliases) : ClientTool
{
    private const string LegacyGroupName = "Solovix";
    private const string GroupSuffix = " (Solovix)";

    public override string Id => id;
    public override string Name => name;
    public override IReadOnlyList<string> Aliases => aliases;
    public override IReadOnlyList<string> ProcessNames => [process];

    public override string ConfigFile(ClientPaths p) => Path.Combine(p.AppData, folder, "User", "chatLanguageModels.json");
    public override bool IsInstalled(ClientPaths p) => Directory.Exists(Path.Combine(p.AppData, folder, "User"));

    public override void Validate(string text)
    {
        if (JsoncText.Parse(text) is not (JsonArray or JsonObject { Count: 0 })) throw new ClientConfigException("chatLanguageModels.json is not a JSON array.");
    }

    private static bool IsOurs(JsonNode? n)
    {
        if (JsoncText.GetString(n, "vendor") != "customendpoint") return false;
        var groupName = JsoncText.GetString(n, "name");
        return groupName is not null && (groupName == LegacyGroupName || groupName.EndsWith(GroupSuffix, StringComparison.Ordinal));
    }

    private static IReadOnlyList<JsonNode> OurGroups(string text)
        => JsoncText.Parse(text) is JsonArray a ? a.Where(IsOurs).OfType<JsonNode>().ToList() : [];

    public override ClientState State(string text, int port)
    {
        var groups = OurGroups(text);
        if (groups.Count == 0) return ClientState.NotConnected;
        return groups.All(g => GatewayTarget.IsOurs(g["models"] is JsonArray { Count: > 0 } m ? JsoncText.GetString(m[0], "url") : null, port))
            ? ClientState.Connected
            : ClientState.OtherAddress;
    }

    public override ClientEdit Connect(string text, GatewayTarget gw)
    {
        var e = new ClientEdit(JsoncText.Parse(text) is JsonArray ? text : "[]");
        var groups = gw.Groups();
        var newNames = groups.Select(g => g.GroupName).ToHashSet(StringComparer.Ordinal);

        while (true)
        {
            var stale = JsoncText.FindElement(e.Text, n => IsOurs(n) && !newNames.Contains(JsoncText.GetString(n, "name") ?? ""));
            if (stale < 0) break;
            var staleName = JsoncText.GetString((JsoncText.Parse(e.Text) as JsonArray)?[stale], "name") ?? LegacyGroupName;
            e.Text = JsoncText.RemoveElement(e.Text, stale);
            e.Changes.Add(new ClientChange(staleName, staleName, null));
        }

        foreach (var g in groups)
        {
            var models = new JsonArray(g.Models.Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m,
                ["name"] = gw.RawName(m),
                ["url"] = gw.OpenAi + "/chat/completions",
                ["toolCalling"] = true,
                ["vision"] = false,
                ["maxInputTokens"] = 128000,
                ["maxOutputTokens"] = 16384
            }).ToArray());
            var group = new JsonObject
            {
                ["name"] = g.GroupName,
                ["vendor"] = "customendpoint",
                ["apiKey"] = "solovix",
                ["apiType"] = "chat-completions",
                ["models"] = models
            };
            var index = JsoncText.FindElement(e.Text, n => IsOurs(n) && JsoncText.GetString(n, "name") == g.GroupName);
            var before = index >= 0 && (JsoncText.Parse(e.Text) as JsonArray)?[index]?["models"] is JsonArray old ? $"{old.Count} model" : null;
            e.Text = JsoncText.SetElement(e.Text, index, group);
            e.Changes.Add(new ClientChange(g.GroupName, before, $"{g.Models.Count} model · {gw.OpenAi}"));
        }
        return e;
    }

    public override ClientEdit Disconnect(string text, ClientRecord record, int port)
    {
        var e = new ClientEdit(text);
        while (true)
        {
            var index = JsoncText.FindElement(e.Text, IsOurs);
            if (index < 0) break;
            var groupName = JsoncText.GetString((JsoncText.Parse(e.Text) as JsonArray)?[index], "name") ?? LegacyGroupName;
            e.Text = JsoncText.RemoveElement(e.Text, index);
            e.Changes.Add(new ClientChange(groupName, groupName, null));
        }
        return e;
    }
}

/// <summary>Continue: Solovix's models between marker comments at the top of the models list in config.yaml.</summary>
public sealed class ContinueTool : ClientTool
{
    public override string Id => "continue";
    public override string Name => "Continue";

    private static string Folder(ClientPaths p) => Path.Combine(p.Home, ".continue");
    public override string ConfigFile(ClientPaths p) => Path.Combine(Folder(p), "config.yaml");
    public override bool IsInstalled(ClientPaths p) => Directory.Exists(Folder(p));

    public override string? Blocker(ClientPaths p)
        => !File.Exists(ConfigFile(p)) && File.Exists(Path.Combine(Folder(p), "config.json"))
            ? "Continue still uses config.json; switch it to config.yaml first."
            : null;

    public override void Validate(string text) => YamlText.Validate(text);

    public override ClientState State(string text, int port)
    {
        var block = YamlText.GetBlock(text);
        if (block is null) return ClientState.NotConnected;
        var api = block.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("apiBase:"));
        return api is not null && GatewayTarget.IsOurs(YamlText.Scalar(api["apiBase:".Length..]), port) ? ClientState.Connected : ClientState.OtherAddress;
    }

    public override ClientEdit Connect(string text, GatewayTarget gw)
    {
        if (text.Trim().Length == 0) text = "name: Local Config\nversion: 1.0.0\nschema: v1\n";
        var before = YamlText.GetBlock(text)?.Count(l => l.TrimStart().StartsWith("- ")) is { } n ? $"{n} model" : null;
        var items = gw.Models.Select(m => (IReadOnlyList<string>)
        [
            $"- name: {YamlText.Quote(gw.Label(m))}",
            "  provider: openai",
            $"  model: {YamlText.Quote(m)}",
            $"  apiBase: {YamlText.Quote(gw.OpenAi)}",
            "  apiKey: solovix"
        ]);
        var e = new ClientEdit(YamlText.SetBlock(text, "models", items));
        e.Changes.Add(new ClientChange("models (Solovix)", before, $"{gw.Models.Count} model · {gw.OpenAi}"));
        return e;
    }

    public override ClientEdit Disconnect(string text, ClientRecord record, int port)
    {
        var e = new ClientEdit(text);
        if (!YamlText.HasBlock(text)) return e;
        e.Text = YamlText.RemoveBlock(text);
        e.Changes.Add(new ClientChange("models (Solovix)", "Solovix", null));
        return e;
    }
}

/// <summary>Claude Code: env block of ~/.claude/settings.json (ANTHROPIC_BASE_URL and the model variables).</summary>
public sealed class ClaudeCodeTool : ClientTool
{
    private const string BaseUrl = "ANTHROPIC_BASE_URL";
    private const string Token = "ANTHROPIC_AUTH_TOKEN";
    private static readonly string[] ModelKeys = ["ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL"];
    private static readonly string[] ResetKeys = [BaseUrl, .. ModelKeys, "ANTHROPIC_DEFAULT_MODEL", "ANTHROPIC_SMALL_FAST_MODEL", "CLAUDE_CODE_SUBAGENT_MODEL"];

    public override string Id => "claude";
    public override string Name => "Claude Code";
    public override IReadOnlyList<string> Aliases => ["claude-code", "cc"];
    public override bool NeedsModel => true;
    public override bool CanReset => true;
    public override IReadOnlyList<string> ProcessNames => ["claude"];

    private static string Folder(ClientPaths p) => p.Variable("CLAUDE_CONFIG_DIR") ?? Path.Combine(p.Home, ".claude");
    public override string ConfigFile(ClientPaths p) => Path.Combine(Folder(p), "settings.json");
    public override bool IsInstalled(ClientPaths p) => Directory.Exists(Folder(p)) || p.OnPath("claude.exe");

    public override void Validate(string text) => ValidateJsonObject(text);

    public override ClientState State(string text, int port) => UrlState(JsoncText.GetString(JsoncText.Parse(text), "env", BaseUrl), port);

    public override ClientEdit Connect(string text, GatewayTarget gw)
    {
        var e = new ClientEdit(text.Trim().Length == 0 ? "{}\n" : text);
        SetJson(e, gw.Root, "env", BaseUrl);
        foreach (var key in ModelKeys) SetJson(e, gw.Model!, "env", key);
        var root = JsoncText.Parse(e.Text);
        // Claude Code needs some credential; a key the user set stays as it is.
        if (JsoncText.Get(root, "env", Token) is null && JsoncText.Get(root, "env", "ANTHROPIC_API_KEY") is null) SetJson(e, "solovix", "env", Token);
        return e;
    }

    public override ClientEdit Disconnect(string text, ClientRecord record, int port)
    {
        var e = new ClientEdit(text);
        var ours = State(text, port) == ClientState.Connected;
        RestoreJson(e, record, ours, "env", BaseUrl);
        foreach (var key in ModelKeys) RestoreJson(e, record, ours, "env", key);
        RestoreJson(e, record, JsoncText.GetString(JsoncText.Parse(text), "env", Token) == "solovix", "env", Token);
        return e;
    }

    public override ClientEdit Reset(string text)
    {
        var e = new ClientEdit(text);
        foreach (var key in ResetKeys) RemoveJson(e, "env", key);
        if (JsoncText.GetString(JsoncText.Parse(e.Text), "env", Token) == "solovix") RemoveJson(e, "env", Token);
        RemoveJson(e, "model");
        return e;
    }
}

/// <summary>OpenAI Codex CLI: a [model_providers.solovix] table plus model / model_provider in ~/.codex/config.toml.</summary>
public sealed class CodexTool : ClientTool
{
    private const string Table = "model_providers.solovix";

    public override string Id => "codex";
    public override string Name => "Codex CLI";
    public override bool NeedsModel => true;
    public override bool CanReset => true;
    public override IReadOnlyList<string> ProcessNames => ["codex"];

    private static string Folder(ClientPaths p) => p.Variable("CODEX_HOME") ?? Path.Combine(p.Home, ".codex");
    public override string ConfigFile(ClientPaths p) => Path.Combine(Folder(p), "config.toml");
    public override bool IsInstalled(ClientPaths p) => Directory.Exists(Folder(p)) || p.OnPath("codex.exe", "codex.cmd");

    public override void Validate(string text) => TomlText.Validate(text);

    public override ClientState State(string text, int port)
    {
        var provider = TomlText.Unquote(TomlText.GetTop(text, "model_provider"));
        if (provider == "solovix") return UrlState(TomlText.Unquote(TomlText.GetTable(text, Table)?.GetValueOrDefault("base_url")) ?? "", port);
        if (provider is not null && provider != "openai") return ClientState.OtherAddress;
        return TomlText.GetTop(text, "openai_base_url") is null ? ClientState.NotConnected : ClientState.OtherAddress;
    }

    public override ClientEdit Connect(string text, GatewayTarget gw)
    {
        var e = new ClientEdit(text);
        var oldTable = TomlText.GetTable(text, Table);
        e.Text = TomlText.SetTable(e.Text, Table,
        [
            ("name", TomlText.Quote("Solovix")),
            ("base_url", TomlText.Quote(gw.OpenAi)),
            ("wire_api", TomlText.Quote("responses"))
        ]);
        if (oldTable?.GetValueOrDefault("base_url") != TomlText.Quote(gw.OpenAi))
            e.Changes.Add(new ClientChange($"[{Table}]", Display(oldTable?.GetValueOrDefault("base_url")) is { Length: > 0 } u ? u : null, gw.OpenAi));
        SetTop(e, "model", TomlText.Quote(gw.Model!));
        SetTop(e, "model_provider", TomlText.Quote("solovix"));
        return e;
    }

    public override ClientEdit Disconnect(string text, ClientRecord record, int port)
    {
        var e = new ClientEdit(text);
        var ours = TomlText.Unquote(TomlText.GetTop(text, "model_provider")) == "solovix";
        Restore(e, record, ours, "model_provider");
        Restore(e, record, ours, "model");
        if (TomlText.GetTable(e.Text, Table) is not null)
        {
            e.Text = TomlText.RemoveTable(e.Text, Table);
            e.Changes.Add(new ClientChange($"[{Table}]", "Solovix", null));
        }
        return e;
    }

    public override ClientEdit Reset(string text)
    {
        var e = new ClientEdit(text);
        foreach (var key in new[] { "model", "model_provider", "openai_base_url" }) Remove(e, key);
        if (TomlText.GetTable(e.Text, Table) is not null)
        {
            e.Text = TomlText.RemoveTable(e.Text, Table);
            e.Changes.Add(new ClientChange($"[{Table}]", "Solovix", null));
        }
        return e;
    }

    private static void SetTop(ClientEdit e, string key, string raw)
    {
        var old = TomlText.GetTop(e.Text, key);
        e.Written[key] = raw;
        if (old == raw) return;
        e.Previous[key] = old;
        e.Text = TomlText.SetTop(e.Text, key, raw);
        e.Changes.Add(new ClientChange(key, old is null ? null : Display(old), Display(raw)));
    }

    private static void Remove(ClientEdit e, string key)
    {
        var old = TomlText.GetTop(e.Text, key);
        if (old is null) return;
        e.Text = TomlText.RemoveTop(e.Text, key);
        e.Changes.Add(new ClientChange(key, Display(old), null));
    }

    private static void Restore(ClientEdit e, ClientRecord record, bool looksOurs, string key)
    {
        var current = TomlText.GetTop(e.Text, key);
        if (!record.Owns(key, current, looksOurs)) return;
        var previous = record.PreviousOf(key);
        if (previous is null) Remove(e, key);
        else
        {
            e.Text = TomlText.SetTop(e.Text, key, previous);
            e.Changes.Add(new ClientChange(key, Display(current), Display(previous)));
        }
    }
}

/// <summary>opencode: one "solovix-&lt;engine&gt;" provider per engine (OpenAI-compatible) in ~/.config/opencode/opencode.json(c).</summary>
public sealed class OpencodeTool : ClientTool
{
    public override string Id => "opencode";
    public override string Name => "opencode";
    public override bool CanReset => true;
    public override IReadOnlyList<string> ProcessNames => ["opencode"];

    private static string Folder(ClientPaths p) => Path.Combine(p.Home, ".config", "opencode");

    public override string ConfigFile(ClientPaths p)
    {
        if (p.Variable("OPENCODE_CONFIG") is { } file) return file;
        var jsonc = Path.Combine(Folder(p), "opencode.jsonc");
        return File.Exists(jsonc) ? jsonc : Path.Combine(Folder(p), "opencode.json");
    }

    public override bool IsInstalled(ClientPaths p) => Directory.Exists(Folder(p)) || p.OnPath("opencode.exe", "opencode.cmd");

    public override void Validate(string text) => ValidateJsonObject(text);

    private static bool IsOurProviderKey(string key)
        => key == "solovix" || key.StartsWith("solovix-", StringComparison.Ordinal);

    private static IReadOnlyList<(string Key, JsonNode? Node)> OurProviders(JsonNode root)
        => JsoncText.Get(root, "provider") is JsonObject providers
            ? providers.Where(kv => IsOurProviderKey(kv.Key)).Select(kv => (kv.Key, kv.Value)).ToList()
            : [];

    public override ClientState State(string text, int port)
    {
        var ours = OurProviders(JsoncText.Parse(text));
        if (ours.Count == 0) return ClientState.NotConnected;
        return ours.All(p => GatewayTarget.IsOurs(JsoncText.GetString(p.Node, "options", "baseURL"), port))
            ? ClientState.Connected
            : ClientState.OtherAddress;
    }

    public override ClientEdit Connect(string text, GatewayTarget gw)
    {
        var e = new ClientEdit(text.Trim().Length == 0 ? "{\n  \"$schema\": \"https://opencode.ai/config.json\"\n}\n" : text);
        var groups = gw.Groups();
        var newKeys = groups.Select(g => g.ProviderKey).ToHashSet(StringComparer.Ordinal);
        var existing = OurProviders(JsoncText.Parse(e.Text));

        foreach (var (key, node) in existing)
        {
            if (newKeys.Contains(key)) continue;
            var oldName = JsoncText.GetString(node, "name") ?? key;
            e.Text = JsoncText.Remove(e.Text, "provider", key);
            e.Changes.Add(new ClientChange($"provider.{key}", oldName, null));
        }

        foreach (var g in groups)
        {
            var models = new JsonObject();
            foreach (var m in g.Models) models[m] = new JsonObject { ["name"] = gw.RawName(m) };
            var provider = new JsonObject
            {
                ["npm"] = "@ai-sdk/openai-compatible",
                ["name"] = g.GroupName,
                ["options"] = new JsonObject { ["baseURL"] = gw.OpenAi },
                ["models"] = models
            };
            var hadProvider = existing.Any(p => p.Key == g.ProviderKey);
            e.Text = JsoncText.Set(e.Text, ["provider", g.ProviderKey], provider);
            e.Changes.Add(new ClientChange($"provider.{g.ProviderKey}", hadProvider ? g.GroupName : null, $"{g.Models.Count} model · {gw.OpenAi}"));
        }

        if (gw.Model is not null) SetJson(e, $"{gw.ProviderKey(gw.Model)}/{gw.Model}", "model");
        return e;
    }

    public override ClientEdit Disconnect(string text, ClientRecord record, int port)
    {
        var e = new ClientEdit(text);
        var model = JsoncText.GetString(JsoncText.Parse(text), "model");
        var isOurModel = model is not null && model.IndexOf('/') is > 0 and var slash && IsOurProviderKey(model[..slash]);
        RestoreJson(e, record, isOurModel, "model");
        foreach (var (key, node) in OurProviders(JsoncText.Parse(e.Text)))
        {
            var name = JsoncText.GetString(node, "name") ?? key;
            e.Text = JsoncText.Remove(e.Text, "provider", key);
            e.Changes.Add(new ClientChange($"provider.{key}", name, null));
        }
        return e;
    }

    public override ClientEdit Reset(string text)
    {
        var e = Disconnect(text, ClientRecord.None, 0);
        RemoveJson(e, "model");
        RemoveJson(e, "small_model");
        return e;
    }
}

/// <summary>Aider: openai-api-base, model (openai/…) and, if missing, openai-api-key in ~/.aider.conf.yml.</summary>
public sealed class AiderTool : ClientTool
{
    private const string BaseKey = "openai-api-base";
    private const string ApiKey = "openai-api-key";

    public override string Id => "aider";
    public override string Name => "Aider";
    public override bool NeedsModel => true;
    public override bool CanReset => true;

    public override string ConfigFile(ClientPaths p) => Path.Combine(p.Home, ".aider.conf.yml");
    public override bool IsInstalled(ClientPaths p) => File.Exists(ConfigFile(p)) || p.OnPath("aider.exe");

    public override void Validate(string text) => YamlText.Validate(text);

    public override ClientState State(string text, int port) => UrlState(YamlText.GetTop(text, BaseKey), port);

    public override ClientEdit Connect(string text, GatewayTarget gw)
    {
        var e = new ClientEdit(text);
        Set(e, BaseKey, YamlText.Quote(gw.OpenAi));
        Set(e, "model", YamlText.Quote("openai/" + gw.Model));
        // Aider's OpenAI client wants some key; one the user set stays as it is.
        if (YamlText.GetTop(e.Text, ApiKey) is null) Set(e, ApiKey, "solovix");
        return e;
    }

    public override ClientEdit Disconnect(string text, ClientRecord record, int port)
    {
        var e = new ClientEdit(text);
        var ours = State(text, port) == ClientState.Connected;
        Restore(e, record, ours, BaseKey);
        Restore(e, record, ours && YamlText.GetTop(text, "model")?.StartsWith("openai/") == true, "model");
        Restore(e, record, YamlText.GetTop(text, ApiKey) == "solovix", ApiKey);
        return e;
    }

    public override ClientEdit Reset(string text)
    {
        var e = new ClientEdit(text);
        Remove(e, BaseKey);
        Remove(e, "model");
        if (YamlText.GetTop(e.Text, ApiKey) == "solovix") Remove(e, ApiKey);
        return e;
    }

    private static void Set(ClientEdit e, string key, string raw)
    {
        var old = YamlText.GetTopRaw(e.Text, key);
        e.Written[key] = raw;
        if (old == raw) return;
        e.Previous[key] = old;
        e.Text = YamlText.SetTop(e.Text, key, raw);
        e.Changes.Add(new ClientChange(key, old is null ? null : YamlText.Scalar(old), YamlText.Scalar(raw)));
    }

    private static void Remove(ClientEdit e, string key)
    {
        var old = YamlText.GetTopRaw(e.Text, key);
        if (old is null) return;
        e.Text = YamlText.RemoveTop(e.Text, key);
        e.Changes.Add(new ClientChange(key, YamlText.Scalar(old), null));
    }

    private static void Restore(ClientEdit e, ClientRecord record, bool looksOurs, string key)
    {
        var current = YamlText.GetTopRaw(e.Text, key);
        if (!record.Owns(key, current, looksOurs)) return;
        var previous = record.PreviousOf(key);
        if (previous is null) Remove(e, key);
        else
        {
            e.Text = YamlText.SetTop(e.Text, key, previous);
            e.Changes.Add(new ClientChange(key, YamlText.Scalar(current!), YamlText.Scalar(previous)));
        }
    }
}
