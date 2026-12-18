using System.CommandLine;
using System.Text.Json.Nodes;
using Solovix.Core.Connections;
using Solovix.Core.Control;

namespace Solovix.Cli.Commands;

/// <summary>
/// connect [tool] [--model m] [--all] · connect reset &lt;tool&gt; · connect guide [tool] · disconnect &lt;tool&gt;|--all —
/// points coding tools at the gateway by editing their own settings files (logic in Core's ClientConnections).
/// </summary>
public static class ConnectCommands
{
    public static IEnumerable<Command> Build(CliContext ctx)
    {
        yield return Connect(ctx);
        yield return Disconnect(ctx);
    }

    private static Option<bool> Yes(CliContext ctx) => new("--yes", "-y") { Description = ctx.L("Sormadan uygula", "Apply without asking") };
    private static Option<bool> DryRun(CliContext ctx) => new("--dry-run") { Description = ctx.L("Yalnızca ne değişeceğini göster", "Only show what would change") };
    private static Option<bool> All(CliContext ctx) => new("--all") { Description = ctx.L("Kurulu tüm araçlar", "Every installed tool") };

    private static Argument<string?> ToolArg(CliContext ctx)
    {
        var arg = new Argument<string?>("tool") { Description = ctx.L("Araç (kısa ad yeter: claude, codex, vscode…)", "Tool (a short name is enough: claude, codex, vscode…)"), Arity = ArgumentArity.ZeroOrOne };
        arg.CompletionSources.Add(ClientConnections.Tools.Select(t => t.Id).ToArray());
        return arg;
    }

    private static Command Connect(CliContext ctx)
    {
        var tool = ToolArg(ctx);
        var model = new Option<string>("--model", "-m") { Description = ctx.L("Model (kısa ad yeter)", "Model (a short name is enough)") };
        var yes = Yes(ctx);
        var dry = DryRun(ctx);
        var all = All(ctx);
        var cmd = new Command("connect", ctx.L(
            "Kodlama araçlarını Solovix'e bağlar. Argümansız: araçlar ve durumları.",
            "Points coding tools at Solovix. No argument: the tools and their state.")).With(tool, model, yes, dry, all);
        cmd.Does(ctx, async (pr, ct) =>
        {
            var name = pr.GetValue(tool);
            if (name is null && !pr.GetValue(all)) return await ListAsync(ctx, ct);
            return await RunAsync(ctx, ClientAction.Connect, name, pr.GetValue(all), pr.GetValue(model), pr.GetValue(yes), pr.GetValue(dry), ct);
        });

        var resetTool = new Argument<string>("tool") { Description = ctx.L("Araç", "Tool") };
        resetTool.CompletionSources.Add(ClientConnections.Tools.Where(t => t.CanReset).Select(t => t.Id).ToArray());
        var resetYes = Yes(ctx);
        var resetDry = DryRun(ctx);
        cmd.With(new Command("reset", ctx.L(
            "Aracın adres, model ve sağlayıcı ayarlarını siler; araç kendi varsayılanına döner.",
            "Removes the tool's address, model and provider overrides; it goes back to its own defaults.")).With(resetTool, resetYes, resetDry)
            .Does(ctx, (pr, ct) => RunAsync(ctx, ClientAction.Reset, pr.GetValue(resetTool), false, null, pr.GetValue(resetYes), pr.GetValue(resetDry), ct)));

        var guideTool = new Argument<string?>("tool") { Description = ctx.L("Araç", "Tool"), Arity = ArgumentArity.ZeroOrOne };
        guideTool.CompletionSources.Add(ClientGuides.All.Select(g => g.Id).ToArray());
        cmd.With(new Command("guide", ctx.L("Elle bağlanan araçlar için adımlar.", "Steps for tools you connect by hand.")).With(guideTool)
            .Does(ctx, (pr, ct) => GuideAsync(ctx, pr.GetValue(guideTool), ct)));
        return cmd;
    }

