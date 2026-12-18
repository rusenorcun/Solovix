using Solovix.Core.Engines;
using Solovix.Core.Logging;
using Solovix.Core.Memory;
using Solovix.Core.Models;

namespace Solovix.Core.Scheduling;

public sealed class QueueTicket
{
    public required long ReqId { get; init; }
    public required string Action { get; init; }
    public required string TargetKey { get; init; }
    public required string Engine { get; init; }
    public required string ModelName { get; init; }
    public long? EstimatedSizeBytes { get; init; }
    public required string Path { get; init; }
    public required string Client { get; init; }
    public DateTimeOffset EnqueuedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAtUtc { get; set; }
    public int SkipCount { get; set; }
    public bool WasPrioritized { get; set; }
    internal TaskCompletionSource<QueueTicket> GrantTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed record MemoryPreparationResult(
    bool Success,
    int HttpStatus,
    string? ErrorMessage,
    IReadOnlyList<LoadedModelInfo> StuckModels);

public sealed record CoordinatorSnapshot(
    QueueTicket? Active,
    IReadOnlyList<QueueTicket> Queue,
    string? LastActiveTargetKey,
    string? LastActiveEngine);

public sealed class RequestCoordinator
{
    private readonly object _gate = new();
    private readonly List<QueueTicket> _queue = [];
    private readonly SettingsStore _settingsStore;
    private readonly IEngineAdapter _adapter;
    private readonly IMemoryMonitor _memory;
    private readonly LogStore _logs;

    private QueueTicket? _active;
    private long _seq;
    private string? _lastActiveTargetKey;
    private string? _lastActiveEngine;

    public event Action? StateChanged;

    public RequestCoordinator(
        SettingsStore settingsStore,
        IEngineAdapter adapter,
        IMemoryMonitor memory,
        LogStore logs)
    {
        _settingsStore = settingsStore;
        _adapter = adapter;
        _memory = memory;
        _logs = logs;
    }

    public long NextId() => Interlocked.Increment(ref _seq);

    public async Task<QueueTicket> AcquireAsync(
        long reqId,
        string action,
        string targetKey,
        string engine,
        string modelName,
        long? estimatedSizeBytes,
        string path,
        string client,
        CancellationToken ct = default)
    {
        var ticket = new QueueTicket
        {
            ReqId = reqId,
            Action = action,
            TargetKey = targetKey,
            Engine = engine,
            ModelName = modelName,
            EstimatedSizeBytes = estimatedSizeBytes,
            Path = path,
            Client = client,
            EnqueuedAtUtc = DateTimeOffset.UtcNow
        };

        bool immediate;
        lock (_gate)
        {
            if (_active is null && _queue.Count == 0)
            {
                ticket.StartedAtUtc = DateTimeOffset.UtcNow;
                _active = ticket;
                _lastActiveTargetKey = ticket.TargetKey;
                _lastActiveEngine = ticket.Engine;
                immediate = true;
            }
            else
            {
                _queue.Add(ticket);
                immediate = false;
            }
        }

        StateChanged?.Invoke();
        if (immediate) return ticket;

        using var reg = ct.Register(() => CancelQueuedTicket(ticket));
        return await ticket.GrantTcs.Task;
    }

