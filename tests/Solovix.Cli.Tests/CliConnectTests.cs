using Solovix.Core.Tests;
using Xunit;

namespace Solovix.Cli.Tests;

/// <summary>connect / disconnect / connect reset against a temporary home folder (never the real tool settings).</summary>
public sealed class CliConnectTests : IAsyncDisposable
{
    private readonly CliHarness _h = new();

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    private string ClaudeFile => Path.Combine(_h.Home, ".claude", "settings.json");

    [Fact]
    public async Task List_ShowsEveryToolAndTheGuides()
    {
        Directory.CreateDirectory(Path.Combine(_h.Home, ".claude"));
        var r = await _h.RunAsync("connect", "--json");
        Assert.Equal(0, r.ExitCode);
        var tools = r.Json["tools"]!.AsArray();
        Assert.Equal("not_connected", tools.Single(t => t!["id"]!.GetValue<string>() == "claude")!["state"]!.GetValue<string>());
        Assert.Equal("not_installed", tools.Single(t => t!["id"]!.GetValue<string>() == "codex")!["state"]!.GetValue<string>());
        Assert.Contains(r.Json["guides"]!.AsArray(), g => g!["id"]!.GetValue<string>() == "cline");
        Assert.Contains("claude", (await _h.RunAsync("connect")).Out);
    }

    [Fact]
    public async Task Connect_NeedsYesWhenNotInteractive_DryRunWritesNothing_ThenApplyAndDisconnect()
    {
        Directory.CreateDirectory(Path.Combine(_h.Home, ".claude"));
        File.WriteAllText(ClaudeFile, "{ \"env\": { \"KEEP\": \"1\" } }");

        var ask = await _h.RunAsync("connect", "cla", "--model", "qwen4", "--json");
        Assert.Equal(2, ask.ExitCode);
        Assert.Equal("confirmation_required", ask.Json["error"]!["code"]!.GetValue<string>());

        var dry = await _h.RunAsync("connect", "claude", "--model", "qwen4", "--dry-run", "--json");
        Assert.Equal(0, dry.ExitCode);
        Assert.False(dry.Json["applied"]!.GetValue<bool>());
        Assert.Contains(dry.Json["results"]![0]!["changes"]!.AsArray(), c => c!["key"]!.GetValue<string>() == "env.ANTHROPIC_BASE_URL");
        Assert.Equal("{ \"env\": { \"KEEP\": \"1\" } }", File.ReadAllText(ClaudeFile));

        var yes = await _h.RunAsync("connect", "claude", "--model", "qwen4", "--yes", "--json");
        Assert.Equal(0, yes.ExitCode);
        Assert.NotNull(yes.Json["results"]![0]!["backup"]);
        Assert.Contains("\"ANTHROPIC_MODEL\": \"qwen4\"", File.ReadAllText(ClaudeFile));

        var list = await _h.RunAsync("connect", "--json");
        Assert.Equal("connected", list.Json["tools"]!.AsArray().Single(t => t!["id"]!.GetValue<string>() == "claude")!["state"]!.GetValue<string>());

        Assert.Equal(0, (await _h.RunAsync("disconnect", "claude", "--yes")).ExitCode);
        Assert.Equal("{ \"env\": { \"KEEP\": \"1\" } }", File.ReadAllText(ClaudeFile));
    }

