using Solovix.Core.Engines;
using Solovix.Core.Logging;
using Solovix.Core.Memory;
using Solovix.Core.Models;
using Solovix.Core.Scheduling;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class RequestCoordinatorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "solovix_test_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    private sealed class StubMemoryMonitor : IMemoryMonitor
    {
        public MemorySnapshot GetSnapshot(bool forceFresh = false)
            => new(64L * 1024 * 1024 * 1024, 32L * 1024 * 1024 * 1024, 16L * 1024 * 1024 * 1024, 14L * 1024 * 1024 * 1024, 2L * 1024 * 1024 * 1024, "TestGPU", true, DateTimeOffset.UtcNow);

        public SafeParkDecision EvaluateSafeParking(MemorySnapshot s, IReadOnlyList<LoadedModelInfo> c, long? i, AppSettings st, string tk)
            => new(true, 0, 0, 0, 100, 0, s.AvailableRamBytes, s.AvailableVramBytes, "ok");
    }

    private sealed class StubAdapter : IEngineAdapter
    {
        public Task<List<ModelDescriptor>> FetchModelsAsync(BackendInfo b, TimeSpan t, CancellationToken ct = default) => Task.FromResult(new List<ModelDescriptor>());
        public Task<List<LoadedModelInfo>> ProbeLoadedModelsAsync(BackendInfo b, TimeSpan t, CancellationToken ct = default) => Task.FromResult(new List<LoadedModelInfo>());
        public Task<bool> UnloadModelAsync(LoadedModelInfo l, TimeSpan t, CancellationToken ct = default) => Task.FromResult(true);
        public Task<ParkOutcome> ParkModelToRamAsync(LoadedModelInfo l, string k, TimeSpan t, CancellationToken ct = default) => Task.FromResult(ParkOutcome.ParkedInRam);
    }

    [Fact]
    public async Task StrictFifoPreservesArrivalOrder()
    {
        var settings = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        settings.Patch(s => s.QueuePolicy = QueuePolicy.StrictFifo);
        var logs = new LogStore(Path.Combine(_tempDir, "logs"));
        var coord = new RequestCoordinator(settings, new StubAdapter(), new StubMemoryMonitor(), logs);

        var t1 = await coord.AcquireAsync(1, "infer", "ollama:11434:modelA:latest", "ollama", "modelA", null, "/v1/chat", "127.0.0.1");

        var order = new List<long>();
        var t2Task = Task.Run(async () =>
        {
            var t = await coord.AcquireAsync(2, "infer", "strata:18082", "strata", "qwen", null, "/v1/chat", "127.0.0.1");
            lock (order) order.Add(t.ReqId);
            coord.Release(t);
        });
        await Task.Delay(40);
        var t3Task = Task.Run(async () =>
        {
            var t = await coord.AcquireAsync(3, "infer", "ollama:11434:modelA:latest", "ollama", "modelA", null, "/v1/chat", "127.0.0.1");
            lock (order) order.Add(t.ReqId);
            coord.Release(t);
        });
        await Task.Delay(40);

        coord.Release(t1);
        await Task.WhenAll(t2Task, t3Task);

        Assert.Equal([2L, 3L], order);
    }

    [Fact]
    public async Task LoadedModelPriorityAllowsJumpAheadWithStarvationProtection()
    {
        var settings = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        settings.Patch(s =>
        {
            s.QueuePolicy = QueuePolicy.LoadedModelPriority;
            s.MaxSkipCount = 2;
        });
        var logs = new LogStore(Path.Combine(_tempDir, "logs"));
        var coord = new RequestCoordinator(settings, new StubAdapter(), new StubMemoryMonitor(), logs);

        // Request #1 loads modelA
        var t1 = await coord.AcquireAsync(1, "infer", "ollama:11434:modelA:latest", "ollama", "modelA", null, "/v1/chat", "127.0.0.1");

        var completionOrder = new List<(long ReqId, bool Prioritized)>();

        // Request #2 wants modelB (must wait behind #1)
        var t2Task = Task.Run(async () =>
        {
            var t = await coord.AcquireAsync(2, "infer", "strata:18082", "strata", "qwen", null, "/v1/chat", "127.0.0.1");
            lock (completionOrder) completionOrder.Add((t.ReqId, t.WasPrioritized));
            await Task.Delay(25);
            coord.Release(t);
        });
        await Task.Delay(40);

        // Requests #3, #4, #5 arrive for already-loaded modelA
        // With MaxSkipCount = 2: #3 and #4 jump ahead of #2, then #2 hits skip limit=2 and runs BEFORE #5!
        var t3Task = Task.Run(async () =>
        {
            var t = await coord.AcquireAsync(3, "infer", "ollama:11434:modelA:latest", "ollama", "modelA", null, "/v1/chat", "127.0.0.1");
            lock (completionOrder) completionOrder.Add((t.ReqId, t.WasPrioritized));
            await Task.Delay(25);
            coord.Release(t);
        });
        await Task.Delay(20);
        var t4Task = Task.Run(async () =>
        {
            var t = await coord.AcquireAsync(4, "infer", "ollama:11434:modelA:latest", "ollama", "modelA", null, "/v1/chat", "127.0.0.1");
            lock (completionOrder) completionOrder.Add((t.ReqId, t.WasPrioritized));
            await Task.Delay(25);
            coord.Release(t);
        });
        await Task.Delay(20);
        var t5Task = Task.Run(async () =>
        {
            var t = await coord.AcquireAsync(5, "infer", "ollama:11434:modelA:latest", "ollama", "modelA", null, "/v1/chat", "127.0.0.1");
            lock (completionOrder) completionOrder.Add((t.ReqId, t.WasPrioritized));
            await Task.Delay(25);
            coord.Release(t);
        });
        await Task.Delay(40);

        coord.Release(t1);
        await Task.WhenAll(t2Task, t3Task, t4Task, t5Task);

        Assert.Equal([3L, 4L, 2L, 5L], completionOrder.Select(x => x.ReqId).ToArray());
        Assert.True(completionOrder[0].Prioritized);
        Assert.True(completionOrder[1].Prioritized);
        Assert.False(completionOrder[2].Prioritized);
    }

    [Fact]
    public void SmallestModelFirstSelectsSmallestQueuedModel()
    {
        var q = new List<QueueTicket>
        {
            new() { ReqId = 1, Action = "infer", TargetKey = "k1", Engine = "ollama", ModelName = "big", EstimatedSizeBytes = 20_000, Path = "/v1", Client = "1" },
            new() { ReqId = 2, Action = "infer", TargetKey = "k2", Engine = "ollama", ModelName = "small", EstimatedSizeBytes = 1_000, Path = "/v1", Client = "1" }
        };

        var idx = RequestCoordinator.SelectNextTicketIndex(q, null, null, QueuePolicy.SmallestModelFirst, 3);
        Assert.Equal(1, idx);
    }
}
