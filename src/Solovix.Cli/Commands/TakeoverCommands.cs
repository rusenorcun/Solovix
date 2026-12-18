using System.CommandLine;
using System.Text.Json.Nodes;
using Solovix.Core.Control;
using Solovix.Core.Engines;
using Solovix.Core.Takeover;

namespace Solovix.Cli.Commands;

/// <summary>
/// takeover [&lt;engine&gt;|--all] [--yes] [--dry-run] · takeover status · release &lt;engine&gt;|--all [--yes] [--dry-run]
/// </summary>
public static class TakeoverCommands
{
    public static IEnumerable<Command> Build(CliContext ctx)
    {
        yield return BuildTakeover(ctx);
        yield return BuildRelease(ctx);
    }

    private static Option<bool> Yes(CliContext ctx) => new("--yes", "-y") { Description = ctx.L("Sormadan uygula", "Apply without asking") };
    private static Option<bool> DryRun(CliContext ctx) => new("--dry-run") { Description = ctx.L("Yalnızca ne değişeceğini göster", "Only show what would change") };
    private static Option<bool> All(CliContext ctx) => new("--all") { Description = ctx.L("Tüm motorlar", "Every engine") };

    private static Argument<string?> EngineArg(CliContext ctx)
    {
        var arg = new Argument<string?>("engine")
        {
            Description = ctx.L("Motor (kısa ad yeter: ollama, strata, lmstudio, llamacpp…)", "Engine (a short name is enough: ollama, strata, lmstudio, llamacpp…)"),
            Arity = ArgumentArity.ZeroOrOne
        };
        arg.CompletionSources.Add(ProviderGroups.Known);
        return arg;
    }

    private static Command BuildTakeover(CliContext ctx)
    {
        var engine = EngineArg(ctx);
        var all = All(ctx);
        var yes = Yes(ctx);
        var dry = DryRun(ctx);

        var cmd = new Command("takeover", ctx.L(
            "Motoru gizli porta taşır ve eski portunu Solovix üzerinden geçirir. Argümansız: durum.",
            "Moves an engine to a hidden port and listens on its public port through Solovix. No argument: status."))
            .With(engine, all, yes, dry);

        cmd.Does(ctx, async (pr, ct) =>
        {
            var name = pr.GetValue(engine);
            if (name is null && !pr.GetValue(all)) return await StatusAsync(ctx, ct);
            return await RunTakeoverAsync(ctx, name, pr.GetValue(all), pr.GetValue(yes), pr.GetValue(dry), ct);
        });

        cmd.With(new Command("status", ctx.L("Motorların devralma durumunu gösterir.", "Show the takeover state of all engines."))
            .Does(ctx, (_, ct) => StatusAsync(ctx, ct)));

        return cmd;
    }

    private static Command BuildRelease(CliContext ctx)
    {
        var engine = EngineArg(ctx);
        var all = All(ctx);
        var yes = Yes(ctx);
        var dry = DryRun(ctx);

        return new Command("release", ctx.L(
            "Devralınan motorları eski portlarına ve ayarlarına geri döndürür.",
            "Restores taken-over engines back to their previous ports and settings."))
            .With(engine, all, yes, dry)
            .Does(ctx, (pr, ct) =>
            {
                var name = pr.GetValue(engine);
                if (name is null && !pr.GetValue(all))
                    throw new CliException(ExitCodes.Usage, "usage", ctx.L("Bir motor ya da --all verin.", "Give an engine or --all."));
                return RunReleaseAsync(ctx, name, pr.GetValue(all), pr.GetValue(yes), pr.GetValue(dry), ct);
            });
    }

    // status -----------------------------------------------------------------------------------------

