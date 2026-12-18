using Solovix.Core.Engines;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class EngineRegistryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "solovix_reg_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class SlowCountingDiscovery(TimeSpan delay, List<BackendInfo> result) : IPortDiscovery
    {
        private int _calls;
        public int Calls => _calls;

        public async Task<List<BackendInfo>> DiscoverAsync(string host = "127.0.0.1", IEnumerable<int>? explicitPorts = null,
            IEnumerable<int>? ignorePorts = null, TimeSpan? probeTimeout = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(delay, ct);
            return [.. result];
        }

        public Task<BackendInfo?> FingerprintPortAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
            => Task.FromResult<BackendInfo?>(null);
    }

    private SettingsStore NewSettings(double autoRefreshSec = 15)
    {
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));
        store.Patch(s => s.AutoRefreshSec = autoRefreshSec);
        return store;
    }

    private static BackendInfo Strata(int port, string model)
        => new("strata", "127.0.0.1", port, false, null, true, [new ModelDescriptor(model, "strata")]);

    [Fact]
    public async Task ConcurrentRescansShareScans()
    {
        var disc = new SlowCountingDiscovery(TimeSpan.FromMilliseconds(300), [Strata(18082, "a")]);
        var reg = new EngineRegistry(NewSettings(), disc);

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => reg.RescanAsync()));

        // One scan, plus at most one queued behind it; never one per caller.
        Assert.InRange(disc.Calls, 1, 2);
    }

    [Fact]
    public async Task StaleCacheIsServedImmediatelyAndRefreshedInBackground()
    {
        var disc = new SlowCountingDiscovery(TimeSpan.FromMilliseconds(1500), [Strata(18082, "a")]);
        var reg = new EngineRegistry(NewSettings(autoRefreshSec: 1), disc);
        await reg.RescanAsync();
        await Task.Delay(1100); // cache is now stale

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var backends = await reg.GetBackendsAsync();
        sw.Stop();

        Assert.Single(backends);
        Assert.True(sw.ElapsedMilliseconds < 500, $"request waited {sw.ElapsedMilliseconds} ms for a scan");
        await Task.Delay(100);
        Assert.Equal(2, disc.Calls);
    }

    [Fact]
    public async Task UnknownModelWithEngineHintIsNotSentToAnotherStrataServer()
    {
        var disc = new SlowCountingDiscovery(TimeSpan.Zero, [Strata(18082, "qwen4-35b"), Strata(18083, "qwen4-abl")]);
        var reg = new EngineRegistry(NewSettings(), disc);

        Assert.Null(await reg.ResolveAsync("does-not-exist (strata)"));

        var hit = await reg.ResolveAsync("qwen4-abl (strata)");
        Assert.Equal(18083, hit!.Value.Backend.Port);
    }

    [Fact]
    public async Task EngineHintStillReachesEngineThatListsNoModels()
    {
        var empty = new BackendInfo("openai", "127.0.0.1", 9000, true, "x", false, []);
        var disc = new SlowCountingDiscovery(TimeSpan.Zero, [empty]);
        var reg = new EngineRegistry(NewSettings(), disc);

        var hit = await reg.ResolveAsync("whatever (openai)");
        Assert.Equal(9000, hit!.Value.Backend.Port);
    }
}
