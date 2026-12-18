using System.Text.Json;
using Solovix.Core.Engines;
using Solovix.Core.Models;

namespace Solovix.Core.Takeover;

/// <summary>Detect / Status / Preview / Takeover / Release for Strata (%LOCALAPPDATA%\Strata\launch\*.json).</summary>
public static class StrataTakeover
{
    public const string EngineId = "strata";
    public const string DisplayName = "Strata";

    private sealed record RawPresetFile(string Preset, int Port, string ModelName, string FilePath, DateTime LastWriteUtc);

    private static List<RawPresetFile> ReadAllPresetFiles(string? strataRoot)
    {
        if (string.IsNullOrWhiteSpace(strataRoot)) return [];
        var dir = StrataPresetLocator.LaunchDirectory(strataRoot);
        if (!Directory.Exists(dir)) return [];

        var list = new List<RawPresetFile>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Contains('.')) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("port", out var pp) || !pp.TryGetInt32(out var port) || port is < 1 or > 65535) continue;
                var model = root.TryGetProperty("model_name", out var mp) ? mp.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(model)) continue;
                list.Add(new RawPresetFile(name, port, model, file, File.GetLastWriteTimeUtc(file)));
            }
            catch
            {
            }
        }
        return list.OrderBy(p => p.Port).ThenByDescending(p => p.LastWriteUtc).ToList();
    }

    /// <summary>Presets the user already routes through Solovix by hand: a pin from another port targets their port.</summary>
    private static List<TakeoverPortMap> ManualMaps(AppSettings settings, IReadOnlyList<StrataLaunchPreset> presets)
    {
        var maps = new List<TakeoverPortMap>();
        foreach (var p in presets)
        {
            if (TakeoverHelpers.FindPinToTarget(settings, p.Port) is { } pin && pin.Port != p.Port)
                maps.Add(new TakeoverPortMap(pin.Port, p.Port, p.Preset));
        }
        return maps;
    }

    /// <summary>Presets a takeover moves: all discovered ones except those set up by hand.</summary>
    private static List<StrataLaunchPreset> PresetsToTake(TakeoverContext ctx)
    {
        if (string.IsNullOrWhiteSpace(ctx.System.StrataRoot)) return [];
        var presets = StrataPresetLocator.Discover(ctx.System.StrataRoot);
        var manual = ManualMaps(ctx.Settings.Current, presets).Select(m => m.HiddenPort).ToHashSet();
        return presets.Where(p => !manual.Contains(p.Port)).ToList();
    }

    public static async Task<TakeoverEngineStatus> StatusAsync(TakeoverContext ctx, TakeoverState state, CancellationToken ct = default)
    {
        var sys = ctx.System;
        var settings = ctx.Settings.Current;
        state.Entries.TryGetValue(EngineId, out var entry);

        if (entry is { Active: true })
        {
            var maps = entry.StrataPresets
                .GroupBy(p => p.OriginalPort)
                .Select(g => new TakeoverPortMap(g.Key, g.First().HiddenPort, g.First().Preset))
                .OrderBy(m => m.PublicPort)
                .ToList();
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.ThroughSolovix,
                Enabled: entry.Enabled, ManagedBySolovix: true, ManualSetup: false,
                Ports: maps);
        }

        var activePresets = string.IsNullOrWhiteSpace(sys.StrataRoot) ? [] : StrataPresetLocator.Discover(sys.StrataRoot);
        if (activePresets.Count == 0)
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.NotInstalled,
                Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: []);
        }

        // Manual setup ("Elle yapılmış düzen"): a preset whose port is already the target of a user's pin
        // (e.g. 8082 -> 18082) is routed through Solovix and never moved again. Only the other presets are taken.
        var manualMaps = ManualMaps(settings, activePresets);
        if (manualMaps.Count == activePresets.Count)
        {
            return new TakeoverEngineStatus(
                EngineId, EngineId, DisplayName, TakeoverStatusKind.ThroughSolovix,
                Enabled: true, ManagedBySolovix: false, ManualSetup: true,
                Ports: manualMaps);
        }
        var manualPorts = manualMaps.Select(m => m.HiddenPort).ToHashSet();

        // Check port conflicts across each preset's port
        foreach (var p in activePresets.Where(p => !manualPorts.Contains(p.Port)))
        {
            var owner = sys.FindPortOwner(p.Port);
            if (owner is null || TakeoverHelpers.IsOwnPin(ctx, settings, p.Port, owner)) continue;

            if (sys.IsDockerProcess(owner))
            {
                return new TakeoverEngineStatus(
                    EngineId, EngineId, DisplayName, TakeoverStatusKind.Incompatible,
                    Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false, Ports: [],
                    ReasonTr: $"Docker kapsayıcısı {p.Port} portunu tutuyor",
                    ReasonEn: $"A Docker container holds port {p.Port}");
            }

            var fp = await ctx.Discovery.FingerprintPortAsync("127.0.0.1", p.Port, TimeSpan.FromMilliseconds(450), ct);
            if (!sys.IsStrataOwner(owner, sys.StrataRoot, fp))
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

        var directMaps = activePresets.Where(p => !manualPorts.Contains(p.Port))
            .Select(p => new TakeoverPortMap(p.Port, p.Port, p.Preset)).Concat(manualMaps).OrderBy(m => m.PublicPort).ToList();
        return new TakeoverEngineStatus(
            EngineId, EngineId, DisplayName, TakeoverStatusKind.Direct,
            Enabled: entry?.Enabled == true, ManagedBySolovix: false, ManualSetup: false,
            Ports: directMaps);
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
                    ChangesTr: [st.ManualSetup ? "Elle yapılmış Strata ayarı korunacak (değişiklik yok)." : "Değişecek bir şey yok."],
                    ChangesEn: [st.ManualSetup ? "Manual Strata setup will be kept untouched (no change)." : "Nothing to change."]);
            }

            var changesTr = new List<string>();
            var changesEn = new List<string>();
            foreach (var g in entry.StrataPresets.GroupBy(p => p.OriginalPort))
            {
                var first = g.First();
                changesTr.Add($"Ön ayar '{first.Preset}': port {first.HiddenPort} → {first.OriginalPort}");
                changesTr.Add($"Sabit port kaldırılır: {first.OriginalPort} → 127.0.0.1:{first.HiddenPort}");
                changesEn.Add($"Preset '{first.Preset}': port {first.HiddenPort} → {first.OriginalPort}");
                changesEn.Add($"Pinned port removed: {first.OriginalPort} → 127.0.0.1:{first.HiddenPort}");
            }
            var anyRunning = entry.StrataPresets.Any(p => p.WasRunning);
            if (anyRunning)
            {
                changesTr.Add("Çalışan Strata örnekleri eski portlarında yeniden başlatılacak, çalışan istekler kesilecek.");
                changesEn.Add("Running Strata instances will restart on their previous ports; running requests will be interrupted.");
            }
            return new TakeoverPreview(EngineId, EngineId, DisplayName, "release", AlreadySatisfied: false,
                WillRestart: anyRunning, ChangesEnvironment: false, ChangesTr: changesTr, ChangesEn: changesEn);
        }

        if (st.State == TakeoverStatusKind.ThroughSolovix)
        {
            return new TakeoverPreview(EngineId, EngineId, DisplayName, "takeover", AlreadySatisfied: true,
                WillRestart: false, ChangesEnvironment: false,
                ChangesTr: ["Zaten Solovix üzerinden geçiyor."],
                ChangesEn: ["Already routed through Solovix."]);
        }

        var presets = PresetsToTake(ctx);
        var reserved = new HashSet<int>();
        var tr = new List<string>();
        var en = new List<string>();
        var willRestart = false;

        foreach (var p in presets)
        {
            var hidden = TakeoverHelpers.ChooseHiddenPort(p.Port, ctx.System.HiddenPortOffset, ctx.Settings.Current, ctx.System, reserved);
            reserved.Add(hidden);
            tr.Add($"Ön ayar '{p.Preset}': port {p.Port} → {hidden}");
            tr.Add($"Sabit port: {p.Port} → 127.0.0.1:{hidden}");
            en.Add($"Preset '{p.Preset}': port {p.Port} → {hidden}");
            en.Add($"Pinned port: {p.Port} → 127.0.0.1:{hidden}");

            var fp = await ctx.Discovery.FingerprintPortAsync("127.0.0.1", p.Port, TimeSpan.FromMilliseconds(350), ct);
            if (fp?.Engine == EngineId) willRestart = true;
        }
        if (willRestart)
        {
            tr.Add("Çalışan Strata örnekleri yeniden başlatılacak, çalışan istekler kesilecek.");
            en.Add("Running Strata instances will be restarted; running requests will be interrupted.");
        }

        return new TakeoverPreview(EngineId, EngineId, DisplayName, "takeover", AlreadySatisfied: false,
            WillRestart: willRestart, ChangesEnvironment: false, ChangesTr: tr, ChangesEn: en);
    }

    public static async Task<TakeoverStepOutcome> TakeoverAsync(TakeoverContext ctx, CancellationToken ct = default)
    {
        var state = ctx.StateStore.Load();
        var st = await StatusAsync(ctx, state, ct);

        if (TakeoverHelpers.Precheck(ctx, st, EngineId) is { } early) return early;

        var strataRoot = ctx.System.StrataRoot!;
        var allFiles = ReadAllPresetFiles(strataRoot);
        var activeByPort = PresetsToTake(ctx).ToDictionary(p => p.Port);
        var settingsSnapshot = ctx.Settings.Current;
        var reserved = new HashSet<int>();
        var portMapping = new Dictionary<int, int>();
        var presetBackups = new List<StrataPresetBackup>();
        var manualBackups = new List<ManualPortBackup>();
        var runningByPort = new Dictionary<int, bool>();

        foreach (var port in activeByPort.Keys.OrderBy(x => x))
        {
            if (ctx.WaitActiveRequestsAsync is not null)
                await ctx.WaitActiveRequestsAsync("127.0.0.1", port, ct);

            var hidden = TakeoverHelpers.ChooseHiddenPort(port, ctx.System.HiddenPortOffset, settingsSnapshot, ctx.System, reserved);
            reserved.Add(hidden);
            portMapping[port] = hidden;

            var fp = await ctx.Discovery.FingerprintPortAsync("127.0.0.1", port, TimeSpan.FromMilliseconds(450), ct);
            runningByPort[port] = fp?.Engine == EngineId;
        }

        foreach (var file in allFiles)
        {
            if (!portMapping.TryGetValue(file.Port, out var hidden)) continue;
            var isPrimary = activeByPort.TryGetValue(file.Port, out var primary) &&
                            string.Equals(primary.FilePath, file.FilePath, StringComparison.OrdinalIgnoreCase);
            presetBackups.Add(new StrataPresetBackup
            {
                Preset = file.Preset,
                FilePath = file.FilePath,
                OriginalPort = file.Port,
                HiddenPort = hidden,
                WasRunning = isPrimary && runningByPort[file.Port]
            });

            var engineId = StrataPresetSync.IdFor(file.Preset);
            var manual = settingsSnapshot.ManualEngines.FirstOrDefault(m => m.Id == engineId || (m.Port == file.Port && ProviderGroups.Key(m.EngineType) == EngineId));
            if (manual is not null && manualBackups.All(b => b.EngineId != manual.Id))
            {
                manualBackups.Add(new ManualPortBackup
                {
                    EngineId = manual.Id,
                    OriginalPort = manual.Port,
                    HiddenPort = hidden,
                    PreviousStartArguments = manual.StartArguments
                });
            }
        }

        var pinPorts = portMapping.Keys.OrderBy(p => p).ToList();
        var entry = new TakeoverEntry
        {
            Id = EngineId,
            Group = EngineId,
            Enabled = true,
            Active = true,
            TakenAt = DateTimeOffset.UtcNow,
            StrataPresets = presetBackups,
            ManualPorts = manualBackups,
            AddedPinPorts = pinPorts,
            RemovedPins = TakeoverHelpers.PinsOn(settingsSnapshot, pinPorts)
        };

        ctx.StateStore.Mutate(s =>
        {
            s.ActiveDaemonPid = Environment.ProcessId;
            s.Entries[EngineId] = entry;
        });

        try
        {
            // 1. Stop currently running Strata presets before moving their ports
            foreach (var pb in presetBackups.Where(p => p.WasRunning))
            {
                await ctx.System.StopStrataPresetAsync(strataRoot, pb.Preset, pb.OriginalPort, ct);
                // A second instance next to one that did not stop would hold the model twice in VRAM.
                if (ctx.System.FindPortOwner(pb.OriginalPort) is not null)
                    throw new PresetDidNotStopException(pb.Preset);
            }

            // 2. Rewrite preset JSON files (byte-preserving except for numeric "port")
            foreach (var pb in presetBackups)
            {
                var writeUtc = File.GetLastWriteTimeUtc(pb.FilePath);
                var raw = File.ReadAllBytes(pb.FilePath);
                var updated = TakeoverHelpers.ReplaceTopLevelJsonPort(raw, pb.HiddenPort);
                TakeoverHelpers.WriteBytesAtomic(pb.FilePath, updated);
                File.SetLastWriteTimeUtc(pb.FilePath, writeUtc);
            }

            // 3. Restart presets that were online and verify they answer on their hidden port
            foreach (var pb in presetBackups.Where(p => p.WasRunning))
            {
                var updatedPreset = new StrataLaunchPreset(pb.Preset, pb.HiddenPort, activeByPort[pb.OriginalPort].ModelName, pb.FilePath, DateTime.UtcNow);
                var started = await ctx.System.StartStrataPresetAsync(strataRoot, updatedPreset, ct);
                if (!started) throw new InvalidOperationException($"Strata preset '{pb.Preset}' could not be started on port {pb.HiddenPort}.");
                if (!await OllamaTakeover.WaitForEngineAsync(ctx, "127.0.0.1", pb.HiddenPort, EngineId, ct))
                    throw new InvalidOperationException($"Strata preset '{pb.Preset}' did not answer on 127.0.0.1:{pb.HiddenPort}.");
            }

            // 4. Update synced manual engines & add pinned ports
            ctx.Settings.Patch(s =>
            {
                foreach (var mb in manualBackups)
                {
                    var m = s.ManualEngines.FirstOrDefault(x => x.Id == mb.EngineId);
                    if (m is null) continue;
                    m.Port = mb.HiddenPort;
                    if (TakeoverHelpers.TryReplacePortArgument(m.StartArguments, mb.OriginalPort, mb.HiddenPort, out var newArgs))
                        m.StartArguments = newArgs;
                }
                foreach (var (pub, hid) in portMapping)
                    TakeoverHelpers.SetPin(s, $"Strata · {activeByPort[pub].Preset}", pub, "127.0.0.1", hid);
            });

            if (ctx.ApplyGatewayPinsAsync is not null)
            {
                var ok = await ctx.ApplyGatewayPinsAsync(pinPorts, ct);
                if (!ok) throw new InvalidOperationException($"Solovix could not listen on Strata port(s): {string.Join(", ", pinPorts)}.");
            }
            if (ctx.RescanAsync is not null) await ctx.RescanAsync(ct);

            var summary = string.Join(", ", portMapping.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} → {kv.Value}"));
            ctx.LogLifecycle?.Invoke("takeover_applied", $"Strata moved ({summary}).", EngineId);
            return new TakeoverStepOutcome(EngineId, EngineId, DisplayName, Ok: true, Changed: true, Skipped: false, ChangesEnvironment: false,
                MessageTr: $"Strata Solovix'e alındı ({summary}).",
                MessageEn: $"Strata is now routed through Solovix ({summary}).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.LogLifecycle?.Invoke("takeover_rollback", $"Rolling back Strata takeover: {ex.Message}", EngineId);
            await ReleaseInternalAsync(ctx, entry, forShutdown: false, settingsOnly: false, CancellationToken.None);
            if (ex is PresetDidNotStopException stuck)
            {
                // Solovix could not stop it; the user can make the same setup by hand, which is then never moved again.
                var (guideTr, guideEn) = ManualGuide(presetBackups);
                return new TakeoverStepOutcome(EngineId, EngineId, DisplayName, Ok: false, Changed: false, Skipped: false, ChangesEnvironment: false,
                    MessageTr: $"Strata'daki {stuck.Preset} ön ayarı durdurulamadı; değişiklikler geri alındı. Elle yapmak için:",
                    MessageEn: $"Strata preset {stuck.Preset} could not be stopped; changes were rolled back. To do it by hand:",
                    ErrorCode: "takeover_failed",
                    GuideTr: guideTr,
                    GuideEn: guideEn);
            }
            return new TakeoverStepOutcome(EngineId, EngineId, DisplayName, Ok: false, Changed: false, Skipped: false, ChangesEnvironment: false,
                MessageTr: $"Strata alınamadı ve değişiklikler geri alındı: {ex.Message}",
                MessageEn: $"Could not take over Strata; changes were rolled back: {ex.Message}",
                ErrorCode: "takeover_failed");
        }
    }

    private sealed class PresetDidNotStopException(string preset) : Exception($"Strata preset '{preset}' did not stop.")
    {
        public string Preset { get; } = preset;
    }

    /// <summary>The same move done by hand: stop Strata, new port in each preset file, a pin from the old port.</summary>
    private static (List<string> Tr, List<string> En) ManualGuide(IReadOnlyList<StrataPresetBackup> presets)
    {
        var tr = new List<string> { "Strata'da çalışan ön ayarları kapatın." };
        var en = new List<string> { "Stop the presets running in Strata." };
        foreach (var p in presets)
        {
            var file = p.FilePath;
            tr.Add($"{file} dosyasında \"port\" değerini {p.OriginalPort} yerine {p.HiddenPort} yapın.");
            en.Add($"In {file}, change \"port\" from {p.OriginalPort} to {p.HiddenPort}.");
        }
        foreach (var p in presets)
        {
            var cmd = $"solovix pin add {p.OriginalPort} 127.0.0.1:{p.HiddenPort} --name \"Strata · {p.Preset}\"";
            tr.Add($"Sabit port ekleyin: {p.OriginalPort} → 127.0.0.1:{p.HiddenPort} (Motorlar sayfası ya da `{cmd}`).");
            en.Add($"Add a pinned port: {p.OriginalPort} → 127.0.0.1:{p.HiddenPort} (Engines page or `{cmd}`).");
        }
        tr.Add("Ön ayarları Strata'dan yeniden başlatın.");
        en.Add("Start the presets again in Strata.");
        return (tr, en);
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
        var strataRoot = ctx.System.StrataRoot;
        var timedOut = false;

        // 1. Always restore preset JSON files & pins first
        foreach (var pb in entry.StrataPresets)
        {
            if (!File.Exists(pb.FilePath)) continue;
            try
            {
                var raw = File.ReadAllBytes(pb.FilePath);
                using var doc = JsonDocument.Parse(raw.AsMemory(raw is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0));
                if (doc.RootElement.TryGetProperty("port", out var pp) && pp.TryGetInt32(out var curPort) && curPort == pb.HiddenPort)
                {
                    var writeUtc = File.GetLastWriteTimeUtc(pb.FilePath);
                    var restored = TakeoverHelpers.ReplaceTopLevelJsonPort(raw, pb.OriginalPort);
                    TakeoverHelpers.WriteBytesAtomic(pb.FilePath, restored);
                    File.SetLastWriteTimeUtc(pb.FilePath, writeUtc);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                ctx.LogLifecycle?.Invoke("takeover_release_error", $"Strata preset '{pb.Preset}' could not be restored: {ex.Message}", EngineId);
            }
        }

        var hiddenSet = entry.StrataPresets.Select(p => p.HiddenPort).ToHashSet();
        ctx.Settings.Patch(s =>
        {
            TakeoverHelpers.RestorePins(s, entry, hiddenSet);
            foreach (var mb in entry.ManualPorts)
            {
                var m = s.ManualEngines.FirstOrDefault(x => x.Id == mb.EngineId);
                if (m is null) continue;
                if (m.Port == mb.HiddenPort) m.Port = mb.OriginalPort;
                if (mb.PreviousStartArguments is not null) m.StartArguments = mb.PreviousStartArguments;
            }
        });

        if (!forShutdown && ctx.ApplyGatewayPinsAsync is not null)
        {
            try { await ctx.ApplyGatewayPinsAsync([], ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }

        // 2. Stop hidden-port instances and restart those that were running on their original ports
        if (!settingsOnly && !string.IsNullOrWhiteSpace(strataRoot))
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout is { } limit) linked.CancelAfter(limit);
            try
            {
                foreach (var pb in entry.StrataPresets.Where(p => p.WasRunning))
                {
                    await ctx.System.StopStrataPresetAsync(strataRoot, pb.Preset, pb.HiddenPort, linked.Token);
                    var restoredPreset = new StrataLaunchPreset(pb.Preset, pb.OriginalPort, pb.Preset, pb.FilePath, DateTime.UtcNow);
                    // Still on its old port (it never moved, or did not stop): starting another copy would load the model twice.
                    if (ctx.System.FindPortOwner(pb.OriginalPort) is null && await ctx.System.StartStrataPresetAsync(strataRoot, restoredPreset, linked.Token))
                    {
                        await OllamaTakeover.WaitForEngineAsync(ctx, "127.0.0.1", pb.OriginalPort, EngineId, linked.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                timedOut = true;
                ctx.LogLifecycle?.Invoke("takeover_release_timeout", "Strata restart timed out during release; preset files and pins were restored.", EngineId);
            }
        }

        return await TakeoverHelpers.FinishReleaseAsync(ctx, EngineId, entry, forShutdown, settingsOnly, timedOut, EngineId, EngineId, DisplayName,
            changesEnvironment: false,
            doneTr: "Strata eski portlarına bırakıldı.",
            doneEn: "Strata was released back to its previous ports.",
            ct);
    }
}
