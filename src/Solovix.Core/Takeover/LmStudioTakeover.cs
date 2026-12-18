using Solovix.Core.Engines;
using Solovix.Core.Models;

namespace Solovix.Core.Takeover;

/// <summary>
/// Detect / Status / Preview / Takeover / Release for LM Studio:
/// automatic when the `lms` CLI is available; shows a step-by-step guide otherwise.
/// </summary>
public static class LmStudioTakeover
{
    public const string EngineId = "lmstudio";
    public const string DisplayName = "LM Studio";

    public static async Task<TakeoverEngineStatus> StatusAsync(TakeoverContext ctx, TakeoverState state, CancellationToken ct = default)
    {
        var sys = ctx.System;
        var settings = ctx.Settings.Current;
        var pubPort = sys.LmStudioDefaultPort;
        state.Entries.TryGetValue(EngineId, out var entry);

        if (entry is { Active: true })
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.ThroughSolovix,
                Enabled: entry.Enabled, ManagedBySolovix: true, ManualSetup: false,
                Ports: [new TakeoverPortMap(entry.OriginalPort, entry.HiddenPort)]);
        }

        // Manual setup ("Elle yapılmış düzen"): the user already pinned the default port elsewhere; it is never moved again.
        if (TakeoverHelpers.FindPinOnPort(settings, pubPort) is { } existingPin)
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.ThroughSolovix,
                Enabled: true, ManagedBySolovix: false, ManualSetup: true,
                Ports: [new TakeoverPortMap(pubPort, existingPin.TargetPort)]);
        }

        var owner = sys.FindPortOwner(pubPort);
        var probedDefault = owner is not null
            ? await ctx.Discovery.FingerprintPortAsync("127.0.0.1", pubPort, TimeSpan.FromMilliseconds(450), ct)
            : null;
        var manualLm = settings.ManualEngines.FirstOrDefault(m => m.Enabled && ProviderGroups.Key(m.EngineType) == EngineId);
        var installed = sys.IsLmStudioInstalled() || sys.FindLmStudioCli() is not null || probedDefault?.Engine == EngineId || manualLm is not null;

        if (!installed)
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.NotInstalled,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: []);
        }

        if (owner is not null && !TakeoverHelpers.IsOwnPin(ctx, settings, pubPort, owner))
        {
            if (!sys.IsLmStudioOwner(owner, probedDefault))
            {
                var conflict = TakeoverHelpers.BuildConflict(owner, sys);
                return new TakeoverEngineStatus(
                    EngineId, EngineId, DisplayName, TakeoverStatusKind.PortInUse,
                    Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                    ReasonTr: conflict.FormatMessage(tr: true),
                    ReasonEn: conflict.FormatMessage(tr: false),
                    Conflict: conflict);
            }
        }

        if (sys.FindLmStudioCli() is null)
        {
            var suggested = pubPort + sys.HiddenPortOffset;
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.Incompatible,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                ReasonTr: "lms CLI bulunamadı; sunucu portu LM Studio arayüzünden elle değiştirilmeli",
                ReasonEn: "lms CLI was not found; change the server port manually in LM Studio",
                GuideTr:
                [
                    $"LM Studio → Developer sekmesinde sunucu portunu {pubPort} yerine {suggested} yapın ve sunucuyu başlatın.",
                    $"Motorlar sayfasında Sabit portlar bölümüne {pubPort} → 127.0.0.1:{suggested} ekleyin (ya da `solovix pin add {pubPort} 127.0.0.1:{suggested} --name \"LM Studio\"`)."
                ],
                GuideEn:
                [
                    $"In LM Studio → Developer, change the server port from {pubPort} to {suggested} and start the server.",
                    $"Add pinned port {pubPort} → 127.0.0.1:{suggested} on the Engines page (or run `solovix pin add {pubPort} 127.0.0.1:{suggested} --name \"LM Studio\"`)."
                ]);
        }

        return new TakeoverEngineStatus(
            EngineId, EngineId, DisplayName, TakeoverStatusKind.Direct,
            Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false,
            Ports: [new TakeoverPortMap(pubPort, pubPort)]);
    }

    public static async Task<TakeoverPreview> PreviewAsync(TakeoverContext ctx, TakeoverState state, bool release, CancellationToken ct = default)
    {
        var st = await StatusAsync(ctx, state, ct);
        state.Entries.TryGetValue(EngineId, out var entry);

        if (release)
        {
            if (entry is not { Active: true })
            {
                return new TakeoverPreview(EngineId, EngineId, DisplayName, "release", AlreadySatisfied: true,
                    WillRestart: false, ChangesEnvironment: false,
                    ChangesTr: [st.ManualSetup ? "Elle yapılmış LM Studio ayarı korunacak (değişiklik yok)." : "Değişecek bir şey yok."],
                    ChangesEn: [st.ManualSetup ? "Manual LM Studio setup will be kept untouched (no change)." : "Nothing to change."]);
            }

            return new TakeoverPreview(EngineId, EngineId, DisplayName, "release", AlreadySatisfied: false,
                WillRestart: entry.WasRunning, ChangesEnvironment: false,
                ChangesTr:
                [
                    $"LM Studio sunucusu: port {entry.HiddenPort} → {entry.OriginalPort}",
                    $"Sabit port kaldırılır: {entry.OriginalPort} → 127.0.0.1:{entry.HiddenPort}",
                    entry.WasRunning ? "LM Studio sunucusu eski portunda yeniden başlatılacak, çalışan istekler kesilecek." : "LM Studio sunucusu durdurulacak."
                ],
                ChangesEn:
                [
                    $"LM Studio server: port {entry.HiddenPort} → {entry.OriginalPort}",
                    $"Pinned port removed: {entry.OriginalPort} → 127.0.0.1:{entry.HiddenPort}",
                    entry.WasRunning ? "LM Studio server will restart on its previous port; running requests will be interrupted." : "LM Studio server will stop."
                ]);
        }

        if (st.State == TakeoverStatusKind.ThroughSolovix)
        {
            return new TakeoverPreview(EngineId, EngineId, DisplayName, "takeover", AlreadySatisfied: true,
                WillRestart: false, ChangesEnvironment: false,
                ChangesTr: ["Zaten Solovix üzerinden geçiyor."],
                ChangesEn: ["Already routed through Solovix."]);
        }

        var pubPort = ctx.System.LmStudioDefaultPort;
        var hiddenPort = TakeoverHelpers.ChooseHiddenPort(pubPort, ctx.System.HiddenPortOffset, ctx.Settings.Current, ctx.System);
        return new TakeoverPreview(EngineId, EngineId, DisplayName, "takeover", AlreadySatisfied: false,
            WillRestart: true, ChangesEnvironment: false,
            ChangesTr:
            [
                $"LM Studio sunucusu (`lms server start --port {hiddenPort}`): {pubPort} → {hiddenPort}",
                $"Sabit port: {pubPort} → 127.0.0.1:{hiddenPort}",
                "LM Studio sunucusu yeniden başlatılacak, çalışan istekler kesilecek."
            ],
            ChangesEn:
            [
                $"LM Studio server (`lms server start --port {hiddenPort}`): {pubPort} → {hiddenPort}",
                $"Pinned port: {pubPort} → 127.0.0.1:{hiddenPort}",
                "LM Studio server will be restarted; running requests will be interrupted."
            ]);
    }

    public static async Task<TakeoverStepOutcome> TakeoverAsync(TakeoverContext ctx, CancellationToken ct = default)
    {
        var state = ctx.StateStore.Load();
        var st = await StatusAsync(ctx, state, ct);

        if (TakeoverHelpers.Precheck(ctx, st, EngineId) is { } early) return early;

        var pubPort = ctx.System.LmStudioDefaultPort;
        if (ctx.WaitActiveRequestsAsync is not null)
            await ctx.WaitActiveRequestsAsync("127.0.0.1", pubPort, ct);

        var settingsSnapshot = ctx.Settings.Current;
        var hiddenPort = TakeoverHelpers.ChooseHiddenPort(pubPort, ctx.System.HiddenPortOffset, settingsSnapshot, ctx.System);
        var probedBefore = await ctx.Discovery.FingerprintPortAsync("127.0.0.1", pubPort, TimeSpan.FromMilliseconds(450), ct);
        var wasRunning = probedBefore?.Engine == EngineId || ctx.System.FindPortOwner(pubPort) is not null;

        var entry = new TakeoverEntry
        {
            Id = EngineId,
            Group = EngineId,
            Enabled = true,
            Active = true,
            TakenAt = DateTimeOffset.UtcNow,
            OriginalPort = pubPort,
            HiddenPort = hiddenPort,
            WasRunning = wasRunning,
            AddedPinPorts = [pubPort],
            RemovedPins = TakeoverHelpers.PinsOn(settingsSnapshot, [pubPort])
        };

        ctx.StateStore.Mutate(s =>
        {
            s.ActiveDaemonPid = Environment.ProcessId;
            s.Entries[EngineId] = entry;
        });

        try
        {
            await ctx.System.StopLmStudioServerAsync(ct);
            if (wasRunning && ctx.System.FindPortOwner(pubPort) is not null)
                throw new InvalidOperationException($"LM Studio did not stop on port {pubPort}.");
            var started = await ctx.System.StartLmStudioServerAsync(hiddenPort, ct);
            if (!started) throw new InvalidOperationException($"lms server start --port {hiddenPort} failed.");

            if (!await OllamaTakeover.WaitForEngineAsync(ctx, "127.0.0.1", hiddenPort, EngineId, ct))
                throw new InvalidOperationException($"LM Studio did not answer on 127.0.0.1:{hiddenPort}.");

            ctx.Settings.Patch(s => TakeoverHelpers.SetPin(s, DisplayName, pubPort, "127.0.0.1", hiddenPort));

            if (ctx.ApplyGatewayPinsAsync is not null)
            {
                var ok = await ctx.ApplyGatewayPinsAsync([pubPort], ct);
                if (!ok) throw new InvalidOperationException($"Solovix could not listen on port {pubPort}.");
            }
            if (ctx.RescanAsync is not null) await ctx.RescanAsync(ct);

            ctx.LogLifecycle?.Invoke("takeover_applied", $"LM Studio moved ({pubPort} -> {hiddenPort}).", EngineId);
            return new TakeoverStepOutcome(EngineId, EngineId, DisplayName, Ok: true, Changed: true, Skipped: false, ChangesEnvironment: false,
                MessageTr: $"LM Studio Solovix'e alındı ({pubPort} → {hiddenPort}).",
                MessageEn: $"LM Studio is now routed through Solovix ({pubPort} → {hiddenPort}).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.LogLifecycle?.Invoke("takeover_rollback", $"Rolling back LM Studio takeover: {ex.Message}", EngineId);
            await ReleaseInternalAsync(ctx, entry, forShutdown: false, settingsOnly: false, CancellationToken.None);
            return new TakeoverStepOutcome(EngineId, EngineId, DisplayName, Ok: false, Changed: false, Skipped: false, ChangesEnvironment: false,
                MessageTr: $"LM Studio alınamadı ve değişiklikler geri alındı: {ex.Message}",
                MessageEn: $"Could not take over LM Studio; changes were rolled back: {ex.Message}",
                ErrorCode: "takeover_failed");
        }
    }

    public static async Task<TakeoverStepOutcome> ReleaseAsync(
        TakeoverContext ctx,
        bool forShutdown = false,
        bool settingsOnly = false,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var state = ctx.StateStore.Load();
        if (!state.Entries.TryGetValue(EngineId, out var entry) || !entry.Active)
            return TakeoverHelpers.NothingToRelease(ctx, EngineId, entry, forShutdown, await StatusAsync(ctx, state, ct), EngineId, EngineId, DisplayName);

        return await ReleaseInternalAsync(ctx, entry, forShutdown, settingsOnly, ct, timeout);
    }

    private static async Task<TakeoverStepOutcome> ReleaseInternalAsync(
        TakeoverContext ctx,
        TakeoverEntry entry,
        bool forShutdown,
        bool settingsOnly,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var timedOut = false;

        ctx.Settings.Patch(s => TakeoverHelpers.RestorePins(s, entry, new HashSet<int> { entry.HiddenPort }));

        if (!forShutdown && ctx.ApplyGatewayPinsAsync is not null)
        {
            try { await ctx.ApplyGatewayPinsAsync([], ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }

        if (!settingsOnly)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout is { } limit) linked.CancelAfter(limit);
            try
            {
                await ctx.System.StopLmStudioServerAsync(linked.Token);
                if (entry.WasRunning && ctx.System.FindPortOwner(entry.OriginalPort) is null && await ctx.System.StartLmStudioServerAsync(entry.OriginalPort, linked.Token))
                {
                    await OllamaTakeover.WaitForEngineAsync(ctx, "127.0.0.1", entry.OriginalPort, EngineId, linked.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                timedOut = true;
                ctx.LogLifecycle?.Invoke("takeover_release_timeout", "LM Studio restart timed out during release; pins were restored.", EngineId);
            }
        }

        return await TakeoverHelpers.FinishReleaseAsync(ctx, EngineId, entry, forShutdown, settingsOnly, timedOut, EngineId, EngineId, DisplayName,
            changesEnvironment: false,
            doneTr: "LM Studio eski portuna bırakıldı.",
            doneEn: "LM Studio was released back to its previous port.",
            ct);
    }
}