    private static Command Disconnect(CliContext ctx)
    {
        var tool = ToolArg(ctx);
        var yes = Yes(ctx);
        var dry = DryRun(ctx);
        var all = All(ctx);
        return new Command("disconnect", ctx.L(
            "Solovix'in eklediği ayarları kaldırır, önceki değerleri geri koyar.",
            "Removes what Solovix added and puts the previous values back.")).With(tool, yes, dry, all)
            .Does(ctx, (pr, ct) =>
            {
                if (pr.GetValue(tool) is null && !pr.GetValue(all))
                    throw new CliException(ExitCodes.Usage, "usage", ctx.L("Bir araç ya da --all verin.", "Give a tool or --all."));
                return RunAsync(ctx, ClientAction.Disconnect, pr.GetValue(tool), pr.GetValue(all), null, pr.GetValue(yes), pr.GetValue(dry), ct);
            });
    }

    // list / guide

    private static async Task<int> ListAsync(CliContext ctx, CancellationToken ct)
    {
        var port = await PortAsync(ctx, ct);
        var conn = Create(ctx);
        var rows = conn.StatusAll(port);
        ctx.Result(new JsonObject
        {
            ["port"] = port,
            ["tools"] = new JsonArray(rows.Select(s => (JsonNode)new JsonObject
            {
                ["id"] = s.Tool.Id, ["name"] = s.Tool.Name, ["state"] = StateKey(s.State), ["file"] = s.File,
                ["running"] = s.Running, ["error"] = s.Error, ["needs_model"] = s.Tool.NeedsModel, ["can_reset"] = s.Tool.CanReset
            }).ToArray()),
            ["guides"] = new JsonArray(ClientGuides.All.Select(g => (JsonNode)new JsonObject { ["id"] = g.Id, ["name"] = g.Name }).ToArray())
        }, () =>
        {
            Table.Write(ctx, ["TOOL", "NAME", "STATE", "FILE"], rows.Select(s => (IReadOnlyList<string>)
                [s.Tool.Id, s.Tool.Name, s.Error is not null && s.State != ClientState.NotInstalled ? ctx.Red(ctx.L("okunamadı", "unreadable")) : StateText(ctx, s.State), s.State == ClientState.NotInstalled ? "" : s.File]));
            foreach (var s in rows.Where(s => s.Error is not null && s.State != ClientState.NotInstalled)) ctx.Err.WriteLine(ctx.Dim($"{s.Tool.Id}: {s.Error}"));
            ctx.Info("");
            ctx.Info(ctx.L("Elle bağlanan: ", "Connected by hand: ") + string.Join(", ", ClientGuides.All.Select(g => g.Id)) + ctx.Dim(ctx.L("  (solovix connect guide <araç>)", "  (solovix connect guide <tool>)")));
        });
        return ExitCodes.Ok;
    }

