using System.Text.Json.Nodes;
using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class DaemonHostTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "solovix_dh_" + Guid.NewGuid().ToString("N"));
    private readonly string _pipe = "solovix-test-" + Guid.NewGuid().ToString("N");
    private readonly TestEngines _engines = new();
    private readonly List<DaemonHost> _hosts = [];

    private ConfigPaths Paths => new(_dir, Path.Combine(_dir, "run"));

    private DaemonHostOptions Options(TestEngines.CountingServiceManager? services = null, int[]? ports = null) => new()
    {
        Paths = Paths,
        PipeName = _pipe,
        MutexName = ControlPipe.MutexNameFor(_pipe),
        Memory = new TestEngines.PlentyMemory(),
        ServiceManager = services ?? new TestEngines.CountingServiceManager(),
        Discovery = new TestEngines.FixedDiscovery(ports ?? []),
        GatewayPortOverride = 0,
        ConfigDebounce = TimeSpan.FromMilliseconds(100)
    };

    private async Task<DaemonHost> StartAsync(DaemonHostOptions o)
    {
        Directory.CreateDirectory(_dir);
        var host = DaemonHost.TryAcquire(o) ?? throw new InvalidOperationException("mutex busy");
        _hosts.Add(host);
        await host.StartAsync();
        return host;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var h in _hosts) await h.DisposeAsync();
        await _engines.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task SecondInstance_IsRejected()
    {
        await StartAsync(Options());
        Assert.Null(DaemonHost.TryAcquire(Options()));
    }

    [Fact]
    public async Task Shutdown_ViaClient_RestoresStartedServices_AndReleasesEverything()
    {
        var services = new TestEngines.CountingServiceManager();
        var host = await StartAsync(Options(services));
        Assert.True(File.Exists(Paths.DaemonInfoFile));

        using var client = new ControlClient(_pipe);
        await client.ShutdownAsync();
        await host.WaitForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, services.StopAllCalls);
        Assert.False(host.IsRunning);
        Assert.False(File.Exists(Paths.DaemonInfoFile));
        Assert.False(await client.PingAsync());

        // The mutex is free again: a new daemon can start.
        var again = DaemonHost.TryAcquire(Options());
        Assert.NotNull(again);
        await again!.DisposeAsync();
    }

    [Fact]
    public async Task DaemonJson_DescribesTheDaemon()
    {
        await StartAsync(Options());
        var info = DaemonInfo.Read(Paths.DaemonInfoFile);
        Assert.NotNull(info);
        Assert.Equal(Environment.ProcessId, info!.Pid);
        Assert.Equal(_pipe, info.Pipe);
        Assert.False(string.IsNullOrWhiteSpace(info.Version));
    }

    [Fact]
    public async Task PinChange_RestartsGateway()
    {
        var host = await StartAsync(Options());
        using var client = new ControlClient(_pipe);
        var pinPort = TestEngines.FreePort();
        var targetPort = TestEngines.FreePort();

        await client.ApplyOpsAsync([ConfigOp.PinAdd(pinPort, $"127.0.0.1:{targetPort}", "test")]);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        IReadOnlyList<PinDto> pins = [];
        while (DateTime.UtcNow < deadline)
        {
            pins = await client.GetPinsAsync();
            if (pins.Any(p => p.Port == pinPort && p.Listening)) break;
            await Task.Delay(100);
        }
        Assert.Contains(pins, p => p.Port == pinPort && p.Listening);
        Assert.True(host.Runtime.Gateway.IsRunning);
        Assert.Contains(host.Runtime.Logs.GetRecentLifecycle(200), e => e.EventType == "gateway_restarted");
    }

    [Fact]
    public async Task HotReload_ExternalEdit_AppliesQueuePolicy()
    {
        var host = await StartAsync(Options());
        var node = JsonNode.Parse(File.ReadAllText(Paths.ConfigFile))!;
        node["queue"]!["policy"] = "strict_fifo";
        File.WriteAllText(Paths.ConfigFile, node.ToJsonString());

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && host.Runtime.Settings.Current.QueuePolicy != QueuePolicy.StrictFifo)
        {
            await Task.Delay(50);
        }
        Assert.Equal(QueuePolicy.StrictFifo, host.Runtime.Settings.Current.QueuePolicy);
    }

    [Fact]
    public async Task InvalidConfig_ShowsInStatus_AndLifecycle()
    {
        var host = await StartAsync(Options());
        File.WriteAllText(Paths.PinsFile, "{ nope");

        using var client = new ControlClient(_pipe);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        StatusDto st;
        do
        {
            st = await client.GetStatusAsync();
            if (st.ConfigErrors.Count > 0) break;
            await Task.Delay(50);
        } while (DateTime.UtcNow < deadline);

        Assert.Contains(st.ConfigErrors, e => e.File == Paths.PinsFile);
        Assert.Contains(host.Runtime.Logs.GetRecentLifecycle(200), e => e.EventType == "config_invalid");
    }

    [Fact]
    public async Task Migration_RunsOnDaemonStart()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Paths.LegacySettingsFile, """{ "maxSkipCount": 6 }""");
        var host = await StartAsync(Options());
        Assert.Equal(6, host.Runtime.Settings.Current.MaxSkipCount);
        Assert.True(File.Exists(Paths.LegacySettingsFile + ".migrated"));
    }
}
