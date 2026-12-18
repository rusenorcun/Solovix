using Solovix.Core.Config;
using Solovix.Core.Engines;
using Solovix.Core.Models;

namespace Solovix.Core.Takeover;

public sealed record ResolvedTakeoverTargets(
    IReadOnlyList<string> TargetIds,
    IReadOnlyList<string> AmbiguousCandidates,
    IReadOnlyList<string> AllKnownIds);

/// <summary>
/// Single entry point for engine takeover/release shared by DaemonHost, ControlServer, CLI, TUI, GUI and Uninstaller.
/// </summary>
public sealed class TakeoverCoordinator
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TakeoverContext _ctx;
    private readonly Func<CancellationToken, Task<IReadOnlyList<BackendInfo>>>? _getDiscoveredBackends;

    public TakeoverCoordinator(
        TakeoverContext context,
        Func<CancellationToken, Task<IReadOnlyList<BackendInfo>>>? getDiscoveredBackends = null)
    {
        _ctx = context;
        _getDiscoveredBackends = getDiscoveredBackends;
    }

    public TakeoverContext Context => _ctx;

    /// <summary>Builds an offline coordinator (used when the daemon is not running, e.g. `solovix release --all` after a crash or uninstall).</summary>
    public static TakeoverCoordinator CreateOffline(
        ConfigPaths paths,
        ITakeoverSystem? system = null,
        string? strataRoot = null,
        IPortDiscovery? discovery = null)
    {
        var usesReal = string.Equals(paths.DataDirectory, ConfigPaths.DefaultDataDirectory, StringComparison.OrdinalIgnoreCase);
        var resolvedStrata = strataRoot ?? (usesReal ? StrataPresetLocator.DefaultStrataRoot : null);
        var sys = system ?? (usesReal
            ? new WindowsTakeoverSystem(strataRoot: resolvedStrata)
            : new IsolatedTakeoverSystem(paths.DataDirectory, resolvedStrata));
        var store = new SettingsStore(paths);
        var stateStore = new TakeoverStateStore(paths.TakeoverFile);
        var disc = discovery ?? new PortDiscovery();
        return new TakeoverCoordinator(new TakeoverContext
        {
            Settings = store,
            StateStore = stateStore,
            System = sys,
            Discovery = disc,
            IsDaemonRunning = false
        });
    }

    public async Task<TakeoverOverviewDto> GetOverviewAsync(CancellationToken ct = default)
    {
        var state = _ctx.StateStore.Load();
        var list = await CollectStatusesAsync(state, ct);
        return new TakeoverOverviewDto(state.UncleanSessionDetected, list);
    }

    public void DismissRecoveryNotice()
    {
        _ctx.StateStore.Mutate(s => s.UncleanSessionDetected = false);
    }

    private async Task<List<TakeoverEngineStatus>> CollectStatusesAsync(TakeoverState state, CancellationToken ct)
    {
        var list = new List<TakeoverEngineStatus>
        {
            await OllamaTakeover.StatusAsync(_ctx, state, ct),
            await StrataTakeover.StatusAsync(_ctx, state, ct),
            await LmStudioTakeover.StatusAsync(_ctx, state, ct)
        };

        var settings = _ctx.Settings.Current;
        var manualCoveredGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ollama", "strata", "lmstudio" };
        foreach (var m in settings.ManualEngines.Where(ManualEngineTakeover.Handles))
        {
            var st = await ManualEngineTakeover.StatusAsync(_ctx, state, m, ct);
            list.Add(st);
            manualCoveredGroups.Add(st.Group);
        }

        // Also include orphaned manual entries in takeover.json (e.g. if user deleted engine config before releasing)
        foreach (var (k, entry) in state.Entries)
        {
            if (!k.StartsWith("manual:", StringComparison.OrdinalIgnoreCase)) continue;
            if (list.Any(x => string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(new TakeoverEngineStatus(
                entry.Id, entry.Group.Length > 0 ? entry.Group : "openai", entry.Id,
                entry.Active ? TakeoverStatusKind.ThroughSolovix : TakeoverStatusKind.NotInstalled,
                Enabled: entry.Enabled, ManagedBySolovix: entry.Active, ManualSetup: false,
                Ports: entry.Active ? [new TakeoverPortMap(entry.OriginalPort, entry.HiddenPort, entry.Id)] : []));
        }

        // Include discovered backends whose provider group has no manual engine entry (e.g. externally started llama.cpp/vLLM)
        if (_getDiscoveredBackends is not null)
        {
            var backends = await _getDiscoveredBackends(ct);
            foreach (var g in backends.GroupBy(b => ProviderGroups.Key(b.Engine)))
            {
                if (manualCoveredGroups.Contains(g.Key)) continue;
                var display = ProviderGroups.DisplayName(g.Key);
                list.Add(new TakeoverEngineStatus(
                    g.Key, g.Key, display, TakeoverStatusKind.Incompatible,
                    Enabled: false, ManagedBySolovix: false, ManualSetup: false,
                    Ports: g.Select(b => new TakeoverPortMap(b.Port, b.Port)).ToList(),
                    ReasonTr: "Solovix tarafından başlatılmıyor (başlatma komutu tanımlayın)",
                    ReasonEn: "Not started by Solovix (configure a start command in Engines)"));
            }
        }

        return list;
    }

    /// <summary>
    /// Resolves a user query (e.g. "oll", "strata", "lms", "llamacpp", or manual engine id "my-llama")
    /// to concrete engine target ids.
    /// </summary>
    public async Task<ResolvedTakeoverTargets> ResolveTargetsAsync(string? query, bool all, bool forRelease, CancellationToken ct = default)
    {
        var state = _ctx.StateStore.Load();
        var statuses = await CollectStatusesAsync(state, ct);
        var allIds = statuses.Select(s => s.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (all)
        {
            if (forRelease)
            {
                // Release every active record in takeover.json, plus any manual-setup/enabled status so --all reports cleanly
                var activeManualIds = state.Entries.Values
                    .Where(e => e.Active || e.Enabled)
                    .Select(e => e.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var targets = statuses
                    .Where(s => activeManualIds.Contains(s.Id) || s.State == TakeoverStatusKind.ThroughSolovix)
                    .Select(s => s.Id)
                    .ToList();
                return new ResolvedTakeoverTargets(targets, [], allIds);
            }
            else
            {
                var targets = statuses
                    .Where(s => s.State != TakeoverStatusKind.NotInstalled)
                    .Select(s => s.Id)
                    .ToList();
                return new ResolvedTakeoverTargets(targets, [], allIds);
            }
        }

        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0) return new ResolvedTakeoverTargets([], [], allIds);

        var norm = ProviderGroups.Key(q);

        // 1. Exact id match
        var exactId = statuses.FirstOrDefault(s => string.Equals(s.Id, q, StringComparison.OrdinalIgnoreCase) ||
                                                   string.Equals(s.Id, norm, StringComparison.OrdinalIgnoreCase));
        if (exactId is not null) return new ResolvedTakeoverTargets([exactId.Id], [], allIds);

        // 2. Exact provider group match (e.g. "llamacpp" -> all manual engines in group "llamacpp")
        var exactGroup = statuses.Where(s => string.Equals(s.Group, norm, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exactGroup.Count > 0) return new ResolvedTakeoverTargets(exactGroup.Select(s => s.Id).ToList(), [], allIds);

        // 3. Prefix match across distinct target keys / provider groups
        var prefixHits = statuses.Where(s =>
            s.Id.StartsWith(q, StringComparison.OrdinalIgnoreCase) ||
            s.Group.StartsWith(norm, StringComparison.OrdinalIgnoreCase) ||
            s.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase)).ToList();

        var distinctGroupsOrIds = prefixHits.Select(s => s.Group is "ollama" or "strata" or "lmstudio" ? s.Group : s.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinctGroupsOrIds.Count == 1) return new ResolvedTakeoverTargets([distinctGroupsOrIds[0]], [], allIds);
        if (distinctGroupsOrIds.Count > 1) return new ResolvedTakeoverTargets([], distinctGroupsOrIds, allIds);

        // 4. Substring match
        var subHits = statuses.Where(s =>
            s.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            s.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        var subDistinct = subHits.Select(s => s.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (subDistinct.Count == 1) return new ResolvedTakeoverTargets([subDistinct[0]], [], allIds);
        if (subDistinct.Count > 1) return new ResolvedTakeoverTargets([], subDistinct, allIds);

        return new ResolvedTakeoverTargets([], [], allIds);
    }

    public async Task<TakeoverPreviewResponse> PreviewAsync(IReadOnlyList<string> targetIds, bool release, bool all, CancellationToken ct = default)
    {
        var state = _ctx.StateStore.Load();
        var statuses = await CollectStatusesAsync(state, ct);
        var previews = new List<TakeoverPreview>();
        var skipped = new List<TakeoverStepOutcome>();

        foreach (var id in targetIds)
        {
            var st = statuses.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (st is null) continue;

            if (!release)
            {
                if (st.State == TakeoverStatusKind.PortInUse && st.Conflict is { } conflict)
                {
                    skipped.Add(new TakeoverStepOutcome(st.Id, st.Group, st.Name, Ok: false, Changed: false, Skipped: false, ChangesEnvironment: false,
                        conflict.FormatMessage(tr: true), conflict.FormatMessage(tr: false), "port_in_use", conflict));
                    continue;
                }
                if (st.State == TakeoverStatusKind.NotInstalled)
                {
                    skipped.Add(new TakeoverStepOutcome(st.Id, st.Group, st.Name, Ok: false, Changed: false, Skipped: true, ChangesEnvironment: false,
                        $"{st.Name} bu bilgisayarda bulunamadı.", $"{st.Name} was not found on this computer.", "not_installed"));
                    continue;
                }
                if (st.State == TakeoverStatusKind.Incompatible)
                {
                    skipped.Add(new TakeoverStepOutcome(st.Id, st.Group, st.Name, Ok: false, Changed: false, Skipped: true, ChangesEnvironment: false,
                        st.ReasonTr ?? "Uyumsuz", st.ReasonEn ?? "Incompatible", "incompatible", GuideTr: st.GuideTr, GuideEn: st.GuideEn));
                    continue;
                }
            }

            previews.Add(await PreviewSingleAsync(state, id, release, ct));
        }

        return new TakeoverPreviewResponse(previews, skipped);
    }

    private Task<TakeoverPreview> PreviewSingleAsync(TakeoverState state, string id, bool release, CancellationToken ct)
    {
        if (id.Equals(OllamaTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            return OllamaTakeover.PreviewAsync(_ctx, state, release, ct);
        if (id.Equals(StrataTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            return StrataTakeover.PreviewAsync(_ctx, state, release, ct);
        if (id.Equals(LmStudioTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            return LmStudioTakeover.PreviewAsync(_ctx, state, release, ct);

        var manual = _ctx.Settings.Current.ManualEngines.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        if (manual is not null)
            return ManualEngineTakeover.PreviewAsync(_ctx, state, manual, release, ct);

        return Task.FromResult(new TakeoverPreview(id, "openai", id, release ? "release" : "takeover",
            AlreadySatisfied: true, WillRestart: false, ChangesEnvironment: false,
            ChangesTr: ["Değişecek bir şey yok."], ChangesEn: ["Nothing to change."]));
    }

    public async Task<TakeoverApplyResponse> ApplyAsync(IReadOnlyList<string> targetIds, bool release, CancellationToken ct = default)
    {
        var expanded = new List<string>();
        var known = (await CollectStatusesAsync(_ctx.StateStore.Load(), ct)).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in targetIds)
        {
            if (known.Contains(item))
            {
                expanded.Add(item);
                continue;
            }
            var resolved = await ResolveTargetsAsync(item, all: false, forRelease: release, ct);
            if (resolved.TargetIds.Count > 0) expanded.AddRange(resolved.TargetIds);
            else expanded.Add(item);
        }

        await _gate.WaitAsync(ct);
        try
        {
            var results = new List<TakeoverStepOutcome>();
            foreach (var id in expanded.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var r = release
                    ? await ReleaseSingleUnlockedAsync(id, forShutdown: false, settingsOnly: false, timeout: null, ct)
                    : await TakeoverSingleUnlockedAsync(id, ct);
                results.Add(r);
            }

            if (release && _ctx.StateStore.Load().Entries.Values.All(e => !e.Active))
            {
                _ctx.StateStore.Mutate(s => s.UncleanSessionDetected = false);
            }

            var overview = await GetOverviewAsync(ct);
            var ok = results.All(r => r.Ok || r.Skipped);
            return new TakeoverApplyResponse(ok, results, overview);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task<TakeoverStepOutcome> TakeoverSingleUnlockedAsync(string id, CancellationToken ct)
    {
        if (id.Equals(OllamaTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            return OllamaTakeover.TakeoverAsync(_ctx, ct);
        if (id.Equals(StrataTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            return StrataTakeover.TakeoverAsync(_ctx, ct);
        if (id.Equals(LmStudioTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            return LmStudioTakeover.TakeoverAsync(_ctx, ct);

        var manual = _ctx.Settings.Current.ManualEngines.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        if (manual is not null)
            return ManualEngineTakeover.TakeoverAsync(_ctx, manual, ct);

        return Task.FromResult(new TakeoverStepOutcome(id, "openai", id, Ok: false, Changed: false, Skipped: true, ChangesEnvironment: false,
            MessageTr: $"Motor bulunamadı: {id}", MessageEn: $"Engine not found: {id}", ErrorCode: "not_found"));
    }

    private Task<TakeoverStepOutcome> ReleaseSingleUnlockedAsync(string id, bool forShutdown, bool settingsOnly, TimeSpan? timeout, CancellationToken ct)
    {
        if (id.Equals(OllamaTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            return OllamaTakeover.ReleaseAsync(_ctx, forShutdown, settingsOnly, timeout, ct);
        if (id.Equals(StrataTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            return StrataTakeover.ReleaseAsync(_ctx, forShutdown, settingsOnly, timeout, ct);
        if (id.Equals(LmStudioTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            return LmStudioTakeover.ReleaseAsync(_ctx, forShutdown, settingsOnly, timeout, ct);

        return ManualEngineTakeover.ReleaseAsync(_ctx, id, forShutdown, settingsOnly, timeout, ct);
    }

    /// <summary>
    /// Daemon startup lifecycle:
    /// 1) Recovers active entries left over from a crashed daemon without overwriting their original settings.
    /// 2) Re-acquires all engines whose switch is enabled. A PortInUse or failure on one engine never blocks others.
    /// </summary>
    public async Task OnDaemonStartedAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = _ctx.StateStore.Load();
            if (state.Entries.Count == 0) return;

            var hadActiveFromCrash = state.Entries.Values.Any(e => e.Active) && state.ActiveDaemonPid != Environment.ProcessId;
            if (hadActiveFromCrash)
            {
                _ctx.StateStore.Mutate(s =>
                {
                    s.UncleanSessionDetected = true;
                    s.ActiveDaemonPid = Environment.ProcessId;
                });
                _ctx.LogLifecycle?.Invoke("takeover_recovered", "Recovered active engine takeover state from an earlier daemon session.", null);
                await ResumeActiveEntriesUnlockedAsync(state, ct);
            }
            else
            {
                _ctx.StateStore.Mutate(s => s.ActiveDaemonPid = Environment.ProcessId);
            }

            state = _ctx.StateStore.Load();
            var toAcquire = state.Entries.Values
                .Where(e => e.Enabled && !e.Active)
                .Select(e => e.Id)
                .ToList();

            foreach (var id in toAcquire)
            {
                try
                {
                    await TakeoverSingleUnlockedAsync(id, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _ctx.LogLifecycle?.Invoke("takeover_failed", $"Startup takeover for '{id}' failed: {ex.Message}", id);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ResumeActiveEntriesUnlockedAsync(TakeoverState state, CancellationToken ct)
    {
        var pinPortsToVerify = new List<int>();
        foreach (var entry in state.Entries.Values.Where(e => e.Active))
        {
            if (entry.Id.Equals(OllamaTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            {
                if (entry.WasRunning)
                {
                    var fp = await _ctx.Discovery.FingerprintPortAsync("127.0.0.1", entry.HiddenPort, TimeSpan.FromMilliseconds(500), ct);
                    if (fp?.Engine != OllamaTakeover.EngineId)
                    {
                        await _ctx.System.StartOllamaAsync(entry.HiddenPort, entry.WrittenEnv, entry.UsedTrayApp, ct);
                        await OllamaTakeover.WaitForEngineAsync(_ctx, "127.0.0.1", entry.HiddenPort, OllamaTakeover.EngineId, ct);
                    }
                }
                EnsurePinInSettings("Ollama", entry.OriginalPort, "127.0.0.1", entry.HiddenPort);
                pinPortsToVerify.AddRange(entry.AddedPinPorts);
            }
            else if (entry.Id.Equals(StrataTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var pb in entry.StrataPresets)
                {
                    EnsurePinInSettings($"Strata · {pb.Preset}", pb.OriginalPort, "127.0.0.1", pb.HiddenPort);
                    if (pb.WasRunning && !string.IsNullOrWhiteSpace(_ctx.System.StrataRoot))
                    {
                        var fp = await _ctx.Discovery.FingerprintPortAsync("127.0.0.1", pb.HiddenPort, TimeSpan.FromMilliseconds(500), ct);
                        if (fp?.Engine != StrataTakeover.EngineId)
                        {
                            var preset = new StrataLaunchPreset(pb.Preset, pb.HiddenPort, pb.Preset, pb.FilePath, DateTime.UtcNow);
                            await _ctx.System.StartStrataPresetAsync(_ctx.System.StrataRoot, preset, ct);
                        }
                    }
                }
                pinPortsToVerify.AddRange(entry.AddedPinPorts);
            }
            else if (entry.Id.Equals(LmStudioTakeover.EngineId, StringComparison.OrdinalIgnoreCase))
            {
                if (entry.WasRunning)
                {
                    var fp = await _ctx.Discovery.FingerprintPortAsync("127.0.0.1", entry.HiddenPort, TimeSpan.FromMilliseconds(500), ct);
                    if (fp?.Engine != LmStudioTakeover.EngineId)
                        await _ctx.System.StartLmStudioServerAsync(entry.HiddenPort, ct);
                }
                EnsurePinInSettings(LmStudioTakeover.DisplayName, entry.OriginalPort, "127.0.0.1", entry.HiddenPort);
                pinPortsToVerify.AddRange(entry.AddedPinPorts);
            }
            else
            {
                var manual = _ctx.Settings.Current.ManualEngines.FirstOrDefault(m => string.Equals(m.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
                EnsurePinInSettings(manual?.Name ?? entry.Id, entry.OriginalPort, manual?.Host ?? "127.0.0.1", entry.HiddenPort);
                pinPortsToVerify.AddRange(entry.AddedPinPorts);
            }
        }

        if (pinPortsToVerify.Count > 0 && _ctx.ApplyGatewayPinsAsync is not null)
        {
            await _ctx.ApplyGatewayPinsAsync([], ct);
        }
        if (_ctx.RescanAsync is not null) await _ctx.RescanAsync(ct);
    }

    private void EnsurePinInSettings(string name, int pubPort, string targetHost, int hiddenPort)
    {
        var cur = _ctx.Settings.Current;
        if (cur.PinnedListeners.Any(p => p.Port == pubPort && p.TargetPort == hiddenPort && p.Enabled)) return;
        _ctx.Settings.Patch(s => TakeoverHelpers.SetPin(s, name, pubPort, targetHost, hiddenPort));
    }

    /// <summary>
    /// Daemon shutdown lifecycle: releases all active takeovers while keeping Enabled = true for the next startup.
    /// On Windows session ending, restores only settings/files without restarting engines.
    /// On normal shutdown, enforces a per-engine timeout (default 10 s).
    /// </summary>
    public async Task OnDaemonStoppingAsync(bool windowsSessionEnding, TimeSpan? perEngineTimeout = null)
    {
        await _gate.WaitAsync();
        try
        {
            var state = _ctx.StateStore.Load();
            var activeIds = state.Entries.Values.Where(e => e.Active).Select(e => e.Id).ToList();
            if (activeIds.Count == 0)
            {
                _ctx.StateStore.Mutate(s => s.ActiveDaemonPid = null);
                return;
            }

            var timeout = perEngineTimeout ?? TimeSpan.FromSeconds(10);
            foreach (var id in activeIds)
            {
                try
                {
                    await ReleaseSingleUnlockedAsync(id, forShutdown: true, settingsOnly: windowsSessionEnding, timeout: timeout, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _ctx.LogLifecycle?.Invoke("takeover_release_error", $"Error releasing '{id}' during shutdown: {ex.Message}", id);
                }
            }

            _ctx.StateStore.Mutate(s =>
            {
                s.ActiveDaemonPid = null;
                s.UncleanSessionDetected = false;
            });
        }
        finally
        {
            _gate.Release();
        }
    }
}