    public static async Task<int> StatusAsync(CliContext ctx, CancellationToken ct)
    {
        TakeoverOverviewDto overview;
        bool online;
        using var client = ctx.CreateClient();
        if (await client.PingAsync(ct))
        {
            overview = await client.GetTakeoverAsync(ct);
            online = true;
        }
        else
        {
            var offline = TakeoverCoordinator.CreateOffline(ctx.Paths, ctx.TakeoverSystem, ctx.StrataRoot);
            overview = await offline.GetOverviewAsync(ct);
            online = false;
        }

        var tr = ctx.Lang == "tr";
        ctx.Result(new JsonObject
        {
            ["daemon"] = ConfigAccess.DaemonState(online),
            ["has_unfinished_recovery"] = overview.HasUnfinishedRecovery,
            ["engines"] = CliJson.Node(overview.Engines)
        }, () =>
        {
            if (overview.HasUnfinishedRecovery)
            {
                ctx.Info(ctx.Yellow(ctx.L(
                    "! Önceki oturumdan kalan motor yönlendirmesi bulundu. Geri almak için: solovix release --all",
                    "! Unfinished engine takeover from an earlier session found. To undo: solovix release --all")));
            }
            Table.Write(ctx, ["ENGINE", "NAME", "STATE", "PORTS", "DETAIL"], overview.Engines.Select(e => (IReadOnlyList<string>)
            [
                e.Id,
                e.Name,
                FormatState(ctx, e.State),
                FormatPorts(e),
                FormatDetail(e, tr)
            ]));
        });
        return ExitCodes.Ok;
    }

    // takeover ---------------------------------------------------------------------------------------

