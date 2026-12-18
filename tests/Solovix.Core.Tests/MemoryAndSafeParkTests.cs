using Solovix.Core.Engines;
using Solovix.Core.Logging;
using Solovix.Core.Memory;
using Solovix.Core.Models;
using Solovix.Core.Scheduling;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class MemoryAndSafeParkTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "solovix_mem_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    private sealed class FixedMemoryMonitor(long availRamGb, long availVramGb) : IMemoryMonitor
    {
        public MemorySnapshot GetSnapshot(bool forceFresh = false) => new(
            TotalRamBytes: 64L * 1024 * 1024 * 1024,
            AvailableRamBytes: availRamGb * 1024 * 1024 * 1024,
            TotalVramBytes: 16L * 1024 * 1024 * 1024,
            AvailableVramBytes: availVramGb * 1024 * 1024 * 1024,
            UsedVramBytes: (16 - availVramGb) * 1024 * 1024 * 1024,
            GpuName: "MockGPU",
            HasGpu: true,
            SampledAt: DateTimeOffset.UtcNow);

        public SafeParkDecision EvaluateSafeParking(
            MemorySnapshot snapshot,
            IReadOnlyList<LoadedModelInfo> currentlyLoaded,
            long? incomingModelBytes,
            AppSettings settings,
            string targetKey)
            => new SystemMemoryMonitor().EvaluateSafeParking(snapshot, currentlyLoaded, incomingModelBytes, settings, targetKey);
    }

    private sealed class RecordingAdapter : IEngineAdapter
    {
        public List<LoadedModelInfo> Loaded { get; } = [];
        public int OllamaParkCalls { get; private set; }
        public int StrataUnloadCalls { get; private set; }

        public Task<List<ModelDescriptor>> FetchModelsAsync(BackendInfo b, TimeSpan t, CancellationToken ct = default)
            => Task.FromResult(new List<ModelDescriptor>());

        public Task<List<LoadedModelInfo>> ProbeLoadedModelsAsync(BackendInfo b, TimeSpan t, CancellationToken ct = default)
            => Task.FromResult(Loaded.Where(x => x.Backend.Key == b.Key).ToList());

        public Task<bool> UnloadModelAsync(LoadedModelInfo loaded, TimeSpan t, CancellationToken ct = default)
        {
            if (loaded.Backend.Engine == "strata") StrataUnloadCalls++;
            Loaded.RemoveAll(x => x.TargetKey == loaded.TargetKey);
            return Task.FromResult(true);
        }

        public async Task<ParkOutcome> ParkModelToRamAsync(LoadedModelInfo loaded, string keepAlive, TimeSpan t, CancellationToken ct = default)
        {
            if (loaded.Backend.Engine == "ollama")
            {
                OllamaParkCalls++;
                Loaded.RemoveAll(x => x.TargetKey == loaded.TargetKey);
                Loaded.Add(loaded with { Residency = ModelResidency.RamParked, VramBytes = 0 });
                return ParkOutcome.ParkedInRam;
            }

            await UnloadModelAsync(loaded, t, ct);
            return ParkOutcome.FellBackToUnload;
        }
    }

    [Fact]
    public void SafeParkingBlocksWhenLoadedPlusIncomingExceedsRamPlusVram()
    {
        var mon = new FixedMemoryMonitor(availRamGb: 10, availVramGb: 8); // 18 GB total - 2 GB margin = 16 GB usable
        var settings = new AppSettings
        {
            EvictionPolicy = MemoryEvictionPolicy.ParkToRam,
            SafeParkingEnabled = true,
            MemorySafetyMarginMb = 2048
        };

        var ollama = new BackendInfo("ollama", "127.0.0.1", 11434, false, null, true, []);
        var loaded = new List<LoadedModelInfo>
        {
            new("ollama:11434:bigA:latest", ollama, "bigA:latest", ModelResidency.Vram, 10L * 1024 * 1024 * 1024, 10L * 1024 * 1024 * 1024)
        };

        // 10 GB loaded + 8 GB incoming = 18 GB > 16 GB usable => blocked!
        var blocked = mon.EvaluateSafeParking(mon.GetSnapshot(), loaded, 8L * 1024 * 1024 * 1024, settings, "strata:18082");
        Assert.False(blocked.Allowed);

        // 10 GB loaded + 5 GB incoming = 15 GB <= 16 GB usable => allowed!
        var allowed = mon.EvaluateSafeParking(mon.GetSnapshot(), loaded, 5L * 1024 * 1024 * 1024, settings, "strata:18082");
        Assert.True(allowed.Allowed);
    }

    [Fact]
    public void FullUnloadCountsVramOfModelsAboutToBeEvicted()
    {
        // 4 GB RAM + 1 GB VRAM free; a 12 GB model sits in VRAM and will be unloaded first.
        var mon = new FixedMemoryMonitor(availRamGb: 4, availVramGb: 1);
        var settings = new AppSettings
        {
            EvictionPolicy = MemoryEvictionPolicy.FullUnload,
            SafeParkingEnabled = true,
            MemorySafetyMarginMb = 0
        };
        var ollama = new BackendInfo("ollama", "127.0.0.1", 11433, false, null, true, []);
        const long gb = 1024L * 1024 * 1024;
        var loaded = new List<LoadedModelInfo>
        {
            new("ollama:11433:gpt-oss:20b", ollama, "gpt-oss:20b", ModelResidency.Vram, 12 * gb, 12 * gb)
        };

        // After eviction 4 + 1 + 12 = 17 GB is free: a 10 GB model fits.
        Assert.True(mon.EvaluateSafeParking(mon.GetSnapshot(), loaded, 10 * gb, settings, "strata:18082").Allowed);
        // 20 GB still does not.
        Assert.False(mon.EvaluateSafeParking(mon.GetSnapshot(), loaded, 20 * gb, settings, "strata:18082").Allowed);
    }

    [Fact]
    public void HungGpuQueryTimesOutInsteadOfBlocking()
    {
        // Stand-in for an nvidia-smi that never answers.
        var mon = new SystemMemoryMonitor("powershell.exe", "-NoProfile -Command Start-Sleep -Seconds 20", TimeSpan.FromMilliseconds(800));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var snap = mon.GetSnapshot(forceFresh: true);
        sw.Stop();

        Assert.False(snap.HasGpu);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"GPU query blocked for {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void SafeParkingConservativeModeBlocksUnknownSize()
    {
        var mon = new FixedMemoryMonitor(availRamGb: 32, availVramGb: 16);
        var settings = new AppSettings
        {
            SafeParkingEnabled = true,
            UnknownSizePolicy = UnknownModelSizePolicy.BlockConservatively
        };

        var decision = mon.EvaluateSafeParking(mon.GetSnapshot(), [], null, settings, "openai:8000");
        Assert.False(decision.Allowed);
    }

    [Fact]
    public async Task ParkToRamUsesNumGpuZeroOnOllamaAndFallsBackToUnloadOnStrata()
    {
        var settings = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        settings.Patch(s =>
        {
            s.EvictionPolicy = MemoryEvictionPolicy.ParkToRam;
            s.SafeParkingEnabled = true;
            s.UnloadSettleSec = 0;
        });

        var logs = new LogStore(Path.Combine(_tempDir, "logs"));
        var adapter = new RecordingAdapter();
        var mon = new FixedMemoryMonitor(availRamGb: 64, availVramGb: 16);
        var coord = new RequestCoordinator(settings, adapter, mon, logs);

        var ollama = new BackendInfo("ollama", "127.0.0.1", 11434, false, null, true, []);
        var strata = new BackendInfo("strata", "127.0.0.1", 18082, false, null, true, []);
        var backends = new List<BackendInfo> { ollama, strata };

        // 1. Ollama loaded in VRAM -> switching to Strata should park Ollama to RAM
        adapter.Loaded.Add(new LoadedModelInfo("ollama:11434:gemma:latest", ollama, "gemma:latest", ModelResidency.Vram, 4L * 1024 * 1024 * 1024, 4L * 1024 * 1024 * 1024));
        var r1 = await coord.EnsureTargetMemoryReadyAsync(backends, "strata:18082", "strata", "qwen4", 4L * 1024 * 1024 * 1024, 1);
        Assert.True(r1.Success);
        Assert.Equal(1, adapter.OllamaParkCalls);
        Assert.Contains(logs.GetRecentLifecycle(), l => l.EventType == "model_parked_ram");

        // 2. Strata loaded in VRAM -> switching to Ollama should fall back to Strata full unload and log park_fallback_unload
        adapter.Loaded.Add(new LoadedModelInfo("strata:18082", strata, "qwen4", ModelResidency.Vram, 4L * 1024 * 1024 * 1024, 4L * 1024 * 1024 * 1024));
        var r2 = await coord.EnsureTargetMemoryReadyAsync(backends, "ollama:11434:gemma:latest", "ollama", "gemma:latest", 4L * 1024 * 1024 * 1024, 2);
        Assert.True(r2.Success);
        Assert.Equal(1, adapter.StrataUnloadCalls);
        Assert.Contains(logs.GetRecentLifecycle(), l => l.EventType == "park_fallback_unload");
    }
}
