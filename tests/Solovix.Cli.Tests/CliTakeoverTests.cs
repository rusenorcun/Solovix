using Solovix.Cli;
using Solovix.Cli.Tui;
using Solovix.Core.Engines;
using Solovix.Core.Tests;
using Xunit;

namespace Solovix.Cli.Tests;

public sealed class CliTakeoverTests : IAsyncDisposable
{
    private readonly CliHarness _h = new();

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    [Fact]
    public async Task Status_WorksOfflineAndOnline_WithJsonAndHumanOutput()
    {
        _h.Takeover.OllamaInstalled = true;
        var off = await _h.RunAsync("takeover", "status", "--json");
        Assert.Equal(ExitCodes.Ok, off.ExitCode);
        Assert.Equal("offline", off.Json["daemon"]!.GetValue<string>());
        Assert.Contains(off.Json["engines"]!.AsArray(), e => e!["id"]!.GetValue<string>() == "ollama" && e["state"]!.GetValue<string>() == "direct");

        var human = await _h.RunAsync("takeover");
        Assert.Equal(ExitCodes.Ok, human.ExitCode);
        Assert.Contains("Ollama", human.Out);
    }

    [Fact]
    public async Task Takeover_ShortName_DryRun_Confirmation_Apply_And_Release()
    {
        await _h.Takeover.StartInitialOllamaAsync();
        Assert.Equal(0, (await _h.RunAsync("start")).ExitCode);

        // Requires --yes in non-interactive / --json mode
        var ask = await _h.RunAsync("takeover", "oll", "--json");
        Assert.Equal(ExitCodes.Usage, ask.ExitCode);
        Assert.Equal("confirmation_required", ask.Json["error"]!["code"]!.GetValue<string>());

        // --dry-run changes nothing
        var dry = await _h.RunAsync("takeover", "oll", "--dry-run", "--json");
        Assert.Equal(ExitCodes.Ok, dry.ExitCode);
        Assert.False(dry.Json["applied"]!.GetValue<bool>());
        Assert.Null(_h.Takeover.MemoryEnv.Read("OLLAMA_HOST"));

        // Apply with short name `oll`
        var take = await _h.RunAsync("takeover", "oll", "--yes", "--json");
        Assert.Equal(ExitCodes.Ok, take.ExitCode);
        Assert.True(take.Json["applied"]!.GetValue<bool>());
        Assert.NotNull(_h.Takeover.MemoryEnv.Read("OLLAMA_HOST"));

        var st = await _h.RunAsync("takeover", "status", "--json");
        Assert.Equal("through_solovix", st.Json["engines"]!.AsArray().Single(e => e!["id"]!.GetValue<string>() == "ollama")!["state"]!.GetValue<string>());

        // Release with short name `oll`
        var rel = await _h.RunAsync("release", "oll", "--yes", "--json");
        Assert.Equal(ExitCodes.Ok, rel.ExitCode);
        Assert.Null(_h.Takeover.MemoryEnv.Read("OLLAMA_HOST"));
    }

    [Fact]
    public async Task PortInUse_ExitsWith5_AndJsonIncludesPortPidProcessAndTask()
    {
        _h.Takeover.OllamaInstalled = true;
        var pubPort = _h.Takeover.OllamaDefaultPort;
        _h.Takeover.ForeignOwners[pubPort] = new PortOwner(pubPort, 4242, "python", @"C:\tools\vram-proxy.py");
        _h.Takeover.AutostartOrigins[4242] = ("VRAM Proxy", null);

        Assert.Equal(0, (await _h.RunAsync("start")).ExitCode);

        var r = await _h.RunAsync("takeover", "ollama", "--yes", "--json");
        Assert.Equal(ExitCodes.Upstream, r.ExitCode); // exit code 5
        Assert.Equal("port_in_use", r.Json["error"]!["code"]!.GetValue<string>());
        Assert.Equal(pubPort, r.Json["port"]!.GetValue<int>());
        Assert.Equal(4242, r.Json["pid"]!.GetValue<int>());
        Assert.Equal("python.exe", r.Json["process"]!.GetValue<string>());
        Assert.Equal("VRAM Proxy", r.Json["task"]!.GetValue<string>());
    }

    [Fact]
    public async Task OfflineReleaseAll_CleansUpLeftoverStateWithoutDaemon()
    {
        await _h.Takeover.StartInitialOllamaAsync();
        Assert.Equal(0, (await _h.RunAsync("start")).ExitCode);
        Assert.Equal(0, (await _h.RunAsync("takeover", "ollama", "--yes")).ExitCode);

        // Snapshot crashed state, stop daemon, re-plant takeover.json + env so daemon is offline
        var crashedJson = File.ReadAllText(_h.Paths.TakeoverFile);
        var mutatedEnv = _h.Takeover.MemoryEnv.Read("OLLAMA_HOST");
        Assert.Equal(0, (await _h.RunAsync("stop")).ExitCode);

        File.WriteAllText(_h.Paths.TakeoverFile, crashedJson);
        _h.Takeover.MemoryEnv.Write("OLLAMA_HOST", mutatedEnv);

        var rel = await _h.RunAsync("release", "--all", "--yes", "--json");
        Assert.Equal(ExitCodes.Ok, rel.ExitCode);
        Assert.Null(_h.Takeover.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.False(File.Exists(_h.Paths.TakeoverFile));
    }

    [Fact]
    public async Task TuiController_ShowsTakeoverBadgesAndCompletesCommands()
    {
        await _h.Takeover.StartInitialOllamaAsync();
        Assert.Equal(0, (await _h.RunAsync("start")).ExitCode);
        Assert.Equal(0, (await _h.RunAsync("takeover", "ollama", "--yes")).ExitCode);

        var outW = new StringWriter();
        var errW = new StringWriter();
        var ctx = _h.CreateContext(outW, errW);
        using var tui = new TuiController(ctx);
        await tui.RefreshAsync(CancellationToken.None);

        Assert.Contains(tui.State.Engines, e => e.ProviderKey == "ollama" && e.Text.Contains("through Solovix"));

        var candidates = TuiCompletion.Candidates(tui.Root, "/takeover ol", tui.State);
        Assert.Contains("ollama", candidates);
    }
}