    private static async Task<int> GuideAsync(CliContext ctx, string? id, CancellationToken ct)
    {
        var port = await PortAsync(ctx, ct);
        var guides = id is null ? ClientGuides.All : ClientGuides.All.Where(g => g.Id.StartsWith(id.ToLowerInvariant(), StringComparison.Ordinal)).ToList();
        if (guides.Count == 0)
            throw new CliException(ExitCodes.NotFound, "not_found", ctx.L($"Rehber yok: {id}", $"No guide: {id}"), null, ClientGuides.All.Select(g => g.Id).ToList());
        var url = $"http://127.0.0.1:{port}/v1";
        var model = GatewayModels.ConfigNames(await ModelsAsync(ctx, ct)).FirstOrDefault();
        var modelText = model ?? ctx.L(ClientGuides.ModelFormatTr, ClientGuides.ModelFormatEn);
        ctx.Result(new JsonArray(guides.Select(g => (JsonNode)new JsonObject
        {
            ["id"] = g.Id, ["name"] = g.Name,
            ["steps"] = new JsonArray((ctx.Lang == "tr" ? g.StepsTr : g.StepsEn).Select(s => (JsonNode)s).ToArray()),
            ["note"] = ctx.Lang == "tr" ? g.NoteTr : g.NoteEn,
            ["base_url"] = g.Address == GuideAddress.OpenAi ? url : null,
            ["api_key"] = ClientGuides.ApiKey,
            ["model"] = model ?? ClientGuides.ModelFormatEn
        }).ToArray()), () =>
        {
            foreach (var g in guides)
            {
                ctx.Out.WriteLine(ctx.Bold(g.Name));
                var steps = ctx.Lang == "tr" ? g.StepsTr : g.StepsEn;
                for (var i = 0; i < steps.Length; i++) ctx.Out.WriteLine($"  {i + 1}. {steps[i]}");
                if (g.Address == GuideAddress.OpenAi) ctx.Out.WriteLine($"     URL: {url}");
                ctx.Out.WriteLine($"     API key: {ClientGuides.ApiKey}");
                ctx.Out.WriteLine($"     Model: {modelText}");
                if ((ctx.Lang == "tr" ? g.NoteTr : g.NoteEn) is { } note) ctx.Out.WriteLine(ctx.Dim("     " + note));
                ctx.Out.WriteLine("");
            }
        });
        return ExitCodes.Ok;
    }

    // connect / disconnect / reset