    public void Release(QueueTicket ticket)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active, ticket))
            {
                return;
            }

            _active = null;
            DispatchNextLocked();
        }
        StateChanged?.Invoke();
    }

    public void UpdateLastLoadedHint(string? targetKey, string? engine)
    {
        lock (_gate)
        {
            _lastActiveTargetKey = targetKey;
            _lastActiveEngine = engine;
        }
    }

    public CoordinatorSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new CoordinatorSnapshot(
                Active: _active,
                Queue: [.. _queue],
                LastActiveTargetKey: _lastActiveTargetKey,
                LastActiveEngine: _lastActiveEngine);
        }
    }

    public async Task<IReadOnlyList<LoadedModelInfo>> GetAllLoadedModelsAsync(
        IReadOnlyList<BackendInfo> backends,
        CancellationToken ct = default)
    {
        var onlineBackends = backends.Where(b => b.IsOnline).ToList();
        if (onlineBackends.Count == 0) return [];

        var tasks = onlineBackends.Select(b => _adapter.ProbeLoadedModelsAsync(b, TimeSpan.FromMilliseconds(900), ct)).ToList();
        var results = await Task.WhenAll(tasks);
        return results.SelectMany(x => x).ToList();
    }

    public async Task<MemoryPreparationResult> EnsureTargetMemoryReadyAsync(
        IReadOnlyList<BackendInfo> backends,
        string targetKey,
        string targetEngine,
        string targetModelName,
        long? incomingModelBytes,
        long reqId,
        CancellationToken ct = default)
    {
        var settings = _settingsStore.Current;
        var loaded = await GetAllLoadedModelsAsync(backends, ct);

        // 1. Safe Parking Guard check
        if (settings.SafeParkingEnabled)
        {
            var snap = _memory.GetSnapshot(forceFresh: true);
            var decision = _memory.EvaluateSafeParking(snap, loaded, incomingModelBytes, settings, targetKey);
            if (!decision.Allowed)
            {
                _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "model", "safe_park_blocked", $"[#{reqId}] {decision.Reason}", engine: targetEngine, model: targetModelName));

                return new MemoryPreparationResult(false, 503, decision.Reason, []);
            }
        }

        // 2. Evict or Park any other model currently resident in VRAM
        var start = DateTimeOffset.UtcNow;
        var deadline = start.AddSeconds(settings.UnloadTimeoutSec);
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // When each model was last asked to leave VRAM. Engines like Ollama accept an unload at once but
        // keep reporting the model for a few seconds; resending every poll would only add load.
        var lastCommandAt = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var resendAfter = TimeSpan.FromSeconds(5);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var currentLoaded = await GetAllLoadedModelsAsync(backends, ct);
            // The target itself parked in RAM counts too: Ollama keeps a model loaded with num_gpu=0 on the CPU for
            // every later request (a request without num_gpu is no reason to reload). Unloading it first makes the
            // next load go back to the GPU, after the other models have left VRAM by the eviction policy.
            var conflicts = currentLoaded
                .Where(m => m.Residency == ModelResidency.Vram
                    ? !string.Equals(m.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase)
                    : m.Residency == ModelResidency.RamParked && string.Equals(m.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (conflicts.Count == 0)
            {
                if (handled.Count > 0 && settings.UnloadSettleSec > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(settings.UnloadSettleSec), ct);
                }
                UpdateLastLoadedHint(targetKey, targetEngine);
                return new MemoryPreparationResult(true, 200, null, []);
            }

            foreach (var conflict in conflicts)
            {
                if (lastCommandAt.TryGetValue(conflict.TargetKey, out var sentAt) && DateTimeOffset.UtcNow - sentAt < resendAfter)
                {
                    continue;
                }
                lastCommandAt[conflict.TargetKey] = DateTimeOffset.UtcNow;
                var firstAttempt = handled.Add(conflict.TargetKey);
                var snap = _memory.GetSnapshot(forceFresh: true);
                if (conflict.Residency == ModelResidency.RamParked)
                {
                    var ok = await _adapter.UnloadModelAsync(conflict, TimeSpan.FromSeconds(Math.Min(45, settings.UnloadTimeoutSec)), ct);
                    if (firstAttempt)
                    {
                        _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "model", ok ? "model_unparked" : "model_unload_failed",
                            ok
                                ? $"[#{reqId}] Dropped the RAM copy of '{conflict.ModelName}' so it loads into VRAM again."
                                : $"[#{reqId}] Failed to drop the RAM copy of '{conflict.ModelName}'.",
                            engine: conflict.Backend.Engine, model: conflict.ModelName, residency: ok ? "Unloaded" : "RAM"));
                    }
                }
                else if (settings.EvictionPolicy == MemoryEvictionPolicy.ParkToRam)
                {
                    var outcome = await _adapter.ParkModelToRamAsync(
                        conflict,
                        settings.OllamaParkKeepAlive,
                        TimeSpan.FromSeconds(Math.Min(45, settings.UnloadTimeoutSec)),
                        ct);

                    if (firstAttempt)
                    {
                        var evt = outcome switch
                        {
                            ParkOutcome.ParkedInRam => "model_parked_ram",
                            ParkOutcome.FellBackToUnload => "park_fallback_unload",
                            _ => "model_unload_failed"
                        };

                        var residency = outcome == ParkOutcome.ParkedInRam ? "RAM" : "Unloaded";
                        var detail = outcome == ParkOutcome.FellBackToUnload
                            ? $"[#{reqId}] '{conflict.Backend.Engine}' does not support RAM parking; fell back to full unload for '{conflict.ModelName}' before loading '{targetModelName}'."
                            : outcome == ParkOutcome.ParkedInRam
                                ? $"[#{reqId}] Parked '{conflict.ModelName}' to System RAM (num_gpu=0) before loading '{targetModelName}'."
                                : $"[#{reqId}] Failed to park/unload '{conflict.ModelName}'.";

                        _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "model", evt, detail, engine: conflict.Backend.Engine, model: conflict.ModelName, residency: residency));
                    }
                }
                else
                {
                    var ok = await _adapter.UnloadModelAsync(
                        conflict,
                        TimeSpan.FromSeconds(Math.Min(45, settings.UnloadTimeoutSec)),
                        ct);

                    if (firstAttempt)
                    {
                        _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "model", ok ? "model_unloaded" : "model_unload_failed",
                            ok
                                ? $"[#{reqId}] Unloaded '{conflict.ModelName}' from VRAM before loading '{targetModelName}'."
                                : $"[#{reqId}] Failed to unload '{conflict.ModelName}' from VRAM.",
                            engine: conflict.Backend.Engine, model: conflict.ModelName, residency: ok ? "Unloaded" : "VRAM"));
                    }
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                var names = string.Join(", ", conflicts.Select(c => $"{c.TargetKey} ({c.ModelName})"));
                return new MemoryPreparationResult(false, 503, $"Could not unload active model(s): {names}", conflicts);
            }

            await Task.Delay(350, ct);
        }
    }

    public static int SelectNextTicketIndex(
        IReadOnlyList<QueueTicket> queue,
        string? currentLoadedTargetKey,
        string? currentLoadedEngine,
        QueuePolicy policy,
        int maxSkipCount)
    {
        if (queue.Count == 0) return -1;
        if (queue.Count == 1 || policy == QueuePolicy.StrictFifo) return 0;

        // Starvation protection: if head ticket has already been skipped maxSkipCount times, serve it immediately.
        if (queue[0].SkipCount >= maxSkipCount)
        {
            return 0;
        }

        switch (policy)
        {
            case QueuePolicy.LoadedModelPriority:
                if (!string.IsNullOrEmpty(currentLoadedTargetKey))
                {
                    for (var i = 1; i < queue.Count; i++)
                    {
                        if (string.Equals(queue[i].TargetKey, currentLoadedTargetKey, StringComparison.OrdinalIgnoreCase))
                        {
                            return i;
                        }
                    }
                }
                return 0;

            case QueuePolicy.EngineAffinity:
                if (!string.IsNullOrEmpty(currentLoadedEngine))
                {
                    for (var i = 1; i < queue.Count; i++)
                    {
                        if (string.Equals(queue[i].Engine, currentLoadedEngine, StringComparison.OrdinalIgnoreCase))
                        {
                            return i;
                        }
                    }
                }
                return 0;

            case QueuePolicy.SmallestModelFirst:
                var bestIdx = 0;
                var bestSize = queue[0].EstimatedSizeBytes ?? long.MaxValue;
                for (var i = 1; i < queue.Count; i++)
                {
                    var sz = queue[i].EstimatedSizeBytes ?? long.MaxValue;
                    if (sz < bestSize)
                    {
                        bestSize = sz;
                        bestIdx = i;
                    }
                }
                return bestIdx;

            default:
                return 0;
        }
    }

    private void DispatchNextLocked()
    {
        while (_queue.Count > 0)
        {
            var settings = _settingsStore.Current;
            var idx = SelectNextTicketIndex(_queue, _lastActiveTargetKey, _lastActiveEngine, settings.QueuePolicy, settings.MaxSkipCount);
            if (idx < 0) return;

            var chosen = _queue[idx];
            if (idx > 0)
            {
                chosen.WasPrioritized = true;
                for (var i = 0; i < idx; i++)
                {
                    _queue[i].SkipCount++;
                }
            }

            _queue.RemoveAt(idx);
            if (chosen.GrantTcs.Task.IsCanceled)
            {
                continue;
            }

            chosen.StartedAtUtc = DateTimeOffset.UtcNow;
            _active = chosen;
            _lastActiveTargetKey = chosen.TargetKey;
            _lastActiveEngine = chosen.Engine;
            chosen.GrantTcs.TrySetResult(chosen);
            return;
        }
    }

    private void CancelQueuedTicket(QueueTicket ticket)
    {
        var changed = false;
        lock (_gate)
        {
            if (_queue.Remove(ticket))
            {
                changed = true;
            }
        }
        ticket.GrantTcs.TrySetCanceled();
        if (changed) StateChanged?.Invoke();
    }
}
