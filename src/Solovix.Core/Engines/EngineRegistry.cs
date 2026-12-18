using Solovix.Core.Models;

namespace Solovix.Core.Engines;

public sealed record UnifiedModelItem(
    string DisplayId,
    string RawId,
    string Engine,
    string Host,
    int Port,
    bool IsOnline,
    bool AutoStartEnabled,
    long? SizeBytes);

public sealed class EngineRegistry
{
    private readonly object _gate = new();
    private readonly SettingsStore _settingsStore;
    private readonly IPortDiscovery _discovery;
    private readonly IEngineAdapter _adapter;

    private List<BackendInfo> _backends = [];
    private DateTimeOffset _lastScanUtc = DateTimeOffset.MinValue;

    public event Action<IReadOnlyList<BackendInfo>>? BackendsUpdated;

    public EngineRegistry(
        SettingsStore settingsStore,
        IPortDiscovery? discovery = null,
        IEngineAdapter? adapter = null)
    {
        _settingsStore = settingsStore;
        _discovery = discovery ?? new PortDiscovery();
        _adapter = adapter ?? new EngineAdapter();
    }

    private Task<IReadOnlyList<BackendInfo>>? _currentScan;
    private bool _currentScanStarted;
    private long _scanGeneration;

    /// <summary>
    /// Scans ports and manual engines. The result always reflects settings and ports as they are
    /// at the time of the call: a caller joins a scan that has not started reading yet, otherwise
    /// one more scan is queued behind the running one. So at most one scan runs and one waits,
    /// however many callers there are. A caller that gives up only stops waiting.
    /// </summary>
    public Task<IReadOnlyList<BackendInfo>> RescanAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_currentScan is { IsCompleted: false } && !_currentScanStarted)
            {
                return _currentScan.WaitAsync(ct);
            }

            var previous = _currentScan;
            var generation = ++_scanGeneration;
            _currentScanStarted = false;
            _currentScan = Task.Run(async () =>
            {
                if (previous is not null)
                {
                    try { await previous; } catch { /* the previous scan's failure is its callers' */ }
                }
                lock (_gate)
                {
                    if (_scanGeneration == generation) _currentScanStarted = true;
                }
                return await ScanCoreAsync(CancellationToken.None);
            }, CancellationToken.None);
            return _currentScan.WaitAsync(ct);
        }
    }

    /// <summary>Starts a scan unless one is already running or queued.</summary>
    public void RefreshInBackground()
    {
        lock (_gate)
        {
            if (_currentScan is { IsCompleted: false }) return;
        }
        _ = RescanAsync(CancellationToken.None).ContinueWith(
            t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task<IReadOnlyList<BackendInfo>> ScanCoreAsync(CancellationToken ct)
    {
        var settings = _settingsStore.Current;
        // Solovix's own ports, pinned ones included: they answer like the engine behind them
        // and would otherwise show up as duplicate engines.
        var ignored = new HashSet<int>(settings.IgnorePorts) { settings.Port };
        ignored.UnionWith(settings.PinnedListeners.Where(p => p.Enabled).Select(p => p.Port));

        var discovered = await _discovery.DiscoverAsync(
            host: "127.0.0.1",
            explicitPorts: null,
            ignorePorts: ignored,
            probeTimeout: TimeSpan.FromMilliseconds(350),
            ct: ct);

        var merged = new Dictionary<string, BackendInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in discovered)
        {
            merged[$"{b.Host}:{b.Port}"] = b;
        }

        // Probe pinned targets explicitly too (covers hidden/high ports above the default scan ceiling).
        foreach (var pin in settings.PinnedListeners.Where(p => p.Enabled))
        {
            if (ignored.Contains(pin.TargetPort)) continue;
            var targetHost = string.IsNullOrWhiteSpace(pin.TargetHost) ? "127.0.0.1" : pin.TargetHost.Trim();
            var targetKey = $"{targetHost}:{pin.TargetPort}";
            if (merged.ContainsKey(targetKey)) continue;
            var probedPin = await _discovery.FingerprintPortAsync(targetHost, pin.TargetPort, TimeSpan.FromMilliseconds(450), ct);
            if (probedPin is not null) merged[targetKey] = probedPin;
        }

        // Merge manual engines: manual overrides discovered metadata on same host:port,
        // and offline auto-startable manual engines remain visible.
        foreach (var manual in settings.ManualEngines.Where(m => m.Enabled))
        {
            var host = string.IsNullOrWhiteSpace(manual.Host) ? "127.0.0.1" : manual.Host.Trim();
            var endpointKey = $"{host}:{manual.Port}";

            var probed = await _discovery.FingerprintPortAsync(host, manual.Port, TimeSpan.FromMilliseconds(450), ct);
            var isOnline = probed is not null;
            var engineType = string.IsNullOrWhiteSpace(manual.EngineType)
                ? (probed?.Engine ?? "openai")
                : manual.EngineType.Trim().ToLowerInvariant();

            var modelList = new List<ModelDescriptor>();
            if (probed is not null)
            {
                foreach (var pm in probed.Models)
                {
                    var estSize = manual.EstimatedModelSizeMb is > 0
                        ? manual.EstimatedModelSizeMb.Value * 1024L * 1024L
                        : pm.SizeBytes;
                    modelList.Add(pm with { SizeBytes = estSize });
                }
            }

            foreach (var manualModel in manual.ManualModels.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var trimmed = manualModel.Trim();
                if (!modelList.Any(x => string.Equals(x.Id, trimmed, StringComparison.OrdinalIgnoreCase)))
                {
                    var estSize = manual.EstimatedModelSizeMb is > 0
                        ? manual.EstimatedModelSizeMb.Value * 1024L * 1024L
                        : ModelTagging.EstimateModelSizeFromNameBytes(trimmed);
                    modelList.Add(new ModelDescriptor(trimmed, engineType, estSize));
                }
            }

            if (isOnline || manual.AutoStartEnabled || modelList.Count > 0)
            {
                merged[endpointKey] = new BackendInfo(
                    Engine: engineType,
                    Host: host,
                    Port: manual.Port,
                    IsManual: true,
                    ManualConfigId: manual.Id,
                    IsOnline: isOnline,
                    Models: modelList);
            }
        }

        var finalList = merged.Values
            .OrderBy(b => b.Engine, StringComparer.OrdinalIgnoreCase)
            .ThenBy(b => b.Port)
            .ToList();

        lock (_gate)
        {
            _backends = finalList;
            _lastScanUtc = DateTimeOffset.UtcNow;
        }

        BackendsUpdated?.Invoke(finalList);
        return finalList;
    }

    public async Task<IReadOnlyList<BackendInfo>> GetBackendsAsync(bool force = false, CancellationToken ct = default)
    {
        var refreshSec = _settingsStore.Current.AutoRefreshSec;
        lock (_gate)
        {
            var neverScanned = _lastScanUtc == DateTimeOffset.MinValue;
            var stale = (DateTimeOffset.UtcNow - _lastScanUtc).TotalSeconds >= refreshSec;
            if (!force && !neverScanned)
            {
                // Serve the cached list right away; a stale list is refreshed in the background
                // so no request waits for a full port scan.
                if (stale) RefreshInBackground();
                return [.. _backends];
            }
        }

        return await RescanAsync(ct);
    }

    public async Task<IReadOnlyList<UnifiedModelItem>> ListModelsAsync(bool force = false, CancellationToken ct = default)
    {
        var settings = _settingsStore.Current;
        var backends = await GetBackendsAsync(force, ct);
        var items = new List<UnifiedModelItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var b in backends)
        {
            var manualCfg = b.ManualConfigId is not null
                ? settings.ManualEngines.FirstOrDefault(m => m.Id == b.ManualConfigId)
                : null;

            foreach (var m in b.Models)
            {
                var displayId = ModelTagging.FormatModelId(m.Id, b.Engine, tagged: settings.TagModels);
                if (!seen.Add(displayId)) continue;

                items.Add(new UnifiedModelItem(
                    DisplayId: displayId,
                    RawId: m.Id,
                    Engine: b.Engine,
                    Host: b.Host,
                    Port: b.Port,
                    IsOnline: b.IsOnline,
                    AutoStartEnabled: manualCfg?.AutoStartEnabled == true,
                    SizeBytes: m.SizeBytes));
            }
        }

        return items;
    }

    public async Task<(BackendInfo Backend, string RawModelId, long? SizeBytes)?> ResolveAsync(
        string requestedModelId,
        CancellationToken ct = default)
    {
        var (rawId, engineHint) = ModelTagging.ParseModelId(requestedModelId);
        if (string.IsNullOrWhiteSpace(rawId)) return null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var backends = await GetBackendsAsync(force: attempt == 1, ct);

            if (!string.IsNullOrEmpty(engineHint))
            {
                foreach (var b in backends)
                {
                    if (!string.Equals(b.Engine, engineHint, StringComparison.OrdinalIgnoreCase)) continue;
                    var exact = b.Models.FirstOrDefault(m => string.Equals(m.Id.Trim(), rawId, StringComparison.Ordinal));
                    if (exact is not null) return (b, rawId, exact.SizeBytes);
                }

                // Only fall back to an engine that lists no models (e.g. an offline auto-start engine
                // with no model names configured). An engine that lists its models, like a Strata
                // server serving exactly one, would silently answer with a different model.
                var fallbackBackend = backends.FirstOrDefault(b =>
                    string.Equals(b.Engine, engineHint, StringComparison.OrdinalIgnoreCase) && b.Models.Count == 0);
                if (fallbackBackend is not null)
                {
                    return (fallbackBackend, rawId, ModelTagging.EstimateModelSizeFromNameBytes(rawId));
                }
            }

            foreach (var b in backends)
            {
                var exact = b.Models.FirstOrDefault(m => string.Equals(m.Id.Trim(), rawId, StringComparison.Ordinal));
                if (exact is not null) return (b, rawId, exact.SizeBytes);
            }

            foreach (var b in backends)
            {
                var ci = b.Models.FirstOrDefault(m => string.Equals(m.Id.Trim(), rawId, StringComparison.OrdinalIgnoreCase));
                if (ci is not null) return (b, ci.Id.Trim(), ci.SizeBytes);
            }
        }

        return null;
    }

    public async Task<BackendInfo?> RefreshBackendModelsAsync(BackendInfo backend, CancellationToken ct = default)
    {
        var models = await _adapter.FetchModelsAsync(backend, TimeSpan.FromSeconds(2), ct);
        if (models.Count == 0) return backend with { IsOnline = true };
        var updated = backend with { IsOnline = true, Models = models };
        lock (_gate)
        {
            var idx = _backends.FindIndex(b => b.Host == backend.Host && b.Port == backend.Port);
            if (idx >= 0)
            {
                // Copy-on-write: earlier callers may still be reading the old list.
                var copy = new List<BackendInfo>(_backends) { [idx] = updated };
                _backends = copy;
            }
        }
        return updated;
    }
}