    private static async Task<int> RunAsync(CliContext ctx, ClientAction action, string? name, bool all, string? modelQuery, bool yes, bool dryRun, CancellationToken ct)
    {
        var port = await PortAsync(ctx, ct);
        var conn = Create(ctx);
        var tools = all
            ? conn.StatusAll(port).Where(s => s.State != ClientState.NotInstalled && (action == ClientAction.Connect || s.State != ClientState.NotConnected)).Select(s => s.Tool).ToList()
            : [FindTool(ctx, name!)];
        if (!all && !tools[0].IsInstalled(conn.Clients))
            throw new CliException(ExitCodes.NotFound, "not_installed", ctx.L($"{tools[0].Name} bu bilgisayarda bulunamadı.", $"{tools[0].Name} was not found on this computer."));

        var models = action == ClientAction.Connect ? await ModelsAsync(ctx, ct) : [];
        var plans = new List<ClientPlan>();
        var skipped = new JsonArray();
        foreach (var tool in tools)
        {
            try
            {
                var gw = new GatewayTarget(port, GatewayModels.ConfigNames(models), action == ClientAction.Connect ? ChooseModel(ctx, tool, modelQuery, models, all) : null, GatewayModels.Engines(models));
                plans.Add(conn.Plan(tool, action, gw));
            }
            catch (Exception e) when (all && e is ClientConfigException or CliException)
            {
                skipped.Add((JsonNode)new JsonObject { ["tool"] = tool.Id, ["reason"] = e.Message });
                if (!ctx.Json) ctx.Err.WriteLine(ctx.Yellow($"{tool.Id}: ") + e.Message);
            }
            catch (ClientConfigException e)
            {
                throw new CliException(ExitCodes.Error, "client_config", $"{tool.Name}: {e.Message}", ctx.L("Dosyaya hiçbir şey yazılmadı.", "Nothing was written to the file."));
            }
        }

        var pending = plans.Where(p => p.HasChanges).ToList();
        if (!ctx.Json) Preview(ctx, plans);
        if (dryRun || pending.Count == 0)
        {
            if (ctx.Json) ctx.WriteJson(Report(plans, null, skipped, applied: false));
            else if (pending.Count == 0) ctx.Info(ctx.L("Uygulanacak değişiklik yok.", "No changes to apply."));
            return ExitCodes.Ok;
        }

        if (!yes)
        {
            if (ctx.Json || !ctx.IsInteractiveInput)
                throw new CliException(ExitCodes.Usage, "confirmation_required",
                    ctx.L("Uygulamak için --yes, yalnızca görmek için --dry-run verin.", "Pass --yes to apply, or --dry-run to only look."));
            var question = action == ClientAction.Reset
                ? ctx.L("Araç kendi varsayılanına dönecek. Devam?", "The tool goes back to its own defaults. Continue?")
                : ctx.L("Uygulansın mı?", "Apply?");
            ctx.Out.Write($"{question} [y/N] ");
            if (ctx.In.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes" or "e" or "evet")) return ExitCodes.Ok;
        }

        var backups = new Dictionary<string, string?>();
        foreach (var plan in pending)
        {
            try
            {
                backups[plan.Tool.Id] = conn.Apply(plan);
            }
            catch (Exception e) when (e is ClientConfigException or IOException or UnauthorizedAccessException)
            {
                throw new CliException(ExitCodes.Error, "client_config", $"{plan.Tool.Name}: {e.Message}");
            }
        }

        ctx.Result(Report(plans, backups, skipped, applied: true), () =>
        {
            foreach (var plan in pending)
            {
                ctx.Info(ctx.Green("✓ ") + plan.Tool.Name + ": " + Verb(ctx, action) + (backups[plan.Tool.Id] is { } b ? ctx.Dim(ctx.L($"  (yedek: {b})", $"  (backup: {b})")) : ""));
                if (plan.Running)
                    ctx.Info(ctx.Yellow("  ⚠ ") + ctx.L($"{plan.Tool.Name} çalışıyor; değişikliklerin geçerli olması için yeniden başlatılması gerekir.", $"{plan.Tool.Name} is running; restart it for the changes to take effect."));
            }
        });
        return ExitCodes.Ok;
    }

    private static void Preview(CliContext ctx, IEnumerable<ClientPlan> plans)
    {
        foreach (var plan in plans)
        {
            ctx.Info(ctx.Bold(plan.Tool.Name) + ctx.Dim("  " + plan.File));
            if (!plan.HasChanges) ctx.Info(ctx.Dim(ctx.L("  değişiklik yok", "  no change")));
            foreach (var c in plan.Edit.Changes)
                ctx.Info($"  {c.Key}: {c.Old ?? ctx.Dim(ctx.L("(yok)", "(none)"))} → {c.New ?? ctx.Red(ctx.L("(silinir)", "(removed)"))}");
        }
    }

    private static JsonObject Report(List<ClientPlan> plans, Dictionary<string, string?>? backups, JsonArray skipped, bool applied) => new()
    {
        ["ok"] = true,
        ["applied"] = applied,
        ["results"] = new JsonArray(plans.Select(p => (JsonNode)new JsonObject
        {
            ["tool"] = p.Tool.Id,
            ["action"] = p.Action.ToString().ToLowerInvariant(),
            ["file"] = p.File,
            ["changed"] = p.HasChanges,
            ["changes"] = new JsonArray(p.Edit.Changes.Select(c => (JsonNode)new JsonObject { ["key"] = c.Key, ["old"] = c.Old, ["new"] = c.New }).ToArray()),
            ["backup"] = backups?.GetValueOrDefault(p.Tool.Id),
            ["running"] = p.Running
        }).ToArray()),
        ["skipped"] = skipped
    };

    // helpers

    private static ClientConnections Create(CliContext ctx) => new(ctx.Clients, ctx.Paths);

    /// <summary>The running gateway's port, else the configured one.</summary>
    private static async Task<int> PortAsync(CliContext ctx, CancellationToken ct)
    {
        using var client = ctx.CreateClient();
        if (await client.PingAsync(ct) && (await client.GetStatusAsync(ct)).Gateway.Port is > 0 and var port) return port;
        return (await ConfigAccess.ReadAsync(ctx, ct)).View.ToSettings().Port;
    }

    private static ClientTool FindTool(CliContext ctx, string name)
    {
        var (tool, candidates) = ClientConnections.Find(name);
        if (tool is not null) return tool;
        if (candidates.Count > 1)
            throw new CliException(ExitCodes.Usage, "ambiguous_tool", ctx.L($"'{name}' birden çok araca uyuyor:", $"'{name}' matches more than one tool:"), null, candidates);
        var guide = ClientGuides.All.FirstOrDefault(g => g.Id.StartsWith(name.ToLowerInvariant(), StringComparison.Ordinal));
        throw new CliException(ExitCodes.NotFound, "not_found", ctx.L($"Bilinmeyen araç: {name}", $"Unknown tool: {name}"),
            guide is not null ? ctx.L($"{guide.Name} elle bağlanır: solovix connect guide {guide.Id}", $"{guide.Name} is connected by hand: solovix connect guide {guide.Id}") : null,
            ClientConnections.Tools.Select(t => t.Id).ToList());
    }

    /// <summary>The daemon's model list (the same models /v1/models lists); empty when it is not running.</summary>
    private static async Task<IReadOnlyList<ModelName>> ModelsAsync(CliContext ctx, CancellationToken ct)
    {
        using var client = ctx.CreateClient();
        if (!await client.PingAsync(ct)) return [];
        return (await client.GetModelsAsync(false, ct)).Select(m => new ModelName(m.Id, m.RawId, m.Engine)).ToList();
    }

    /// <summary>--model resolved against the list; without it the only model, or (for tools that need one) an error listing the choices.</summary>
    private static string? ChooseModel(CliContext ctx, ClientTool tool, string? query, IReadOnlyList<ModelName> models, bool all)
    {
        var normalized = models.Select(m => m with { Id = GatewayModels.ConfigName(m) }).ToList();
        if (query is not null)
        {
            if (normalized.Count == 0) return query; // daemon not running: take the name as typed
            var match = ModelNameResolver.Resolve(query, normalized);
            if (match.Kind == ModelMatchKind.Ambiguous)
                throw new CliException(ExitCodes.Usage, "ambiguous_model", ctx.L($"'{query}' birden çok modele uyuyor:", $"'{query}' matches more than one model:"), null, match.Candidates);
            if (match.Id is null)
                throw new CliException(ExitCodes.NotFound, "model_not_found", ctx.L($"Model bulunamadı: {query}", $"Model not found: {query}"), null, normalized.Select(m => m.Id).Distinct(StringComparer.Ordinal).ToList());
            return match.Id;
        }
        if (!tool.NeedsModel) return null;
        if (normalized.Count == 1) return normalized[0].Id;
        if (normalized.Count == 0)
            throw new CliException(ExitCodes.DaemonNotRunning, "no_models", ctx.L("Model listesi alınamadı; Solovix çalışıyor mu? Ya da --model verin.", "Could not get the model list; is Solovix running? Or pass --model."));
        throw new CliException(ExitCodes.Usage, "model_required", ctx.L($"{tool.Name} için --model gerekli:", $"{tool.Name} needs --model:"), null, normalized.Select(m => m.Id).Distinct(StringComparer.Ordinal).ToList());
    }

    private static string StateKey(ClientState s) => s switch
    {
        ClientState.NotInstalled => "not_installed",
        ClientState.NotConnected => "not_connected",
        ClientState.Connected => "connected",
        _ => "other_address"
    };

    private static string StateText(CliContext ctx, ClientState s) => s switch
    {
        ClientState.NotInstalled => ctx.Dim(ctx.L("kurulu değil", "not installed")),
        ClientState.NotConnected => ctx.L("bağlı değil", "not connected"),
        ClientState.Connected => ctx.Green(ctx.L("Solovix'e bağlı", "connected to Solovix")),
        _ => ctx.Yellow(ctx.L("başka adrese bağlı", "points elsewhere"))
    };

    private static string Verb(CliContext ctx, ClientAction a) => a switch
    {
        ClientAction.Connect => ctx.L("bağlandı", "connected"),
        ClientAction.Disconnect => ctx.L("bağlantı kaldırıldı", "disconnected"),
        _ => ctx.L("sıfırlandı", "reset")
    };
}
