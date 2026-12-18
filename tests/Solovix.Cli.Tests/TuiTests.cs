using Solovix.Cli;
using Solovix.Cli.Tui;
using Solovix.Core.Control;
using Xunit;

namespace Solovix.Cli.Tests;

public sealed class TuiTests : IAsyncDisposable
{
    private readonly CliHarness _h = new();

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    private static string En(string tr, string en) => en;

    private static StatusDto Status(IReadOnlyList<BackendDto> backends, IReadOnlyList<LoadedModelDto>? loaded = null) => new(
        new DaemonDto(1, "1.0.0", DateTimeOffset.Now, "p", "c"),
        new GatewayDto(true, "127.0.0.1", 11433, "http://127.0.0.1:11433/v1", null),
        false, "loaded_model_priority", "lru", true,
        new MemoryDto(32768, 16384, 16384, 12288, 4096, "GPU", true),
        null, [], loaded ?? [], backends, [new PinDto("strata", 9182, "127.0.0.1:18082", true, true, null)], []);

    [Fact]
    public void TuiState_FromStatus_GroupsEnginesByProvider()
    {
        var backends = new List<BackendDto>
        {
            new("strata", "127.0.0.1", 18083, true, false, null, ["qwen-b"]),
            new("ollama", "127.0.0.1", 11434, true, false, null, ["gemma4:12b"]),
            new("strata", "127.0.0.1", 18082, false, false, null, ["qwen-a"])
        };
        var models = new List<ModelDto>
        {
            new("gemma4:12b (ollama)", "gemma4:12b", "ollama", "127.0.0.1", 11434, true, false, 7000),
            new("qwen-a (strata)", "qwen-a", "strata", "127.0.0.1", 18082, false, true, null),
            new("qwen-b (strata)", "qwen-b", "strata", "127.0.0.1", 18083, true, true, null)
        };
        var loaded = new List<LoadedModelDto> { new("gemma4:12b", "gemma4:12b (ollama)", "ollama", 11434, "vram", 7000, 7000, "k") };

        var s = TuiState.From(Status(backends, loaded), models, [], En);

        var lines = s.Engines.Select(e => e.Text).ToList();
        var ollama = lines.FindIndex(l => l.Contains("Ollama"));
        var strata = lines.FindIndex(l => l.Contains("Strata"));
        Assert.True(ollama >= 0 && strata > ollama, string.Join("\n", lines));
        Assert.Contains("(1/2 online)", lines[strata]);
        // Strata servers are ordered by port under one header.
        Assert.True(lines.FindIndex(l => l.Contains(":18082")) < lines.FindIndex(l => l.Contains(":18083")));
        var gemma = s.Engines.Single(e => e.ModelId == "gemma4:12b (ollama)");
        Assert.Contains("[V]", gemma.Text);
        Assert.Equal(0.25, s.VramFraction, 3);
        Assert.Equal(0.5, s.RamFraction, 3);
        Assert.Contains("http://127.0.0.1:11433/v1", s.Header);
        Assert.Equal([9182], s.Ports);
    }

    [Fact]
    public void TuiState_Disconnected_SaysHowToStart()
    {
        var s = TuiState.From(null, [], [], En);
        Assert.False(s.Connected);
        Assert.Contains("/start", s.Header);
    }

    [Fact]
    public void Completion_CompletesCommandAndModelIds()
    {
        var ctx = new CliContext { IsTty = false };
        var root = CliApp.BuildTree(ctx);
        var state = new TuiState { ModelIds = ["gpt-oss:20b (ollama)", "gemma4:12b (ollama)"], EngineIds = ["ollama-11434"], Ports = [9182] };

        Assert.Equal("/models ", TuiCompletion.Complete(root, "/mod", state, out _));
        Assert.Equal("/models unload \"gpt-oss:20b (ollama)\" ", TuiCompletion.Complete(root, "/models unload gp", state, out _));
        Assert.Equal("/pin disable 9182 ", TuiCompletion.Complete(root, "/pin disable ", state, out _));
        Assert.Equal("/engine test ollama-11434 ", TuiCompletion.Complete(root, "/engine test ol", state, out _));

        // Several matches: candidates listed, line extended to the common prefix.
        TuiCompletion.Complete(root, "/models ", state, out var subs);
        Assert.Contains("unload", subs);
        Assert.Contains("list", subs);
    }

    [Fact]
    public async Task Controller_RunsStatusCommand_AndShowsDaemonData()
    {
        var ollama = await _h.Engines.StartOllamaAsync();
        _h.DiscoveryPorts = [ollama.Port];
        Assert.Equal(0, (await _h.RunAsync("start")).ExitCode);

        var ctx = _h.CreateContext(new StringWriter(), new StringWriter());
        ctx.Lang = "en";
        var tui = new TuiController(ctx);
        await tui.RefreshAsync(CancellationToken.None);
        Assert.True(tui.State.Connected);
        Assert.Contains(tui.State.Engines, e => e.ModelId == "gpt-oss:20b (ollama)");

        await tui.SubmitAsync("/status", CancellationToken.None);
        var url = $"http://{_h.Host!.Runtime.Gateway.BoundHost}:{_h.Host.Runtime.Gateway.BoundPort}/v1";
        Assert.Contains(tui.Log, l => l.Contains(url));
        Assert.Contains(tui.Log, l => l.StartsWith("> /status"));

        await tui.SubmitAsync("/models nope", CancellationToken.None);
        Assert.Contains(tui.Log, l => l.Contains("exit 2"));

        await tui.ToggleGamingAsync(CancellationToken.None);
        Assert.True(_h.Host.Runtime.GamingMode.IsEnabled);

        Assert.False(tui.QuitRequested);
        await tui.SubmitAsync("q", CancellationToken.None);
        Assert.True(tui.QuitRequested);
    }

    [Fact]
    public async Task Controller_WithoutDaemon_OffersStart()
    {
        var ctx = _h.CreateContext(new StringWriter(), new StringWriter());
        var tui = new TuiController(ctx);
        await tui.RefreshAsync(CancellationToken.None);
        Assert.False(tui.State.Connected);
        Assert.True(tui.NeedsDaemon);

        await tui.StartDaemonAsync(CancellationToken.None);
        await tui.RefreshAsync(CancellationToken.None);
        Assert.True(tui.State.Connected);
    }
}
