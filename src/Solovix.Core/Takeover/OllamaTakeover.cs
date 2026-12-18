using Solovix.Core.Engines;
using Solovix.Core.Models;

namespace Solovix.Core.Takeover;

public sealed class TakeoverContext
{
    public required SettingsStore Settings { get; init; }
    public required TakeoverStateStore StateStore { get; init; }
    public required ITakeoverSystem System { get; init; }
    public required IPortDiscovery Discovery { get; init; }
    public IEngineServiceManager? ServiceManager { get; init; }
    public Func<string, int, CancellationToken, Task>? WaitActiveRequestsAsync { get; init; }
    public Func<IReadOnlyList<int>, CancellationToken, Task<bool>>? ApplyGatewayPinsAsync { get; init; }
    public Func<CancellationToken, Task>? RescanAsync { get; init; }
    public Action<string, string, string?>? LogLifecycle { get; init; }
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(12);
    public bool IsDaemonRunning { get; init; }
}

/// <summary>Detect / Status / Preview / Takeover / Release for Ollama (OLLAMA_HOST + tray/CLI restart + pinned port).</summary>
public static class OllamaTakeover
{
    public const string EngineId = "ollama";
    public const string DisplayName = "Ollama";

    public static async Task<TakeoverEngineStatus> StatusAsync(TakeoverContext ctx, TakeoverState state, CancellationToken ct = default)
    {
        var sys = ctx.System;
        var settings = ctx.Settings.Current;
        var pubPort = sys.OllamaDefaultPort;
        state.Entries.TryGetValue(EngineId, out var entry);

        // 1. Active takeover recorded in takeover.json
        if (entry is { Active: true })
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.ThroughSolovix,
                Enabled: entry.Enabled, ManagedBySolovix: true, ManualSetup: false,
                Ports: [new TakeoverPortMap(entry.OriginalPort, entry.HiddenPort)]);
        }

        // 2. Manual setup ("Elle yapılmış düzen"): the user already pinned the default port to another local port.
        //    That is "through Solovix" whether or not Ollama answers right now; it is never moved a second time.
        var rawEnv = sys.ReadUserEnvironment("OLLAMA_HOST");
        var envParsed = TakeoverHelpers.TryParseOllamaHost(rawEnv, pubPort, out var envHost, out _);
        if (TakeoverHelpers.FindPinOnPort(settings, pubPort) is { } existingPin)
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.ThroughSolovix,
                Enabled: true, ManagedBySolovix: false, ManualSetup: true,
                Ports: [new TakeoverPortMap(pubPort, existingPin.TargetPort)]);
        }

        // 3. Port conflict on default port? Check before NotInstalled if an external proxy holds 11434 while Ollama is installed
        var exe = sys.FindOllamaExecutable() ?? sys.FindOllamaTrayExecutable();
        var manualOllama = settings.ManualEngines.FirstOrDefault(m => m.Enabled && ProviderGroups.Key(m.EngineType) == EngineId);
        var ownerOnDefault = sys.FindPortOwner(pubPort);
        var probedDefault = ownerOnDefault is not null
            ? await ctx.Discovery.FingerprintPortAsync("127.0.0.1", pubPort, TimeSpan.FromMilliseconds(450), ct)
            : null;

        var installed = exe is not null || manualOllama is not null || sys.IsOllamaWindowsService() ||
                        sys.IsOllamaProcessRunning() || probedDefault?.Engine == EngineId || !string.IsNullOrWhiteSpace(rawEnv);

        if (!installed)
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.NotInstalled,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: []);
        }

        // 4. Incompatibility checks
        if (!envParsed || !TakeoverHelpers.IsLoopbackHost(envHost))
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.Incompatible,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                ReasonTr: $"OLLAMA_HOST uzak adrese ayarlı ({rawEnv})",
                ReasonEn: $"OLLAMA_HOST points to a remote address ({rawEnv})");
        }

        if (sys.IsOllamaWindowsService() || manualOllama?.StartMode == EngineStartMode.WindowsService)
        {
            var suggested = pubPort + sys.HiddenPortOffset;
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.Incompatible,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                ReasonTr: "Windows hizmeti olarak çalışıyor (yönetici izni gerekir)",
                ReasonEn: "Runs as a Windows service (administrator rights required)",
                GuideTr:
                [
                    $"Hizmet ortam değişkenine OLLAMA_HOST=127.0.0.1:{suggested} ekleyin ve Ollama hizmetini yeniden başlatın.",
                    $"Ardından `solovix pin add {pubPort} 127.0.0.1:{suggested} --name Ollama` komutunu çalıştırın."
                ],
                GuideEn:
                [
                    $"Set OLLAMA_HOST=127.0.0.1:{suggested} on the Windows service and restart the Ollama service.",
                    $"Then run `solovix pin add {pubPort} 127.0.0.1:{suggested} --name Ollama`."
                ]);
        }

        if (ownerOnDefault is not null && !TakeoverHelpers.IsOwnPin(ctx, settings, pubPort, ownerOnDefault))
        {
            if (sys.IsDockerProcess(ownerOnDefault))
            {
                var suggested = pubPort + sys.HiddenPortOffset;
                return new TakeoverEngineStatus(
                    EngineId, EngineId, DisplayName, TakeoverStatusKind.Incompatible,
                    Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                    ReasonTr: "Docker kapsayıcısında çalışıyor",
                    ReasonEn: "Runs inside a Docker container",
                    GuideTr:
                    [
                        $"Kapsayıcıyı `-p 127.0.0.1:{suggested}:11434` port eşlemesiyle yeniden başlatın.",
                        $"Ardından `solovix pin add {pubPort} 127.0.0.1:{suggested} --name Ollama` komutunu çalıştırın."
                    ],
                    GuideEn:
                    [
                        $"Recreate the container with `-p 127.0.0.1:{suggested}:11434`.",
                        $"Then run `solovix pin add {pubPort} 127.0.0.1:{suggested} --name Ollama`."
                    ]);
            }

            var isOwnOllama = sys.IsOllamaOwner(ownerOnDefault) && probedDefault?.Engine == EngineId;
            if (!isOwnOllama)
            {
                var conflict = TakeoverHelpers.BuildConflict(ownerOnDefault, sys);
                return new TakeoverEngineStatus(
                    EngineId, EngineId, DisplayName, TakeoverStatusKind.PortInUse,
                    Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                    ReasonTr: conflict.FormatMessage(tr: true),
                    ReasonEn: conflict.FormatMessage(tr: false),
                    Conflict: conflict);
            }

            if (!sys.CanControlProcess(ownerOnDefault.ProcessId))
            {
                var suggested = pubPort + sys.HiddenPortOffset;
                return new TakeoverEngineStatus(
                    EngineId, EngineId, DisplayName, TakeoverStatusKind.Incompatible,
                    Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                    ReasonTr: "Yönetici veya sistem hesabıyla çalışıyor",
                    ReasonEn: "Runs under an elevated or system account",
                    GuideTr:
                    [
                        $"Görevi/servisi OLLAMA_HOST=127.0.0.1:{suggested} ile çalışacak şekilde güncelleyin.",
                        $"Ardından `solovix pin add {pubPort} 127.0.0.1:{suggested} --name Ollama` komutunu çalıştırın."
                    ],
                    GuideEn:
                    [
                        $"Configure the task or service with OLLAMA_HOST=127.0.0.1:{suggested}.",
                        $"Then run `solovix pin add {pubPort} 127.0.0.1:{suggested} --name Ollama`."
                    ]);
            }
        }

        if (exe is null)
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.Incompatible,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                ReasonTr: "ollama.exe bulunamadı",
                ReasonEn: "ollama.exe was not found");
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
                    ChangesTr: [st.ManualSetup ? "Elle yapılmış ayar korunacak (değişiklik yok)." : "Değişecek bir şey yok."],
                    ChangesEn: [st.ManualSetup ? "Manual setup will be kept untouched (no change)." : "Nothing to change."]);
            }

            var prevDisplayTr = entry.HadPreviousEnv ? entry.PreviousEnv! : "(silinir)";
            var prevDisplayEn = entry.HadPreviousEnv ? entry.PreviousEnv! : "(removed)";
            return new TakeoverPreview(EngineId, EngineId, DisplayName, "release", AlreadySatisfied: false,
                WillRestart: entry.WasRunning, ChangesEnvironment: true,
                ChangesTr:
                [
                    $"OLLAMA_HOST: {entry.WrittenEnv} → {prevDisplayTr}",
                    $"Sabit port kaldırılır: {entry.OriginalPort} → 127.0.0.1:{entry.HiddenPort}",
                    entry.WasRunning ? "Ollama eski portunda yeniden başlatılacak, çalışan istekler kesilecek." : "Ollama kapatılacak."
                ],
                ChangesEn:
                [
                    $"OLLAMA_HOST: {entry.WrittenEnv} → {prevDisplayEn}",
                    $"Pinned port removed: {entry.OriginalPort} → 127.0.0.1:{entry.HiddenPort}",
                    entry.WasRunning ? "Ollama will restart on its previous port; running requests will be interrupted." : "Ollama will stop."
                ]);
        }

        if (st.State == TakeoverStatusKind.ThroughSolovix)
        {
            return new TakeoverPreview(EngineId, EngineId, DisplayName, "takeover", AlreadySatisfied: true,
                WillRestart: false, ChangesEnvironment: false,
                ChangesTr: ["Zaten Solovix üzerinden geçiyor."],
                ChangesEn: ["Already routed through Solovix."]);
        }

        var pubPort = ctx.System.OllamaDefaultPort;
        var hiddenPort = TakeoverHelpers.ChooseHiddenPort(pubPort, ctx.System.HiddenPortOffset, ctx.Settings.Current, ctx.System);
        var oldEnv = ctx.System.ReadUserEnvironment("OLLAMA_HOST");
        return new TakeoverPreview(EngineId, EngineId, DisplayName, "takeover", AlreadySatisfied: false,
            WillRestart: true, ChangesEnvironment: true,
            ChangesTr:
            [
                $"OLLAMA_HOST: {oldEnv ?? "(yok)"} → 127.0.0.1:{hiddenPort}",
                $"Sabit port: {pubPort} → 127.0.0.1:{hiddenPort}",
                "Ollama yeniden başlatılacak, çalışan istekler kesilecek."
            ],
            ChangesEn:
            [
                $"OLLAMA_HOST: {oldEnv ?? "(none)"} → 127.0.0.1:{hiddenPort}",
                $"Pinned port: {pubPort} → 127.0.0.1:{hiddenPort}",
                "Ollama will be restarted; running requests will be interrupted."
            ]);
    }

    public static async Task<TakeoverStepOutcome> TakeoverAsync(TakeoverContext ctx, CancellationToken ct = default)
    {
        var state = ctx.StateStore.Load();
        var st = await StatusAsync(ctx, state, ct);

        if (TakeoverHelpers.Precheck(ctx, st, EngineId) is { } early) return early;

        var sys = ctx.System;
        var pubPort = sys.OllamaDefaultPort;
        var prevEnv = sys.ReadUserEnvironment("OLLAMA_HOST");
        TakeoverHelpers.TryParseOllamaHost(prevEnv, pubPort, out _, out var currentPort);

        if (ctx.WaitActiveRequestsAsync is not null)
            await ctx.WaitActiveRequestsAsync("127.0.0.1", currentPort, ct);

        var settingsSnapshot = ctx.Settings.Current;
        var hiddenPort = TakeoverHelpers.ChooseHiddenPort(pubPort, sys.HiddenPortOffset, settingsSnapshot, sys);
        var wasTray = sys.IsOllamaTrayRunning();
        var probedBefore = await ctx.Discovery.FingerprintPortAsync("127.0.0.1", currentPort, TimeSpan.FromMilliseconds(450), ct);
        var wasRunning = wasTray || sys.IsOllamaProcessRunning() || probedBefore?.Engine == EngineId;

        var manualBackups = settingsSnapshot.ManualEngines
            .Where(m => ProviderGroups.Key(m.EngineType) == EngineId && (m.Port == pubPort || m.Port == currentPort))
            .Select(m => new ManualPortBackup { EngineId = m.Id, OriginalPort = m.Port, HiddenPort = hiddenPort, PreviousStartArguments = m.StartArguments })
            .ToList();

        var newEnv = $"127.0.0.1:{hiddenPort}";
        var entry = new TakeoverEntry
        {
            Id = EngineId,
            Group = EngineId,
            Enabled = true,
            Active = true,
            TakenAt = DateTimeOffset.UtcNow,
            HadPreviousEnv = prevEnv is not null,
            PreviousEnv = prevEnv,
            WrittenEnv = newEnv,
            WasRunning = wasRunning,
            UsedTrayApp = wasTray,
            OriginalPort = pubPort,
            HiddenPort = hiddenPort,
            ManualPorts = manualBackups,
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
            sys.WriteUserEnvironment("OLLAMA_HOST", newEnv);

            await sys.StopOllamaAsync(ct);
            // Starting a second Ollama next to one that did not stop would hold two copies of the models.
            if (wasRunning && sys.FindPortOwner(currentPort) is not null)
                throw new InvalidOperationException($"Ollama did not stop on port {currentPort}.");
            var started = await sys.StartOllamaAsync(hiddenPort, newEnv, wasTray, ct);
            if (!started) throw new InvalidOperationException("Ollama could not be started on the hidden port.");

            if (!await WaitForEngineAsync(ctx, "127.0.0.1", hiddenPort, EngineId, ct))
                throw new InvalidOperationException($"Ollama did not answer on 127.0.0.1:{hiddenPort}.");

            ctx.Settings.Patch(s =>
            {
                foreach (var mb in manualBackups)
                {
                    var m = s.ManualEngines.FirstOrDefault(x => x.Id == mb.EngineId);
                    if (m is not null) m.Port = hiddenPort;
                }
                TakeoverHelpers.SetPin(s, DisplayName, pubPort, "127.0.0.1", hiddenPort);
            });

            if (ctx.ApplyGatewayPinsAsync is not null)
            {
                var ok = await ctx.ApplyGatewayPinsAsync([pubPort], ct);
                if (!ok) throw new InvalidOperationException($"Solovix could not listen on port {pubPort}.");
            }
            if (ctx.RescanAsync is not null) await ctx.RescanAsync(ct);

            ctx.LogLifecycle?.Invoke("takeover_applied", $"Ollama moved to 127.0.0.1:{hiddenPort}; pinned {pubPort} -> {hiddenPort}.", EngineId);
            return new TakeoverStepOutcome(EngineId, EngineId, DisplayName, Ok: true, Changed: true, Skipped: false, ChangesEnvironment: true,
                MessageTr: $"Ollama Solovix'e alındı ({pubPort} → {hiddenPort}). Açık terminaller eski OLLAMA_HOST değerini görmeye devam eder.",
                MessageEn: $"Ollama is now routed through Solovix ({pubPort} → {hiddenPort}). Already-open terminals still see the previous OLLAMA_HOST value.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.LogLifecycle?.Invoke("takeover_rollback", $"Rolling back Ollama takeover: {ex.Message}", EngineId);
            await ReleaseInternalAsync(ctx, entry, forShutdown: false, settingsOnly: false, CancellationToken.None);
            return new TakeoverStepOutcome(EngineId, EngineId, DisplayName, Ok: false, Changed: false, Skipped: false, ChangesEnvironment: false,
                MessageTr: $"Ollama alınamadı ve değişiklikler geri alındı: {ex.Message}",
                MessageEn: $"Could not take over Ollama; changes were rolled back: {ex.Message}",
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
        var sys = ctx.System;
        var timedOut = false;

        // 1. Always restore settings & environment first so even a timeout leaves files/env clean.
        // Only a value Solovix wrote is put back; a value the user changed since then stays.
        var currentEnv = sys.ReadUserEnvironment("OLLAMA_HOST");
        if (entry.WrittenEnv is null || string.Equals(currentEnv, entry.WrittenEnv, StringComparison.OrdinalIgnoreCase))
            sys.WriteUserEnvironment("OLLAMA_HOST", entry.HadPreviousEnv ? entry.PreviousEnv : null);

        ctx.Settings.Patch(s =>
        {
            TakeoverHelpers.RestorePins(s, entry, new HashSet<int> { entry.HiddenPort });
            foreach (var mb in entry.ManualPorts)
            {
                var m = s.ManualEngines.FirstOrDefault(x => x.Id == mb.EngineId);
                if (m is not null && m.Port == mb.HiddenPort) m.Port = mb.OriginalPort;
            }
        });

        if (!forShutdown && ctx.ApplyGatewayPinsAsync is not null)
        {
            try { await ctx.ApplyGatewayPinsAsync([], ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }

        // 2. Restart engine on its previous port unless Windows is shutting down (settingsOnly).
        if (!settingsOnly)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout is { } limit) linked.CancelAfter(limit);
            try
            {
                await sys.StopOllamaAsync(linked.Token);
                if (entry.WasRunning)
                {
                    var targetEnv = entry.HadPreviousEnv ? entry.PreviousEnv : null;
                    TakeoverHelpers.TryParseOllamaHost(targetEnv, entry.OriginalPort, out _, out var restoredPort);
                    // Still on its old port (it never moved, or did not stop): no second copy.
                    if (sys.FindPortOwner(restoredPort) is null && await sys.StartOllamaAsync(restoredPort, targetEnv, entry.UsedTrayApp, linked.Token))
                    {
                        await WaitForEngineAsync(ctx, "127.0.0.1", restoredPort, EngineId, linked.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                timedOut = true;
                ctx.LogLifecycle?.Invoke("takeover_release_timeout", "Ollama restart timed out during release; environment and pins were restored.", EngineId);
            }
        }

        return await TakeoverHelpers.FinishReleaseAsync(ctx, EngineId, entry, forShutdown, settingsOnly, timedOut, EngineId, EngineId, DisplayName,
            changesEnvironment: true,
            doneTr: "Ollama eski portuna bırakıldı. Açık terminaller eski OLLAMA_HOST değerini görmeye devam eder.",
            doneEn: "Ollama was released back to its previous port. Already-open terminals still see the previous OLLAMA_HOST value.",
            ct);
    }

    internal static async Task<bool> WaitForEngineAsync(TakeoverContext ctx, string host, int port, string expectedEngine, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + ctx.HealthTimeout;
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var fp = await ctx.Discovery.FingerprintPortAsync(host, port, TimeSpan.FromMilliseconds(500), ct);
            if (fp is not null && string.Equals(ProviderGroups.Key(fp.Engine), ProviderGroups.Key(expectedEngine), StringComparison.OrdinalIgnoreCase))
                return true;
            await Task.Delay(250, ct);
        }
        return false;
    }
}
