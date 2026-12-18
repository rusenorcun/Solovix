using Solovix.Cli;
using Xunit;

namespace Solovix.Cli.Tests;

/// <summary>Commands against a daemon running in this process (mock Ollama, fake discovery).</summary>
public sealed class CliDaemonTests : IAsyncDisposable
{
    private readonly CliHarness _h = new();

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    [Fact]
    public async Task Start_Status_Models_ConfigSet_Gaming_Stop()
    {
        var ollama = await _h.Engines.StartOllamaAsync();
        _h.DiscoveryPorts = [ollama.Port];

        var start = await _h.RunAsync("start", "--json");
        Assert.Equal(0, start.ExitCode);
        Assert.False(start.Json["already_running"]!.GetValue<bool>());
        Assert.True(start.Json["gateway"]!["running"]!.GetValue<bool>());

        var again = await _h.RunAsync("start", "--json");
        Assert.True(again.Json["already_running"]!.GetValue<bool>());

        var status = await _h.RunAsync("status", "--json");
        Assert.Equal(0, status.ExitCode);
        Assert.Equal(_h.Pipe, status.Json["daemon"]!["pipe"]!.GetValue<string>());
        Assert.StartsWith("http://127.0.0.1:", status.Json["gateway"]!["url"]!.GetValue<string>());

        var models = await _h.RunAsync("models", "list", "--refresh", "--json");
        Assert.Equal(0, models.ExitCode);
        var ids = models.Json.AsArray().Select(m => m!["id"]!.GetValue<string>()).ToList();
        Assert.Contains("gpt-oss:20b (ollama)", ids);

        // Changes go through the daemon and reach both the running settings and the file.
        var set = await _h.RunAsync("config", "set", "queue.policy", "fifo", "--json");
        Assert.Equal("running", set.Json["daemon"]!.GetValue<string>());
        Assert.Equal(Solovix.Core.Models.QueuePolicy.StrictFifo, _h.Host!.Runtime.Settings.Current.QueuePolicy);
        Assert.Contains("strict_fifo", File.ReadAllText(_h.Paths.ConfigFile));

        Assert.Equal(0, (await _h.RunAsync("gaming", "on")).ExitCode);
        Assert.True(_h.Host.Runtime.GamingMode.IsEnabled);
        Assert.Equal("true", (await _h.RunAsync("gaming", "status")).Out.Trim());
        Assert.Equal(0, (await _h.RunAsync("gaming", "off")).ExitCode);

        var engines = await _h.RunAsync("engine", "list", "--json");
        Assert.Contains(engines.Json.AsArray(), e => e!["type"]!.GetValue<string>() == "ollama" && e["online"]!.GetValue<bool>());

        var logs = await _h.RunAsync("logs", "lifecycle", "--json");
        Assert.Contains(logs.Json.AsArray(), e => e!["event_type"]!.GetValue<string>() == "daemon_started");

        var stop = await _h.RunAsync("stop", "--json");
        Assert.Equal(0, stop.ExitCode);
        Assert.False(_h.Host.IsRunning);
        Assert.Equal(ExitCodes.DaemonNotRunning, (await _h.RunAsync("models", "list")).ExitCode);
    }

    [Fact]
    public async Task Unload_NeedsModelOrAll()
    {
        await _h.RunAsync("start");
        Assert.Equal(ExitCodes.Usage, (await _h.RunAsync("models", "unload")).ExitCode);
        Assert.Equal(0, (await _h.RunAsync("models", "unload", "--all", "--yes")).ExitCode);
    }
}