    [Fact]
    public async Task Connect_WithoutModelAndNoDaemon_Exit3()
    {
        Directory.CreateDirectory(Path.Combine(_h.Home, ".claude"));
        var r = await _h.RunAsync("connect", "claude", "--yes", "--json");
        Assert.Equal(3, r.ExitCode);
        Assert.Equal("no_models", r.Json["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnknownAmbiguousAndGuideTools()
    {
        Assert.Equal(4, (await _h.RunAsync("connect", "emacs", "--yes")).ExitCode);
        var amb = await _h.RunAsync("connect", "co", "--yes", "--json");
        Assert.Equal(2, amb.ExitCode);
        Assert.Equal("ambiguous_tool", amb.Json["error"]!["code"]!.GetValue<string>());
        var cline = await _h.RunAsync("connect", "cline", "--yes");
        Assert.Equal(4, cline.ExitCode);
        Assert.Contains("connect guide cline", cline.Err);
        var notInstalled = await _h.RunAsync("connect", "codex", "--model", "x", "--yes", "--json");
        Assert.Equal("not_installed", notInstalled.Json["error"]!["code"]!.GetValue<string>());

        var guide = await _h.RunAsync("connect", "guide", "cline", "--json");
        Assert.Equal(0, guide.ExitCode);
        Assert.EndsWith("/v1", guide.Json[0]!["base_url"]!.GetValue<string>());
        Assert.Contains("Base URL", (await _h.RunAsync("connect", "guide", "cline")).Out);
    }

    [Fact]
    public async Task Reset_RemovesOverrides()
    {
        Directory.CreateDirectory(Path.Combine(_h.Home, ".codex"));
        var file = Path.Combine(_h.Home, ".codex", "config.toml");
        File.WriteAllText(file, "model = \"x\"\nopenai_base_url = \"http://proxy\"\nsandbox_mode = \"read-only\"\n");
        Assert.Equal(2, (await _h.RunAsync("connect", "reset", "codex")).ExitCode); // needs --yes here
        Assert.Equal(0, (await _h.RunAsync("connect", "reset", "codex", "--yes")).ExitCode);
        Assert.Equal("sandbox_mode = \"read-only\"\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task All_ConnectsInstalledToolsWithOneShortModelName()
    {
        var ollama = await _h.Engines.StartOllamaAsync();
        _h.DiscoveryPorts = [ollama.Port];
        Assert.Equal(0, (await _h.RunAsync("start")).ExitCode);
        Directory.CreateDirectory(Path.Combine(_h.Home, ".claude"));
        Directory.CreateDirectory(Path.Combine(_h.Home, ".continue"));

        var r = await _h.RunAsync("connect", "--all", "-m", "gemma4", "--yes", "--json");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(["continue", "claude"], r.Json["results"]!.AsArray().Select(x => x!["tool"]!.GetValue<string>()));
        Assert.Contains("\"ANTHROPIC_MODEL\": \"gemma4:12b (ollama)\"", File.ReadAllText(ClaudeFile));
        Assert.Contains("model: \"gpt-oss:20b (ollama)\"", File.ReadAllText(Path.Combine(_h.Home, ".continue", "config.yaml")));

        var guide = await _h.RunAsync("connect", "guide", "cline");
        Assert.Equal(0, guide.ExitCode);
        Assert.Contains("(ollama)", guide.Out);

        var off = await _h.RunAsync("disconnect", "--all", "--yes", "--json");
        Assert.Equal(0, off.ExitCode);
        Assert.Equal(2, off.Json["results"]!.AsArray().Count);
        Assert.DoesNotContain("ANTHROPIC", File.ReadAllText(ClaudeFile));
    }

    [Fact]
    public async Task Connect_PartialModelName_ResolvesToTaggedId_EvenWhenTagModelsIsFalse()
    {
        var ollama = await _h.Engines.StartOllamaAsync();
        _h.DiscoveryPorts = [ollama.Port];
        Assert.Equal(0, (await _h.RunAsync("config", "set", "gateway.tag_models", "false")).ExitCode);
        Assert.Equal(0, (await _h.RunAsync("start")).ExitCode);
        Directory.CreateDirectory(Path.Combine(_h.Home, ".claude"));

        var r = await _h.RunAsync("connect", "claude", "--model", "gemma4", "--yes", "--json");
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("\"ANTHROPIC_MODEL\": \"gemma4:12b (ollama)\"", File.ReadAllText(ClaudeFile));
    }
}
