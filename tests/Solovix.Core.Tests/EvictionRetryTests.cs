using Solovix.Core.Engines;
using Solovix.Core.Logging;
using Solovix.Core.Memory;
using Solovix.Core.Models;
using Solovix.Core.Scheduling;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class EvictionRetryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "solovix_evict_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>Accepts the unload at once but keeps reporting the model as loaded for a while, like Ollama.</summary>
    private sealed class SlowUnloadAdapter(BackendInfo backend, TimeSpan unloadLag) : IEngineAdapter
    {
        private DateTimeOffset? _goneAt;
        public int UnloadCalls;

        public Task<List<ModelDescriptor>> FetchModelsAsync(BackendInfo b, TimeSpan t, CancellationToken ct = default) => Task.FromResult(new List<ModelDescriptor>());

        public Task<List<LoadedModelInfo>> ProbeLoadedModelsAsync(BackendInfo b, TimeSpan t, CancellationToken ct = default)
        {
            var stillLoaded = _goneAt is null || DateTimeOffset.UtcNow < _goneAt;
            return Task.FromResult(stillLoaded
                ? new List<LoadedModelInfo> { new("ollama:11433:big", backend, "big", ModelResidency.Vram, 1, 1) }
                : []);
        }

        public Task<bool> UnloadModelAsync(LoadedModelInfo l, TimeSpan t, CancellationToken ct = default)
        {
            Interlocked.Increment(ref UnloadCalls);
            _goneAt ??= DateTimeOffset.UtcNow + unloadLag;
            return Task.FromResult(true);
        }

        public Task<ParkOutcome> ParkModelToRamAsync(LoadedModelInfo l, string k, TimeSpan t, CancellationToken ct = default)
            => Task.FromResult(ParkOutcome.Failed);
    }

    [Fact]
    public async Task UnloadIsNotResentWhileEngineIsStillUnloading()
    {
        var backend = new BackendInfo("ollama", "127.0.0.1", 11433, false, null, true, []);
        var adapter = new SlowUnloadAdapter(backend, TimeSpan.FromMilliseconds(1800));
        var settings = new SettingsStore(Path.Combine(_dir, "settings.json"));
        settings.Patch(s => { s.SafeParkingEnabled = false; s.UnloadSettleSec = 0; s.UnloadTimeoutSec = 10; });
        var coord = new RequestCoordinator(settings, adapter, new SystemMemoryMonitor(), new LogStore(Path.Combine(_dir, "logs")));

        var result = await coord.EnsureTargetMemoryReadyAsync([backend], "strata:18082", "strata", "qwen", null, 1);

        Assert.True(result.Success);
        Assert.Equal(1, adapter.UnloadCalls);
    }
}
