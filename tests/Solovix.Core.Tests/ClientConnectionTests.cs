using Solovix.Core.Config;
using Solovix.Core.Connections;
using Xunit;

namespace Solovix.Core.Tests;

/// <summary>Every test runs in its own temporary home folder; the user's real tool settings are never read or written.</summary>
public sealed class ClientConnectionTests : IDisposable
{
    private const int Port = 11111;
    private readonly string _home = Path.Combine(Path.GetTempPath(), "solovix-conn-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ClientConnections _c;
    private static readonly GatewayTarget Gw = new(Port, ["gpt-oss:20b (ollama)", "qwen4 (strata)"], "qwen4 (strata)", new Dictionary<string, string> { ["gpt-oss:20b (ollama)"] = "ollama", ["qwen4 (strata)"] = "strata" });

    public ClientConnectionTests()
    {
        Directory.CreateDirectory(_home);
        _c = new ClientConnections(ClientPaths.ForHome(_home), new ConfigPaths(Path.Combine(_home, "solovix-data")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch (IOException) { }
    }

    /// <summary>Same text apart from line endings and a final line break.</summary>
    private static string Norm(string s) => s.ReplaceLineEndings("\n").TrimEnd('\n');

    private static ClientTool Tool(string id) => ClientConnections.Tools.Single(t => t.Id == id);

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_home, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private void Run(string id, ClientAction action, GatewayTarget? gw = null) => _c.Apply(_c.Plan(Tool(id), action, gw ?? Gw));

    // Claude Code ----

    private const string ClaudeSettings = """
        {
          "permissions": { "allow": ["Bash(git status)"] },
          "env": {
            "ANTHROPIC_MODEL": "opus",
            "OTHER": "keep"
          },
          "model": "sonnet"
        }
        """;

    [Fact]
    public void Claude_Connect_SetsOnlyItsKeys_AndDisconnectPutsOldValuesBack()
    {
        var file = Write(@".claude\settings.json", ClaudeSettings);
        Assert.Equal(ClientState.NotConnected, _c.Status(Tool("claude"), Port).State);

        Run("claude", ClientAction.Connect);
        var text = File.ReadAllText(file);
        Assert.Contains("\"ANTHROPIC_BASE_URL\": \"http://127.0.0.1:11111\"", text);
        Assert.Contains("\"ANTHROPIC_MODEL\": \"qwen4 (strata)\"", text);
        Assert.Contains("\"ANTHROPIC_DEFAULT_HAIKU_MODEL\": \"qwen4 (strata)\"", text);
        Assert.Contains("\"ANTHROPIC_AUTH_TOKEN\": \"solovix\"", text);
        Assert.Contains("\"OTHER\": \"keep\"", text);
        Assert.Contains("\"allow\": [\"Bash(git status)\"]", text); // untouched line keeps its formatting
        Assert.Equal(ClientState.Connected, _c.Status(Tool("claude"), Port).State);
        Assert.Single(Directory.GetDirectories(Path.Combine(_c.BackupDirectory, "claude")));

        Run("claude", ClientAction.Disconnect);
        Assert.Equal(Norm(ClaudeSettings), Norm(File.ReadAllText(file)));
        Assert.Equal(ClientState.NotConnected, _c.Status(Tool("claude"), Port).State);
    }

    [Fact]
    public void Claude_KeepsTheUsersApiKey()
    {
        var file = Write(@".claude\settings.json", """{ "env": { "ANTHROPIC_API_KEY": "sk-user" } }""");
        Run("claude", ClientAction.Connect);
        var text = File.ReadAllText(file);
        Assert.Contains("sk-user", text);
        Assert.DoesNotContain("ANTHROPIC_AUTH_TOKEN", text);
    }

    [Fact]
    public void Claude_Reset_RemovesOverridesButNotOtherSettingsOrKeys()
    {
        var file = Write(@".claude\settings.json", """
            {
              "env": { "ANTHROPIC_BASE_URL": "http://gateway.example", "ANTHROPIC_MODEL": "x", "ANTHROPIC_AUTH_TOKEN": "real-token", "KEEP": "1" },
              "model": "opus",
              "theme": "dark"
            }
            """);
        Assert.Equal(ClientState.OtherAddress, _c.Status(Tool("claude"), Port).State);
        Run("claude", ClientAction.Reset);
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("ANTHROPIC_BASE_URL", text);
        Assert.DoesNotContain("\"model\"", text);
        Assert.Contains("real-token", text);
        Assert.Contains("\"KEEP\": \"1\"", text);
        Assert.Contains("\"theme\": \"dark\"", text);
        Assert.Single(Directory.GetDirectories(Path.Combine(_c.BackupDirectory, "claude")));
    }

    [Fact]
    public void Claude_NoFile_IsCreated()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Run("claude", ClientAction.Connect);
        Assert.Equal(ClientState.Connected, _c.Status(Tool("claude"), Port).State);
        Assert.False(Directory.Exists(Path.Combine(_c.BackupDirectory, "claude"))); // nothing to back up
    }

    [Fact]
    public void BrokenFile_IsNotWritten()
    {
        var file = Write(@".claude\settings.json", "{ \"env\": { ");
        Assert.Throws<ClientConfigException>(() => _c.Plan(Tool("claude"), ClientAction.Connect, Gw));
        Assert.Equal("{ \"env\": { ", File.ReadAllText(file));
        Assert.NotNull(_c.Status(Tool("claude"), Port).Error);
    }

    [Fact]
    public void NeedsModel()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Assert.Throws<ClientConfigException>(() => _c.Plan(Tool("claude"), ClientAction.Connect, Gw with { Model = null }));
    }

    [Fact]
    public void FileChangedAfterPreview_IsNotOverwritten()
    {
        var file = Write(@".claude\settings.json", "{}");
        var plan = _c.Plan(Tool("claude"), ClientAction.Connect, Gw);
        File.WriteAllText(file, "{ \"x\": 1 }");
        Assert.Throws<ClientConfigException>(() => _c.Apply(plan));
        Assert.Equal("{ \"x\": 1 }", File.ReadAllText(file));
    }

    // VS Code ----

    private const string VsCodeModels = """
        [
          // my own server
          {
            "name": "Strata",
            "vendor": "customendpoint",
            "apiKey": "user-key",
            "models": [ { "id": "a", "url": "http://127.0.0.1:8082/v1/chat/completions" } ]
          },
        ]
        """;

    [Fact]
    public void VsCode_AddsAGroup_KeepsCommentsAndOtherGroups_AndRemovesIt()
    {
        var file = Write(@"AppData\Roaming\Code\User\chatLanguageModels.json", VsCodeModels);
        Run("vscode", ClientAction.Connect);
        var text = File.ReadAllText(file);
        Assert.Contains("// my own server", text);
        Assert.Contains("\"apiKey\": \"user-key\"", text);
        Assert.Contains("\"name\": \"Ollama (Solovix)\"", text);
        Assert.Contains("\"name\": \"Strata (Solovix)\"", text);
        Assert.Contains("\"id\": \"gpt-oss:20b (ollama)\"", text);
        Assert.Contains("\"name\": \"gpt-oss:20b\"", text);
        Assert.Contains("http://127.0.0.1:11111/v1/chat/completions", text);
        Assert.Equal(ClientState.Connected, _c.Status(Tool("vscode"), Port).State);

        Run("vscode", ClientAction.Connect, Gw with { Models = ["only-one (ollama)"], Engines = new Dictionary<string, string> { ["only-one (ollama)"] = "ollama" } }); // connecting again refreshes the list
        text = File.ReadAllText(file);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "\"Ollama \\(Solovix\\)\""));
        Assert.DoesNotContain("\"Strata (Solovix)\"", text);
        Assert.Contains("only-one (ollama)", text);
        Assert.DoesNotContain("qwen4", text);