    private static async Task<int> RunTakeoverAsync(CliContext ctx, string? name, bool all, bool yes, bool dryRun, CancellationToken ct)
    {
        var tr = ctx.Lang == "tr";
        using var client = await Daemon.RequireAsync(ctx, ct);
        var preview = await client.PreviewTakeoverAsync(new TakeoverRequest(name, all, Release: false), ct);

        if (!all && preview.Skipped.Count > 0)
        {
            ThrowSingleFailure(ctx, preview.Skipped[0], tr);
        }

        var conflictSkips = preview.Skipped.Where(s => s.ErrorCode == "port_in_use").ToList();
        if (!ctx.Json)
        {
            foreach (var s in preview.Skipped)
            {
                ctx.Err.WriteLine((s.ErrorCode == "port_in_use" ? ctx.Red(s.Name + ": ") : ctx.Yellow(s.Name + ": ")) + s.Message(tr));
            }
            PrintPreview(ctx, preview.Previews, tr);
        }

        var pending = preview.Previews.Where(p => !p.AlreadySatisfied).ToList();
        if (dryRun || pending.Count == 0)
        {
            if (conflictSkips.Count > 0 && pending.Count == 0 && !dryRun)
            {
                var c = conflictSkips[0];
                throw new CliException(ExitCodes.Upstream, "port_in_use", c.Message(tr), conflict: c.Conflict);
            }
            if (ctx.Json) ctx.WriteJson(BuildReport(preview.Previews, null, preview.Skipped, applied: false, tr));
            else if (pending.Count == 0) ctx.Info(ctx.L("Uygulanacak değişiklik yok.", "No changes to apply."));
            return ExitCodes.Ok;
        }

        if (!yes)
        {
            if (ctx.Json || !ctx.IsInteractiveInput)
                throw new CliException(ExitCodes.Usage, "confirmation_required",
                    ctx.L("Uygulamak için --yes, yalnızca görmek için --dry-run verin.", "Pass --yes to apply, or --dry-run to only look."));
            ctx.Out.Write($"{ctx.L("Uygulansın mı?", "Apply?")} [y/N] ");
            if (ctx.In.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes" or "e" or "evet")) return ExitCodes.Ok;
        }

        var applied = await client.ApplyTakeoverAsync(new TakeoverRequest(name, all, Release: false), ct);
        if (!all && applied.Results.FirstOrDefault(r => !r.Ok) is { } singleErr)
        {
            ThrowSingleFailure(ctx, singleErr, tr);
        }

        var allResults = applied.Results.Concat(preview.Skipped.Where(s => applied.Results.All(r => r.Id != s.Id))).ToList();
        var hasPortInUse = allResults.Any(r => r.ErrorCode == "port_in_use");

        ctx.Result(BuildReport(preview.Previews, applied.Results, preview.Skipped, applied: true, tr), () =>
        {
            foreach (var r in applied.Results)
            {
                if (r.Ok)
                    ctx.Info(ctx.Green("✓ ") + $"{r.Name}: {r.Message(tr)}");
                else
                {
                    ctx.Err.WriteLine(ctx.Red("✗ ") + $"{r.Name}: {r.Message(tr)}");
                    foreach (var (step, i) in r.Guide(tr).Select((g, i) => (g, i))) ctx.Err.WriteLine($"  {i + 1}. {step}");
                }
            }
        });

        return hasPortInUse || !applied.Ok ? ExitCodes.Upstream : ExitCodes.Ok;
    }

    // release (daemon or offline) ---------------------

    private static async Task<int> RunReleaseAsync(CliContext ctx, string? name, bool all, bool yes, bool dryRun, CancellationToken ct)
    {
        var tr = ctx.Lang == "tr";
        using var client = ctx.CreateClient();
        var online = await client.PingAsync(ct);

        TakeoverPreviewResponse preview;
        TakeoverCoordinator? offline = null;
        IReadOnlyList<string>? offlineTargetIds = null;

        if (online)
        {
            preview = await client.PreviewTakeoverAsync(new TakeoverRequest(name, all, Release: true), ct);
        }
        else
        {
            offline = TakeoverCoordinator.CreateOffline(ctx.Paths, ctx.TakeoverSystem, ctx.StrataRoot);
            var resolved = await offline.ResolveTargetsAsync(name, all, forRelease: true, ct);
            if (resolved.AmbiguousCandidates.Count > 1)
                throw new CliException(ExitCodes.Usage, "ambiguous_engine",
                    ctx.L($"'{name}' birden çok motora uyuyor:", $"'{name}' matches more than one engine:"), null, resolved.AmbiguousCandidates);
            if (!all && resolved.TargetIds.Count == 0)
                throw new CliException(ExitCodes.NotFound, "not_found",
                    ctx.L($"Bilinmeyen motor: {name}", $"Unknown engine: {name}"), null, resolved.AllKnownIds);
            offlineTargetIds = resolved.TargetIds;
            preview = await offline.PreviewAsync(offlineTargetIds, release: true, all, ct);
        }

        if (!ctx.Json) PrintPreview(ctx, preview.Previews, tr);
        var pending = preview.Previews.Where(p => !p.AlreadySatisfied).ToList();
        if (dryRun || pending.Count == 0)
        {
            // Clear stale crash banner if `release --all` ran and nothing active remained
            if (!dryRun && all)
            {
                if (online) await client.ApplyTakeoverAsync(new TakeoverRequest(DismissRecovery: true), ct);
                else offline?.DismissRecoveryNotice();
            }
            if (ctx.Json) ctx.WriteJson(BuildReport(preview.Previews, null, preview.Skipped, applied: false, tr));
            else if (pending.Count == 0) ctx.Info(ctx.L("Uygulanacak değişiklik yok.", "No changes to apply."));
            return ExitCodes.Ok;
        }

        if (!yes)
        {
            if (ctx.Json || !ctx.IsInteractiveInput)
                throw new CliException(ExitCodes.Usage, "confirmation_required",
                    ctx.L("Uygulamak için --yes, yalnızca görmek için --dry-run verin.", "Pass --yes to apply, or --dry-run to only look."));
            ctx.Out.Write($"{ctx.L("Uygulansın mı?", "Apply?")} [y/N] ");
            if (ctx.In.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes" or "e" or "evet")) return ExitCodes.Ok;
        }

        var applied = online
            ? await client.ApplyTakeoverAsync(new TakeoverRequest(name, all, Release: true), ct)
            : await offline!.ApplyAsync(offlineTargetIds!, release: true, ct);

        ctx.Result(BuildReport(preview.Previews, applied.Results, preview.Skipped, applied: true, tr), () =>
        {
            foreach (var r in applied.Results)
            {
                if (r.Ok)
                    ctx.Info(ctx.Green("✓ ") + $"{r.Name}: {r.Message(tr)}");
                else
                {
                    ctx.Err.WriteLine(ctx.Red("✗ ") + $"{r.Name}: {r.Message(tr)}");
                    foreach (var (step, i) in r.Guide(tr).Select((g, i) => (g, i))) ctx.Err.WriteLine($"  {i + 1}. {step}");
                }
            }
        });

        return applied.Ok ? ExitCodes.Ok : ExitCodes.Upstream;
    }

    // helpers ----------------------------------------------------------------------------------------

    private static void ThrowSingleFailure(CliContext ctx, TakeoverStepOutcome item, bool tr)
    {
        if (item.ErrorCode == "port_in_use")
            throw new CliException(ExitCodes.Upstream, "port_in_use", item.Message(tr), conflict: item.Conflict);

        if (item.ErrorCode == "not_installed")
            throw new CliException(ExitCodes.NotFound, "not_installed", item.Message(tr));

        var guide = item.Guide(tr);
        var hint = guide.Count > 0 ? string.Join(Environment.NewLine, guide.Select((s, i) => $"  {i + 1}. {s}")) : null;
        var exit = item.ErrorCode == "incompatible" ? ExitCodes.Error : ExitCodes.Upstream;
        throw new CliException(exit, item.ErrorCode ?? "takeover_failed", item.Message(tr), hint);
    }

    private static void PrintPreview(CliContext ctx, IReadOnlyList<TakeoverPreview> previews, bool tr)
    {
        foreach (var p in previews)
        {
            ctx.Info(ctx.Bold(p.Name));
            foreach (var line in p.Changes(tr))
                ctx.Info("  " + line);
        }
    }

    private static JsonObject BuildReport(
        IReadOnlyList<TakeoverPreview> previews,
        IReadOnlyList<TakeoverStepOutcome>? results,
        IReadOnlyList<TakeoverStepOutcome> skipped,
        bool applied,
        bool tr)
    {
        var items = results is not null
            ? results.Select(r => (JsonNode)ToResultJson(r, tr)).ToArray()
            : previews.Select(p => (JsonNode)new JsonObject
            {
                ["engine"] = p.Id,
                ["group"] = p.Group,
                ["name"] = p.Name,
                ["action"] = p.Action,
                ["changed"] = !p.AlreadySatisfied,
                ["will_restart"] = p.WillRestart,
                ["changes_environment"] = p.ChangesEnvironment,
                ["changes"] = new JsonArray(p.Changes(tr).Select(c => (JsonNode)c).ToArray())
            }).ToArray();

        return new JsonObject
        {
            ["ok"] = (results?.All(r => r.Ok || r.Skipped) ?? true) && skipped.All(s => s.ErrorCode != "port_in_use"),
            ["applied"] = applied,
            ["results"] = new JsonArray(items),
            ["skipped"] = new JsonArray(skipped.Select(s => (JsonNode)ToResultJson(s, tr)).ToArray())
        };
    }

    private static JsonObject ToResultJson(TakeoverStepOutcome r, bool tr)
    {
        var o = new JsonObject
        {
            ["engine"] = r.Id,
            ["group"] = r.Group,
            ["name"] = r.Name,
            ["ok"] = r.Ok,
            ["changed"] = r.Changed,
            ["skipped"] = r.Skipped,
            ["changes_environment"] = r.ChangesEnvironment,
            ["message"] = r.Message(tr),
            ["error_code"] = r.ErrorCode
        };
        if (r.Conflict is { } c)
        {
            o["port"] = c.Port;
            o["pid"] = c.Pid;
            o["process"] = c.Process;
            if (!string.IsNullOrWhiteSpace(c.Task)) o["task"] = c.Task;
            if (!string.IsNullOrWhiteSpace(c.Service)) o["service"] = c.Service;
        }
        var guide = r.Guide(tr);
        if (guide.Count > 0) o["guide"] = new JsonArray(guide.Select(g => (JsonNode)g).ToArray());
        return o;
    }

    private static string FormatState(CliContext ctx, TakeoverStatusKind kind) => kind switch
    {
        TakeoverStatusKind.ThroughSolovix => ctx.Green(ctx.L("Solovix üzerinden", "through Solovix")),
        TakeoverStatusKind.Direct => ctx.L("doğrudan", "direct"),
        TakeoverStatusKind.PortInUse => ctx.Red(ctx.L("port dolu", "port in use")),
        TakeoverStatusKind.Incompatible => ctx.Yellow(ctx.L("uyumsuz", "incompatible")),
        _ => ctx.Dim(ctx.L("kurulu değil", "not installed"))
    };

    private static string FormatPorts(TakeoverEngineStatus e)
    {
        if (e.Ports.Count == 0) return "";
        return string.Join(", ", e.Ports.Select(p => p.PublicPort == p.HiddenPort ? p.PublicPort.ToString() : $"{p.PublicPort}->{p.HiddenPort}"));
    }

    private static string FormatDetail(TakeoverEngineStatus e, bool tr)
    {
        if (e.ManualSetup) return tr ? "elle ayarlanmış" : "manual setup";
        return e.Reason(tr) ?? "";
    }
}
