using Solovix.Core.Engines;
using Solovix.Core.Models;

namespace Solovix.Core.Takeover;

/// <summary>
/// Detect / Status / Preview / Takeover / Release for manual engines Solovix starts itself
/// (llama.cpp, vLLM, custom OpenAI servers with --port / -p in their start arguments).
/// </summary>
public static class ManualEngineTakeover
{
    public static bool Handles(ManualEngineConfig m)
    {
        var g = ProviderGroups.Key(m.EngineType);
        return g is not ("ollama" or "strata" or "lmstudio") &&
               !m.Id.StartsWith(StrataPresetSync.IdPrefix, StringComparison.OrdinalIgnoreCase);
    }

    public static string EntryKey(string manualId) => "manual:" + manualId.ToLowerInvariant();

    public static async Task<TakeoverEngineStatus> StatusAsync(
        TakeoverContext ctx,
        TakeoverState state,
        ManualEngineConfig m,
        CancellationToken ct = default)
    {
        var group = ProviderGroups.Key(m.EngineType);
        var name = string.IsNullOrWhiteSpace(m.Name) ? $"{ProviderGroups.DisplayName(group)} ({m.Id})" : m.Name;
        var key = EntryKey(m.Id);
        var settings = ctx.Settings.Current;
        state.Entries.TryGetValue(key, out var entry);

        if (entry is { Active: true })
        {
            return new TakeoverEngineStatus(
                m.Id, group, name, TakeoverStatusKind.ThroughSolovix,
                Enabled: entry.Enabled, ManagedBySolovix: true, ManualSetup: false,
                Ports: [new TakeoverPortMap(entry.OriginalPort, entry.HiddenPort, m.Id)]);
        }

        // Manual setup ("Elle yapılmış düzen"): an enabled pin already points at m.Port from another port
        var existingPin = TakeoverHelpers.FindPinToTarget(settings, m.Port);
        if (existingPin is not null && existingPin.Port != m.Port)
        {
            return new TakeoverEngineStatus(
                m.Id, group, name, TakeoverStatusKind.ThroughSolovix,
                Enabled: true, ManagedBySolovix: false, ManualSetup: true,
                Ports: [new TakeoverPortMap(existingPin.Port, m.Port, m.Id)]);
        }

        if (!TakeoverHelpers.IsLoopbackHost(m.Host))
        {
            return new TakeoverEngineStatus(
                m.Id, group, name, TakeoverStatusKind.Incompatible,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                ReasonTr: $"Uzak adreste çalışıyor ({m.Host})",
                ReasonEn: $"Runs on a remote host ({m.Host})");
        }

        if (m.StartMode == EngineStartMode.WindowsService)
        {
            return new TakeoverEngineStatus(
                m.Id, group, name, TakeoverStatusKind.Incompatible,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                ReasonTr: "Windows hizmeti olarak tanımlı",
                ReasonEn: "Configured as a Windows service");
        }

        if (!m.AutoStartEnabled || string.IsNullOrWhiteSpace(m.StartCommand))
        {
            return new TakeoverEngineStatus(
                m.Id, group, name, TakeoverStatusKind.Incompatible,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                ReasonTr: "Solovix tarafından başlatılmıyor (başlatma komutu kapalı)",
                ReasonEn: "Not started by Solovix (auto-start command is off)");
        }

        if (!TakeoverHelpers.HasPortArgument(m.StartArguments, m.Port))
        {
            return new TakeoverEngineStatus(
                m.Id, group, name, TakeoverStatusKind.Incompatible,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                ReasonTr: $"Başlatma argümanlarında `--port {m.Port}` bulunamadı",
                ReasonEn: $"Start arguments have no `--port {m.Port}` flag");
        }

        var owner = ctx.System.FindPortOwner(m.Port);
        if (owner is not null && !TakeoverHelpers.IsOwnPin(ctx, settings, m.Port, owner))
        {
            if (ctx.System.IsDockerProcess(owner))
            {
                return new TakeoverEngineStatus(
                    m.Id, group, name, TakeoverStatusKind.Incompatible,
                    Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                    ReasonTr: "Docker kapsayıcısında çalışıyor",
                    ReasonEn: "Runs inside a Docker container");
            }

            var isManaged = ctx.ServiceManager?.IsManagedRunning(m.Host, m.Port) == true;
            if (!isManaged)
            {
                var fp = await ctx.Discovery.FingerprintPortAsync(m.Host, m.Port, TimeSpan.FromMilliseconds(450), ct);
                var cmdName = Path.GetFileNameWithoutExtension(m.StartCommand.Trim().Trim('"'));
                var isSameExe = !string.IsNullOrWhiteSpace(cmdName) && owner.ProcessName.Equals(cmdName, StringComparison.OrdinalIgnoreCase) && fp is not null;
                if (!isSameExe)
                {
                    var conflict = TakeoverHelpers.BuildConflict(owner, ctx.System);
                    return new TakeoverEngineStatus(
                        m.Id, group, name, TakeoverStatusKind.PortInUse,
                        Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                        ReasonTr: conflict.FormatMessage(tr: true),
                        ReasonEn: conflict.FormatMessage(tr: false),
                        Conflict: conflict);
                }
            }
        }

        return new TakeoverEngineStatus(
            m.Id, group, name, TakeoverStatusKind.Direct,
            Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false,
            Ports: [new TakeoverPortMap(m.Port, m.Port, m.Id)]);
    }