        Run("vscode", ClientAction.Disconnect);
        Assert.Equal(Norm(VsCodeModels), Norm(File.ReadAllText(file)));
    }

    [Fact]
    public void VsCode_NotInstalled_AndInsidersSeparate()
    {
        Assert.Equal(ClientState.NotInstalled, _c.Status(Tool("vscode"), Port).State);
        Directory.CreateDirectory(Path.Combine(_home, @"AppData\Roaming\Code - Insiders\User"));
        Assert.Equal(ClientState.NotConnected, _c.Status(Tool("vscode-insiders"), Port).State);
        Run("vscode-insiders", ClientAction.Connect);
        Assert.True(File.Exists(Path.Combine(_home, @"AppData\Roaming\Code - Insiders\User\chatLanguageModels.json")));
        Assert.Equal(ClientState.NotInstalled, _c.Status(Tool("vscode"), Port).State);
    }

    [Fact]
    public void VsCode_OtherPort_IsOtherAddress()
    {
        Directory.CreateDirectory(Path.Combine(_home, @"AppData\Roaming\Code\User"));
        Run("vscode", ClientAction.Connect);
        Assert.Equal(ClientState.OtherAddress, _c.Status(Tool("vscode"), 12345).State);
    }

    // Continue ----

    private const string ContinueYaml = """
        name: Local Config
        version: 1.0.0
        schema: v1
        # my models
        models:
          - name: Llama
            provider: ollama
            model: llama3
        context:
          - provider: code
        """;

    [Fact]
    public void Continue_AddsABlockAboveTheUsersModels_AndRemovesIt()
    {
        var file = Write(@".continue\config.yaml", ContinueYaml);
        Run("continue", ClientAction.Connect);
        var text = File.ReadAllText(file).ReplaceLineEndings("\n");
        Assert.Contains("models:\n  # solovix:begin\n  - name: \"gpt-oss:20b (Ollama)\"", text);
        Assert.Contains("    model: \"gpt-oss:20b (ollama)\"", text);
        Assert.Contains("    apiBase: \"http://127.0.0.1:11111/v1\"", text);
        Assert.Contains("  # solovix:end\n  - name: Llama", text);
        Assert.Equal(ClientState.Connected, _c.Status(Tool("continue"), Port).State);

        Run("continue", ClientAction.Disconnect);
        Assert.Equal(Norm(ContinueYaml), Norm(File.ReadAllText(file)));
    }

    [Fact]
    public void Continue_NewFile_GetsTheRequiredHeader()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".continue"));
        Run("continue", ClientAction.Connect);
        var text = File.ReadAllText(Path.Combine(_home, @".continue\config.yaml"));
        Assert.StartsWith("name: Local Config", text);
        Assert.Contains("schema: v1", text);
    }

    [Fact]
    public void Continue_OnlyConfigJson_IsRefused()
    {
        Write(@".continue\config.json", "{}");
        Assert.NotNull(_c.Status(Tool("continue"), Port).Error);
        Assert.Throws<ClientConfigException>(() => _c.Plan(Tool("continue"), ClientAction.Connect, Gw));
    }

    [Fact]
    public void Continue_BrokenYaml_IsRefused()
    {
        var file = Write(@".continue\config.yaml", "models:\n\t- name: x\n");
        Assert.Throws<ClientConfigException>(() => _c.Plan(Tool("continue"), ClientAction.Connect, Gw));
        Assert.Equal("models:\n\t- name: x\n", File.ReadAllText(file));
    }

    // Codex ----

    private const string CodexToml = """
        # Codex settings
        model = "gpt-6"
        approval_policy = "on-request"

        [model_providers.mine]
        name = "Mine"
        base_url = "https://example.com/v1"

        [profiles.fast]
        model = "gpt-6-mini"
        """;

    [Fact]
    public void Codex_Connect_AddsProviderTable_AndDisconnectRestoresModel()
    {
        var file = Write(@".codex\config.toml", CodexToml);
        Run("codex", ClientAction.Connect);
        var text = File.ReadAllText(file).ReplaceLineEndings("\n");
        Assert.Contains("model = \"qwen4 (strata)\"\n", text);
        Assert.Contains("model_provider = \"solovix\"", text);
        Assert.Contains("[model_providers.solovix]\nname = \"Solovix\"\nbase_url = \"http://127.0.0.1:11111/v1\"\nwire_api = \"responses\"", text);
        Assert.Contains("[model_providers.mine]", text);
        Assert.Contains("model = \"gpt-6-mini\"", text);
        Assert.Equal(ClientState.Connected, _c.Status(Tool("codex"), Port).State);

        Run("codex", ClientAction.Disconnect);
        Assert.Equal(Norm(CodexToml), Norm(File.ReadAllText(file)));
        Assert.Equal(ClientState.NotConnected, _c.Status(Tool("codex"), Port).State);
    }

    [Fact]
    public void Codex_Reset_RemovesProviderOverrides()
    {
        var file = Write(@".codex\config.toml", "model = \"x\"\nmodel_provider = \"mine\"\nopenai_base_url = \"http://proxy\"\nsandbox_mode = \"read-only\"\n");
        Assert.Equal(ClientState.OtherAddress, _c.Status(Tool("codex"), Port).State);
        Run("codex", ClientAction.Reset);
        Assert.Equal("sandbox_mode = \"read-only\"\n", File.ReadAllText(file));
    }

    [Fact]
    public void Codex_BrokenToml_IsRefused()
    {
        Write(@".codex\config.toml", "model = \"unterminated\n");
        Assert.Throws<ClientConfigException>(() => _c.Plan(Tool("codex"), ClientAction.Connect, Gw));
    }

    // opencode ----

    private const string OpencodeJsonc = """
        {
          "$schema": "https://opencode.ai/config.json",
          // theme I like
          "theme": "tokyonight",
          "provider": {
            "anthropic": { "options": { "apiKey": "{env:ANTHROPIC_API_KEY}" } }
          }
        }
        """;

    [Fact]
    public void Opencode_AddsProvider_InJsonc_KeepingComments()
    {
        var file = Write(@".config\opencode\opencode.jsonc", OpencodeJsonc);
        Run("opencode", ClientAction.Connect);
        var text = File.ReadAllText(file);
        Assert.Contains("// theme I like", text);
        Assert.Contains("\"solovix-ollama\"", text);
        Assert.Contains("\"solovix-strata\"", text);
        Assert.Contains("\"name\": \"Ollama (Solovix)\"", text);
        Assert.Contains("\"name\": \"Strata (Solovix)\"", text);
        Assert.Contains("\"npm\": \"@ai-sdk/openai-compatible\"", text);
        Assert.Contains("\"baseURL\": \"http://127.0.0.1:11111/v1\"", text);
        Assert.Contains("\"model\": \"solovix-strata/qwen4 (strata)\"", text);
        Assert.Contains("{env:ANTHROPIC_API_KEY}", text);
        Assert.Equal(ClientState.Connected, _c.Status(Tool("opencode"), Port).State);

        Run("opencode", ClientAction.Disconnect);
        Assert.Equal(Norm(OpencodeJsonc), Norm(File.ReadAllText(file)));
    }

    [Fact]
    public void Opencode_Reset_RemovesModelAndSolovixProvider()
    {
        var file = Write(@".config\opencode\opencode.json", "{\n  \"model\": \"anthropic/x\",\n  \"small_model\": \"anthropic/y\",\n  \"theme\": \"a\"\n}\n");
        Run("opencode", ClientAction.Reset);
        Assert.Equal("{\n  \"theme\": \"a\"\n}\n", File.ReadAllText(file).ReplaceLineEndings("\n"));
    }

    // Aider ----

    private const string AiderYaml = """
        # aider settings
        model: openai/gpt-6
        openai-api-key: sk-real
        dark-mode: true
        """;

    [Fact]
    public void Aider_Connect_KeepsTheUsersKey_AndDisconnectRestoresModel()
    {
        var file = Write(".aider.conf.yml", AiderYaml);
        Run("aider", ClientAction.Connect);
        var text = File.ReadAllText(file);
        Assert.Contains("model: \"openai/qwen4 (strata)\"", text);
        Assert.Contains("openai-api-base: \"http://127.0.0.1:11111/v1\"", text);
        Assert.Contains("openai-api-key: sk-real", text);
        Assert.Contains("# aider settings", text);
        Assert.Equal(ClientState.Connected, _c.Status(Tool("aider"), Port).State);

        Run("aider", ClientAction.Disconnect);
        Assert.Equal(Norm(AiderYaml), Norm(File.ReadAllText(file)));
    }

    [Fact]
    public void Aider_WithoutKey_GetsAPlaceholderThatDisconnectRemoves()
    {
        var file = Write(".aider.conf.yml", "dark-mode: true\n");
        Run("aider", ClientAction.Connect);
        Assert.Contains("openai-api-key: solovix", File.ReadAllText(file));
        Run("aider", ClientAction.Disconnect);
        Assert.Equal("dark-mode: true\n", File.ReadAllText(file).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Aider_Reset()
    {
        var file = Write(".aider.conf.yml", "openai-api-base: http://other/v1\nmodel: openai/x\nopenai-api-key: sk-real\n");
        Assert.Equal(ClientState.OtherAddress, _c.Status(Tool("aider"), Port).State);
        Run("aider", ClientAction.Reset);
        Assert.Equal("openai-api-key: sk-real\n", File.ReadAllText(file).ReplaceLineEndings("\n"));
    }

    // shared ----

    [Fact]
    public void ReconnectKeepsTheValueFromBeforeTheFirstConnect()
    {
        var file = Write(@".claude\settings.json", """{ "env": { "ANTHROPIC_MODEL": "opus" } }""");
        Run("claude", ClientAction.Connect);
        Run("claude", ClientAction.Connect, Gw with { Model = "gpt-oss:20b" });
        Run("claude", ClientAction.Disconnect);
        Assert.Equal("""{ "env": { "ANTHROPIC_MODEL": "opus" } }""", File.ReadAllText(file));
    }

    [Fact]
    public void DisconnectWithoutStateFile_RemovesOnlySolovixValues()
    {
        var file = Write(@".claude\settings.json", """{ "env": { "KEEP": "1" } }""");
        Run("claude", ClientAction.Connect);
        File.Delete(_c.StateFile);
        Run("claude", ClientAction.Disconnect);
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("ANTHROPIC", text);
        Assert.Contains("\"KEEP\": \"1\"", text);
    }

    [Theory]
    [InlineData("claude", "claude")]
    [InlineData("cc", "claude")]
    [InlineData("insiders", "vscode-insiders")]
    [InlineData("cod", "codex")]
    [InlineData("open", "opencode")]
    [InlineData("AIDER", "aider")]
    public void Find_ShortNames(string query, string id) => Assert.Equal(id, ClientConnections.Find(query).Tool?.Id);

    [Fact]
    public void Find_AmbiguousAndUnknown()
    {
        var (tool, candidates) = ClientConnections.Find("vscode");
        Assert.Equal("vscode", tool?.Id); // exact id wins over the prefix match on vscode-insiders
        (tool, candidates) = ClientConnections.Find("co");
        Assert.Null(tool);
        Assert.Contains("codex", candidates);
        Assert.Contains("continue", candidates);
        Assert.Empty(ClientConnections.Find("emacs").Candidates);
    }

    [Fact]
    public void Preview_ListsTheChanges()
    {
        Write(@".claude\settings.json", """{ "env": { "ANTHROPIC_MODEL": "opus" } }""");
        var plan = _c.Plan(Tool("claude"), ClientAction.Connect, Gw);
        Assert.Contains(plan.Edit.Changes, ch => ch is { Key: "env.ANTHROPIC_MODEL", Old: "opus", New: "qwen4 (strata)" });
        Assert.Contains(plan.Edit.Changes, ch => ch is { Key: "env.ANTHROPIC_BASE_URL", Old: null });
        Assert.Equal("""{ "env": { "ANTHROPIC_MODEL": "opus" } }""", File.ReadAllText(Path.Combine(_home, @".claude\settings.json"))); // a plan writes nothing
    }

    [Fact]
    public void OneLineJson_StaysOnOneLine()
    {
        var file = Write(@".claude\settings.json", """{ "env": { "KEEP": "1", "MORE": "2" } }""");
        Run("claude", ClientAction.Connect);
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("\n", text);
        Assert.Contains("\"KEEP\": \"1\", \"MORE\": \"2\", \"ANTHROPIC_BASE_URL\": \"http://127.0.0.1:11111\", ", text);
        Run("claude", ClientAction.Disconnect);
        Assert.Equal("""{ "env": { "KEEP": "1", "MORE": "2" } }""", File.ReadAllText(file));
    }

    [Fact]
    public void FileSolovixCreated_IsRemovedWhenEmptyAgain()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".codex"));
        Run("codex", ClientAction.Connect);
        Run("codex", ClientAction.Disconnect);
        Assert.False(File.Exists(Path.Combine(_home, @".codex\config.toml")));
    }

    [Fact]
    public void BomIsKept()
    {
        var file = Path.Combine(_home, @".claude\settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{}", new System.Text.UTF8Encoding(true));
        Run("claude", ClientAction.Connect);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(file)[..3]);
    }

    [Fact]
    public void Labels_ShowTheEngine_AndAModelInTwoEnginesKeepsItsTaggedId()
    {
        var all = new List<Solovix.Core.Control.ModelName>
        {
            new("gemma4:12b (ollama)", "gemma4:12b", "ollama"),
            new("gemma4:12b (strata)", "gemma4:12b", "strata"),
            new("qwen4 (strata)", "qwen4", "strata")
        };
        var names = GatewayModels.ConfigNames(all);
        var gw = new GatewayTarget(Port, names, null, GatewayModels.Engines(all));
        Assert.Equal(["gemma4:12b (ollama)", "gemma4:12b (strata)", "qwen4 (strata)"], names);
        Assert.Equal("gemma4:12b (Ollama)", gw.Label("gemma4:12b (ollama)"));
        Assert.Equal("gemma4:12b (Strata)", gw.Label("gemma4:12b (strata)"));
        Assert.Equal("qwen4 (Strata)", gw.Label("qwen4 (strata)"));
        Assert.Equal("gemma4:12b", gw.RawName("gemma4:12b (ollama)"));
    }

    [Fact]
    public void GatewayModels_TagsSingleEngineModel_AndLeavesUnknownEngineBare()
    {
        var all = new List<Solovix.Core.Control.ModelName>
        {
            new("gemma4:12b", "gemma4:12b", "ollama"), // even when gateway.tag_models is false
            new("my-model", "my-model", "custom-engine")
        };
        var names = GatewayModels.ConfigNames(all);
        Assert.Equal(["gemma4:12b (ollama)", "my-model"], names);

        var gw = new GatewayTarget(Port, names, null, GatewayModels.Engines(all));
        Assert.Equal("gemma4:12b (Ollama)", gw.Label("gemma4:12b (ollama)"));
        Assert.DoesNotContain("(ollama) (Ollama)", gw.Label("gemma4:12b (ollama)"));
        Assert.Equal("my-model (custom-engine)", gw.Label("my-model"));
    }

    [Fact]
    public void VsCode_TwoEngines_TwoGroups_DisconnectRemovesBothAndLegacySolovix_KeepsUserGroup()
    {
        const string withLegacy = """
            [
              {
                "name": "Strata",
                "vendor": "customendpoint",
                "apiKey": "user-key",
                "models": [ { "id": "a", "url": "http://127.0.0.1:8082/v1/chat/completions" } ]
              },
              {
                "name": "Solovix",
                "vendor": "customendpoint",
                "apiKey": "solovix",
                "models": [ { "id": "old", "url": "http://127.0.0.1:11111/v1/chat/completions" } ]
              }
            ]
            """;
        var file = Write(@"AppData\Roaming\Code\User\chatLanguageModels.json", withLegacy);
        Assert.Equal(ClientState.Connected, _c.Status(Tool("vscode"), Port).State);

        Run("vscode", ClientAction.Connect);
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("\"name\": \"Solovix\"", text);
        Assert.Contains("\"name\": \"Ollama (Solovix)\"", text);
        Assert.Contains("\"name\": \"Strata (Solovix)\"", text);
        Assert.Contains("\"name\": \"Strata\"", text);
        Assert.Contains("\"id\": \"gpt-oss:20b (ollama)\"", text);
        Assert.Contains("\"name\": \"gpt-oss:20b\"", text);
        Assert.Contains("\"id\": \"qwen4 (strata)\"", text);
        Assert.Contains("\"name\": \"qwen4\"", text);

        // Also ensure Disconnect removes both new groups and any leftover legacy "Solovix" group at once.
        var parsed = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsArray();
        parsed.Add(new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = "Solovix",
            ["vendor"] = "customendpoint",
            ["apiKey"] = "solovix",
            ["models"] = new System.Text.Json.Nodes.JsonArray()
        });
        File.WriteAllText(file, parsed.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

        Run("vscode", ClientAction.Disconnect);
        var after = File.ReadAllText(file);
        Assert.DoesNotContain("Solovix", after);
        Assert.Contains("\"name\": \"Strata\"", after);
        Assert.Contains("\"apiKey\": \"user-key\"", after);
        Assert.Equal(ClientState.NotConnected, _c.Status(Tool("vscode"), Port).State);
    }

    [Fact]
    public void Opencode_PerEngineProviders_CleansLegacySolovix_AndDisconnectRemovesAll()
    {
        const string withLegacy = """
            {
              "provider": {
                "anthropic": { "options": { "apiKey": "{env:ANTHROPIC_API_KEY}" } },
                "solovix": {
                  "npm": "@ai-sdk/openai-compatible",
                  "name": "Solovix",
                  "options": { "baseURL": "http://127.0.0.1:11111/v1" },
                  "models": { "old": { "name": "old" } }
                }
              },
              "model": "solovix/old"
            }
            """;
        var file = Write(@".config\opencode\opencode.json", withLegacy);
        Assert.Equal(ClientState.Connected, _c.Status(Tool("opencode"), Port).State);

        Run("opencode", ClientAction.Connect);
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("\"solovix\":", text);
        Assert.Contains("\"solovix-ollama\"", text);
        Assert.Contains("\"solovix-strata\"", text);
        Assert.Contains("\"name\": \"Ollama (Solovix)\"", text);
        Assert.Contains("\"name\": \"Strata (Solovix)\"", text);
        Assert.Contains("\"gpt-oss:20b (ollama)\"", text);
        Assert.Contains("\"name\": \"gpt-oss:20b\"", text);
        Assert.Contains("\"model\": \"solovix-strata/qwen4 (strata)\"", text);
        Assert.Contains("\"anthropic\"", text);

        Run("opencode", ClientAction.Disconnect);
        var after = File.ReadAllText(file);
        Assert.DoesNotContain("solovix-ollama", after);
        Assert.DoesNotContain("solovix-strata", after);
        Assert.DoesNotContain("\"solovix\":", after);
        Assert.Contains("\"anthropic\"", after);
        Assert.Equal(ClientState.NotConnected, _c.Status(Tool("opencode"), Port).State);
    }

    [Fact]
    public void Continue_WritesTaggedIdAndDisplayEngineName_ForSameModelInTwoEngines()
    {
        var all = new List<Solovix.Core.Control.ModelName>
        {
            new("gemma4:12b (ollama)", "gemma4:12b", "ollama"),
            new("gemma4:12b (strata)", "gemma4:12b", "strata")
        };
        var gw = new GatewayTarget(Port, GatewayModels.ConfigNames(all), null, GatewayModels.Engines(all));
        var file = Write(@".continue\config.yaml", ContinueYaml);
        Run("continue", ClientAction.Connect, gw);
        var text = File.ReadAllText(file).ReplaceLineEndings("\n");
        Assert.Contains("- name: \"gemma4:12b (Ollama)\"\n    provider: openai\n    model: \"gemma4:12b (ollama)\"", text);
        Assert.Contains("- name: \"gemma4:12b (Strata)\"\n    provider: openai\n    model: \"gemma4:12b (strata)\"", text);
    }
}