    public static async Task<TakeoverPreview> PreviewAsync(
        TakeoverContext ctx,
        TakeoverState state,
        ManualEngineConfig m,
        bool release,
        CancellationToken ct = default)
    {
        var st = await StatusAsync(ctx, state, m, ct);
        var group = ProviderGroups.Key(m.EngineType);
        var name = st.Name;
        var key = EntryKey(m.Id);
        state.Entries.TryGetValue(key, out var entry);

        if (release)
        {
            if (entry is not { Active: true })
            {
                return new TakeoverPreview(m.Id, group, name, "release", AlreadySatisfied: true,
                    WillRestart: false, ChangesEnvironment: false,
                    ChangesTr: [st.ManualSetup ? "Elle yapılmış ayar korunacak (değişiklik yok)." : "Değişecek bir şey yok."],
                    ChangesEn: [st.ManualSetup ? "Manual setup will be kept untouched (no change)." : "Nothing to change."]);
            }

            return new TakeoverPreview(m.Id, group, name, "release", AlreadySatisfied: false,
                WillRestart: entry.WasRunning, ChangesEnvironment: false,
                ChangesTr:
                [
                    $"Komut portu: --port {entry.HiddenPort} → --port {entry.OriginalPort}",
                    $"Sabit port kaldırılır: {entry.OriginalPort} → {m.Host}:{entry.HiddenPort}",
                    entry.WasRunning ? $"{name} eski portunda yeniden başlatılacak, çalışan istekler kesilecek." : $"{name} ayarları eski portuna dönecek."
                ],
                ChangesEn:
                [
                    $"Command port: --port {entry.HiddenPort} → --port {entry.OriginalPort}",
                    $"Pinned port removed: {entry.OriginalPort} → {m.Host}:{entry.HiddenPort}",
                    entry.WasRunning ? $"{name} will restart on its previous port; running requests will be interrupted." : $"{name} settings will return to the previous port."
                ]);
        }

        if (st.State == TakeoverStatusKind.ThroughSolovix)
        {
            return new TakeoverPreview(m.Id, group, name, "takeover", AlreadySatisfied: true,
                WillRestart: false, ChangesEnvironment: false,
                ChangesTr: ["Zaten Solovix üzerinden geçiyor."],
                ChangesEn: ["Already routed through Solovix."]);
        }

        var hidden = TakeoverHelpers.ChooseHiddenPort(m.Port, ctx.System.HiddenPortOffset, ctx.Settings.Current, ctx.System);
        var running = ctx.ServiceManager?.IsManagedRunning(m.Host, m.Port) == true;
        return new TakeoverPreview(m.Id, group, name, "takeover", AlreadySatisfied: false,
            WillRestart: running, ChangesEnvironment: false,
            ChangesTr:
            [
                $"Komut portu: --port {m.Port} → --port {hidden}",
                $"Sabit port: {m.Port} → {m.Host}:{hidden}",
                running ? $"{name} yeniden başlatılacak, çalışan istekler kesilecek." : $"{name} bir sonraki istekte {hidden} portunda başlayacak."
            ],
            ChangesEn:
            [
                $"Command port: --port {m.Port} → --port {hidden}",
                $"Pinned port: {m.Port} → {m.Host}:{hidden}",
                running ? $"{name} will be restarted; running requests will be interrupted." : $"{name} will start on port {hidden} on the next request."
            ]);
    }

    public static async Task<TakeoverStepOutcome> TakeoverAsync(TakeoverContext ctx, ManualEngineConfig m, CancellationToken ct = default)
    {
        var state = ctx.StateStore.Load();
        var st = await StatusAsync(ctx, state, m, ct);
        var group = st.Group;
        var name = st.Name;
        var key = EntryKey(m.Id);

        if (TakeoverHelpers.Precheck(ctx, st, key) is { } early) return early;

        var originalPort = m.Port;
        var host = string.IsNullOrWhiteSpace(m.Host) ? "127.0.0.1" : m.Host.Trim();
        if (ctx.WaitActiveRequestsAsync is not null)
            await ctx.WaitActiveRequestsAsync(host, originalPort, ct);

        var hiddenPort = TakeoverHelpers.ChooseHiddenPort(originalPort, ctx.System.HiddenPortOffset, ctx.Settings.Current, ctx.System);
        if (!TakeoverHelpers.TryReplacePortArgument(m.StartArguments, originalPort, hiddenPort, out var updatedArgs))
        {
            return new TakeoverStepOutcome(m.Id, group, name, Ok: false, Changed: false, Skipped: true, ChangesEnvironment: false,
                MessageTr: $"Başlatma argümanlarında `--port {originalPort}` bulunamadı.",
                MessageEn: $"Start arguments have no `--port {originalPort}` flag.",
                ErrorCode: "incompatible");
        }

        var wasManagedRunning = ctx.ServiceManager?.IsManagedRunning(host, originalPort) == true;
        var entry = new TakeoverEntry
        {
            Id = m.Id,
            Group = group,
            Enabled = true,
            Active = true,
            TakenAt = DateTimeOffset.UtcNow,
            OriginalPort = originalPort,
            HiddenPort = hiddenPort,
            PreviousStartArguments = m.StartArguments,
            WasRunning = wasManagedRunning,
            AddedPinPorts = [originalPort],
            RemovedPins = TakeoverHelpers.PinsOn(ctx.Settings.Current, [originalPort])
        };

        ctx.StateStore.Mutate(s =>
        {
            s.ActiveDaemonPid = Environment.ProcessId;
            s.Entries[key] = entry;
        });

        try
        {
            if (wasManagedRunning && ctx.ServiceManager is not null)
            {
                await ctx.ServiceManager.StopManagedEngineNowAsync(m, ct);
            }

            ManualEngineConfig? updatedConfig = null;
            ctx.Settings.Patch(s =>
            {
                var target = s.ManualEngines.FirstOrDefault(x => x.Id == m.Id);
                if (target is not null)
                {
                    target.Port = hiddenPort;
                    target.StartArguments = updatedArgs;
                    updatedConfig = target.Clone();
                }
                TakeoverHelpers.SetPin(s, name, originalPort, host, hiddenPort);
            });

            if (wasManagedRunning && ctx.ServiceManager is not null && updatedConfig is not null)
            {
                var started = await ctx.ServiceManager.StartManualEngineNowAsync(updatedConfig, ct);
                if (!started) throw new InvalidOperationException($"Engine '{name}' could not be restarted on port {hiddenPort}.");
                if (!await OllamaTakeover.WaitForEngineAsync(ctx, host, hiddenPort, group, ct))
                    throw new InvalidOperationException($"Engine '{name}' did not answer on {host}:{hiddenPort}.");
            }

            if (ctx.ApplyGatewayPinsAsync is not null)
            {
                var ok = await ctx.ApplyGatewayPinsAsync([originalPort], ct);
                if (!ok) throw new InvalidOperationException($"Solovix could not listen on port {originalPort}.");
            }
            if (ctx.RescanAsync is not null) await ctx.RescanAsync(ct);

            ctx.LogLifecycle?.Invoke("takeover_applied", $"Manual engine '{m.Id}' moved ({originalPort} -> {hiddenPort}).", group);
            return new TakeoverStepOutcome(m.Id, group, name, Ok: true, Changed: true, Skipped: false, ChangesEnvironment: false,
                MessageTr: $"{name} Solovix'e alındı ({originalPort} → {hiddenPort}).",
                MessageEn: $"{name} is now routed through Solovix ({originalPort} → {hiddenPort}).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.LogLifecycle?.Invoke("takeover_rollback", $"Rolling back manual engine '{m.Id}' takeover: {ex.Message}", group);
            await ReleaseInternalAsync(ctx, m.Id, name, group, entry, forShutdown: false, settingsOnly: false, CancellationToken.None);
            return new TakeoverStepOutcome(m.Id, group, name, Ok: false, Changed: false, Skipped: false, ChangesEnvironment: false,
                MessageTr: $"{name} alınamadı ve değişiklikler geri alındı: {ex.Message}",
                MessageEn: $"Could not take over {name}; changes were rolled back: {ex.Message}",
                ErrorCode: "takeover_failed");
        }
    }

    public static async Task<TakeoverStepOutcome> ReleaseAsync(
        TakeoverContext ctx,
        string manualId,
        bool forShutdown = false,
        bool settingsOnly = false,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var state = ctx.StateStore.Load();
        var key = EntryKey(manualId);
        var manual = ctx.Settings.Current.ManualEngines.FirstOrDefault(x => string.Equals(x.Id, manualId, StringComparison.OrdinalIgnoreCase));
        var group = manual is not null ? ProviderGroups.Key(manual.EngineType) : "openai";
        var name = manual is not null && !string.IsNullOrWhiteSpace(manual.Name) ? manual.Name : manualId;

        if (!state.Entries.TryGetValue(key, out var entry) || !entry.Active)
        {
            var st = manual is null ? null : await StatusAsync(ctx, state, manual, ct);
            return TakeoverHelpers.NothingToRelease(ctx, key, entry, forShutdown, st, manualId, group, name);
        }

        return await ReleaseInternalAsync(ctx, manual?.Id ?? entry.Id, name, entry.Group.Length > 0 ? entry.Group : group, entry, forShutdown, settingsOnly, ct, timeout);
    }

    private static async Task<TakeoverStepOutcome> ReleaseInternalAsync(
        TakeoverContext ctx,
        string manualId,
        string name,
        string group,
        TakeoverEntry entry,
        bool forShutdown,
        bool settingsOnly,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var key = EntryKey(manualId);
        var timedOut = false;

        var currentManual = ctx.Settings.Current.ManualEngines.FirstOrDefault(x => string.Equals(x.Id, manualId, StringComparison.OrdinalIgnoreCase));
        if (!settingsOnly && currentManual is not null && ctx.ServiceManager?.IsManagedRunning(currentManual.Host, entry.HiddenPort) == true)
        {
            try { await ctx.ServiceManager.StopManagedEngineNowAsync(currentManual, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }

        ManualEngineConfig? restoredConfig = null;
        ctx.Settings.Patch(s =>
        {
            var target = s.ManualEngines.FirstOrDefault(x => string.Equals(x.Id, manualId, StringComparison.OrdinalIgnoreCase));
            if (target is not null)
            {
                if (target.Port == entry.HiddenPort) target.Port = entry.OriginalPort;
                if (entry.PreviousStartArguments is not null) target.StartArguments = entry.PreviousStartArguments;
                restoredConfig = target.Clone();
            }
            TakeoverHelpers.RestorePins(s, entry, new HashSet<int> { entry.HiddenPort });
        });

        if (!forShutdown && ctx.ApplyGatewayPinsAsync is not null)
        {
            try { await ctx.ApplyGatewayPinsAsync([], ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }

        if (!settingsOnly && entry.WasRunning && restoredConfig is not null && ctx.ServiceManager is not null)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout is { } limit) linked.CancelAfter(limit);
            try
            {
                if (await ctx.ServiceManager.StartManualEngineNowAsync(restoredConfig, linked.Token))
                {
                    await OllamaTakeover.WaitForEngineAsync(ctx, restoredConfig.Host, restoredConfig.Port, group, linked.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                timedOut = true;
                ctx.LogLifecycle?.Invoke("takeover_release_timeout", $"Manual engine '{manualId}' restart timed out during release; settings were restored.", group);
            }
        }

        return await TakeoverHelpers.FinishReleaseAsync(ctx, key, entry, forShutdown, settingsOnly, timedOut, manualId, group, name,
            changesEnvironment: false,
            doneTr: $"{name} eski portuna bırakıldı.",
            doneEn: $"{name} was released back to its previous port.",
            ct);
    }
}
