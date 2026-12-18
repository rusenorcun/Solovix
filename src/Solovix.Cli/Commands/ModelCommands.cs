using System.CommandLine;
using System.CommandLine.Completions;
using Solovix.Core.Control;
using Solovix.Core.Engines;

namespace Solovix.Cli.Commands;

/// <summary>
/// models list | loaded | load | unload | park, and the top-level shortcuts list (ls) | ps (loaded) | load | unload | park.
/// The shortcuts are the same commands under a shorter name; every model argument accepts a short name.
/// </summary>
public static class ModelCommands
{
    public static Command Build(CliContext ctx)
    {
        var cmd = new Command("models", ctx.L("Modelleri listeler, yükler, boşaltır, RAM'e park eder.", "List, load, unload and park models."));
        // `solovix models` alone lists them, like `solovix list`.
        var list = ModelList(ctx, "list");
        cmd.Action = list.Action;
        cmd.With(
            list,
            Loaded(ctx, "loaded"),
            Load(ctx),
            Unload(ctx),
            Park(ctx));
        return cmd;
    }

    /// <summary>Top-level shortcuts for the everyday LLM commands.</summary>
    public static IEnumerable<Command> Shortcuts(CliContext ctx)
    {
        yield return ProviderList(ctx);
        var ps = Loaded(ctx, "ps");
        ps.Aliases.Add("loaded");
        yield return ps;
        yield return Load(ctx);
        yield return Unload(ctx);
        yield return Park(ctx);
    }

    // list

    private static Option<string?> ProviderOption(CliContext ctx)
    {
        var o = new Option<string?>("--provider", "-p")
        {
            Description = ctx.L("Yalnızca bu sağlayıcı (ollama, strata, lmstudio…; önek yeter, ör. oll).",
                "Only this provider (ollama, strata, lmstudio…; a prefix is enough, e.g. oll).")
        };
        o.CompletionSources.Add(_ => LiveProviders(ctx));
        return o;
    }

    private static Command ModelList(CliContext ctx, string name)
    {
        var refresh = new Option<bool>("--refresh") { Description = ctx.L("Motorları yeniden tara.", "Rescan engines first.") };
        var provider = ProviderOption(ctx);
        return new Command(name, ctx.L("Tüm motorlardaki modeller (gateway'e gönderilecek id'ler).", "Models of all engines (the ids to send to the gateway)."))
            .With(refresh, provider)
            .Does(ctx, async (pr, ct) =>
            {
                using var client = await Daemon.RequireAsync(ctx, ct);
                var models = await client.GetModelsAsync(pr.GetValue(refresh), ct);
                if (pr.GetValue(provider) is { Length: > 0 } p)
                {
                    var keys = await ResolveProvidersAsync(ctx, client, p, ct);
                    models = models.Where(m => keys.Contains(ProviderGroups.Key(m.Engine))).ToList();
                }
                WriteModels(ctx, models);
                return ExitCodes.Ok;
            });
    }

    private static void WriteModels(CliContext ctx, IReadOnlyList<ModelDto> models)
        => ctx.Result(models, () => Table.Write(ctx, ["ID", "ENGINE", "PORT", "STATE", "SIZE"],
            models.Select(m => (IReadOnlyList<string>)[m.Id, m.Engine, m.Port.ToString(), Fmt.Online(ctx, m.Online), Fmt.Mb(m.SizeMb)])));

    public sealed record ProviderRow(string Provider, string Name, int Engines, int EnginesOnline, int Models, string State);

    /// <summary>Providers grouped like the GUI's Engines page: engines (servers), models and state per provider.</summary>
    public static IReadOnlyList<ProviderRow> Group(IReadOnlyList<EngineDto> engines) => engines
        .GroupBy(e => ProviderGroups.Key(e.Type))
        .OrderBy(g => ProviderGroups.Order(g.Key))
        .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
        .Select(g =>
        {
            var online = g.Count(e => e.Online);
            var total = g.Count();
            var state = online == total ? "online" : online == 0 ? "offline" : "partial";
            return new ProviderRow(g.Key, ProviderGroups.DisplayName(g.Key), total, online, g.Sum(e => e.Models.Count), state);
        })
        .ToList();

    private static Command ProviderList(CliContext ctx)
    {
        var provider = ProviderOption(ctx);
        var cmd = new Command("list", ctx.L(
            "Bulunan sağlayıcılar (motor ve model sayısı, durum); -p ile o sağlayıcının modelleri.",
            "Providers found (engine and model counts, state); with -p, that provider's models."));
        cmd.Aliases.Add("ls");
        return cmd.With(provider).Does(ctx, async (pr, ct) =>
        {
            using var client = await Daemon.RequireAsync(ctx, ct);
            if (pr.GetValue(provider) is { Length: > 0 } p)
            {
                var keys = await ResolveProvidersAsync(ctx, client, p, ct);
                var models = (await client.GetModelsAsync(false, ct)).Where(m => keys.Contains(ProviderGroups.Key(m.Engine))).ToList();
                WriteModels(ctx, models);
                return ExitCodes.Ok;
            }
            var rows = Group(await client.GetEnginesAsync(ct));
            ctx.Result(rows, () =>
            {
                if (rows.Count == 0)
                {
                    ctx.Info(ctx.L("Motor bulunamadı. Yeniden taramak için: solovix scan", "No engines found. To rescan: solovix scan"));
                    return;
                }
                Table.Write(ctx, [ctx.L("SAĞLAYICI", "PROVIDER"), ctx.L("MOTOR", "ENGINES"), ctx.L("MODEL", "MODELS"), ctx.L("DURUM", "STATE")],
                    rows.Select(r => (IReadOnlyList<string>)[r.Provider, $"{r.EnginesOnline}/{r.Engines}", r.Models.ToString(), State(ctx, r.State)]));
            });
            return ExitCodes.Ok;
        });
    }

    private static string State(CliContext ctx, string state) => state switch
    {
        "online" => ctx.Green("online"),
        "offline" => ctx.Red("offline"),
        _ => ctx.Yellow(ctx.L("kısmi", "partial"))
    };

    /// <summary>The provider keys a -p value names (exit 4 when none, 2 when several).</summary>
    private static async Task<HashSet<string>> ResolveProvidersAsync(CliContext ctx, ControlClient client, string query, CancellationToken ct)
    {
        var present = (await client.GetEnginesAsync(ct)).Select(e => ProviderGroups.Key(e.Type)).Distinct().OrderBy(ProviderGroups.Order).ToList();
        var hits = ProviderGroups.Match(query, present);
        if (hits.Count == 1) return new HashSet<string>(hits, StringComparer.OrdinalIgnoreCase);
        if (hits.Count == 0)
        {
            throw new CliException(ExitCodes.NotFound, "not_found",
                ctx.L($"'{query}' adında bir sağlayıcı yok.", $"No provider '{query}'."),
                ctx.L($"Bulunanlar: {string.Join(", ", present)}", $"Found: {string.Join(", ", present)}"), present);
        }
        throw new CliException(ExitCodes.Usage, "ambiguous_provider",
            ctx.L($"'{query}' birden çok sağlayıcıya uyuyor:", $"'{query}' matches more than one provider:"),
            ctx.L("Daha uzun bir ad yazın.", "Type more of the name."), hits);
    }

    // loaded / load / unload / park

    private static Command Loaded(CliContext ctx, string name)
        => new Command(name, ctx.L("VRAM'de ya da RAM'de park edilmiş modeller.", "Models in VRAM or parked in RAM.")).Does(ctx, async (_, ct) =>
        {
            using var client = await Daemon.RequireAsync(ctx, ct);
            var loaded = await client.GetLoadedAsync(ct);
            ctx.Result(loaded, () => Table.Write(ctx, ["MODEL", "ENGINE", "PORT", "WHERE", "VRAM"],
                loaded.Select(l => (IReadOnlyList<string>)[l.Model, l.Engine, l.Port.ToString(), Fmt.Where(l.Residency), Fmt.Mb(l.VramMb)])));
            return ExitCodes.Ok;
        });

    private static Argument<T> ModelArgument<T>(CliContext ctx)
    {
        var a = new Argument<T>("model")
        {
            Description = ctx.L("Model id ya da bir parçası (ör. \"gpt-oss:20b (ollama)\" veya qwen4)",
                "Model id or part of it (e.g. \"gpt-oss:20b (ollama)\" or qwen4)")
        };
        a.CompletionSources.Add(_ => LiveModels(ctx));
        return a;
    }

    private static Command Load(CliContext ctx)
        => Action(ctx, "load", ctx.L("Modeli şimdi yükler (kuyruk ve VRAM kurallarıyla).", "Load a model now (through the queue and VRAM rules)."),
            loadedFirst: false, (c, m, ct) => c.LoadAsync(m, ct), "Loaded ", m => $"Yüklendi: {m}");

    private static Command Park(CliContext ctx)
        => Action(ctx, "park", ctx.L("Modeli VRAM'den RAM'e park eder (Ollama).", "Park a model from VRAM in RAM (Ollama)."),
            loadedFirst: true, (c, m, ct) => c.ParkAsync(m, ct), "Parked ", m => $"RAM'e park edildi: {m}");

    private static Command Unload(CliContext ctx)
    {
        var model = ModelArgument<string?>(ctx);
        model.Arity = ArgumentArity.ZeroOrOne;
        var all = new Option<bool>("--all") { Description = ctx.L("Yüklü tüm modelleri boşalt.", "Unload every loaded model.") };
        var yes = new Option<bool>("--yes", "-y") { Description = ctx.L("Onay sorma.", "Do not ask.") };
        return new Command("unload", ctx.L("Modeli VRAM'den boşaltır.", "Unload a model from VRAM.")).With(model, all, yes).Does(ctx, async (pr, ct) =>
        {
            var name = pr.GetValue(model);
            var everything = pr.GetValue(all);
            if (everything == !string.IsNullOrWhiteSpace(name))
            {
                throw new CliException(ExitCodes.Usage, "usage", ctx.L("Bir model ya da --all verin.", "Give a model or --all."));
            }
            using var client = await Daemon.RequireAsync(ctx, ct);
            if (everything && !ctx.Confirm(pr.GetValue(yes), ctx.L("Yüklü tüm modeller boşaltılsın mı?", "Unload every loaded model?"))) return ExitCodes.Error;
            var r = everything
                ? await client.UnloadAllAsync(ct)
                : await client.UnloadAsync(await ResolveModelAsync(ctx, client, name!, loadedFirst: true, ct), ct);
            Print(ctx, r, r.Message switch
            {
                "Nothing was loaded." => "Yüklü model yok.",
                { } m when m.StartsWith("Unloaded: ", StringComparison.Ordinal) => "Boşaltıldı: " + m["Unloaded: ".Length..],
                _ => null
            });
            return ExitCodes.Ok;
        });
    }

    /// <param name="okPrefix">How the daemon's English success message starts; then <paramref name="okTr"/> is shown in Turkish.</param>
    private static Command Action(CliContext ctx, string name, string description, bool loadedFirst,
        Func<ControlClient, string, CancellationToken, Task<OkResult>> call, string okPrefix, Func<string, string> okTr)
    {
        var model = ModelArgument<string>(ctx);
        return new Command(name, description).With(model).Does(ctx, async (pr, ct) =>
        {
            using var client = await Daemon.RequireAsync(ctx, ct);
            var id = await ResolveModelAsync(ctx, client, pr.GetValue(model)!, loadedFirst, ct);
            var r = await call(client, id, ct);
            Print(ctx, r, r.Message?.StartsWith(okPrefix, StringComparison.Ordinal) == true ? okTr(id) : null);
            return ExitCodes.Ok;
        });
    }

    /// <summary>
    /// The model id a short name stands for. unload/park look among the loaded models first (that is what
    /// they act on), then among all models. No match passes the name through, so the daemon's own lookup and
    /// its not-found answer (exit 4) stay as they were; several matches stop with exit 2 and the candidates.
    /// </summary>
    public static async Task<string> ResolveModelAsync(CliContext ctx, ControlClient client, string query, bool loadedFirst, CancellationToken ct)
    {
        if (loadedFirst)
        {
            var loaded = await client.GetLoadedAsync(ct);
            var inMemory = Resolve(ctx, query, loaded.Select(l => new ModelName(l.Id, l.Model)));
            if (inMemory is not null) return inMemory;
        }
        var all = await client.GetModelsAsync(false, ct);
        return Resolve(ctx, query, all.Select(m => new ModelName(m.Id, m.RawId))) ?? query;
    }

    private static string? Resolve(CliContext ctx, string query, IEnumerable<ModelName> models)
    {
        var match = ModelNameResolver.Resolve(query, models);
        if (match.Kind == ModelMatchKind.Ambiguous)
        {
            throw new CliException(ExitCodes.Usage, "ambiguous_model",
                ctx.L($"'{query}' birden çok modele uyuyor; hiçbir şey yapılmadı:", $"'{query}' matches more than one model; nothing was done:"),
                ctx.L("Tam id'yi ya da daha uzun bir parçasını yazın.", "Give the full id or more of it."), match.Candidates);
        }
        if (match.Id is not null && match.Kind is not ModelMatchKind.Exact && !ctx.Json && !ctx.Quiet)
        {
            ctx.Err.WriteLine(ctx.Dim($"→ {match.Id}"));
        }
        return match.Id;
    }

    /// <summary>The daemon's messages are English; known success messages are shown in Turkish when the CLI is.</summary>
    private static void Print(CliContext ctx, OkResult r, string? turkish)
        => ctx.Result(r, () => ctx.Info(ctx.Green("✓ ") + (ctx.Lang == "tr" && turkish is not null ? turkish : r.Message)));

    // live completions

    private static IEnumerable<CompletionItem> LiveModels(CliContext ctx)
        => Live(ctx, async (c, ct) => (await c.GetModelsAsync(false, ct)).Select(m => m.Id));

    private static IEnumerable<CompletionItem> LiveProviders(CliContext ctx)
        => Live(ctx, async (c, ct) => (await c.GetEnginesAsync(ct)).Select(e => ProviderGroups.Key(e.Type)).Distinct().OrderBy(ProviderGroups.Order));

    /// <summary>Asks the running daemon for completion values; nothing when it is not running or slow.</summary>
    private static IEnumerable<CompletionItem> Live(CliContext ctx, Func<ControlClient, CancellationToken, Task<IEnumerable<string>>> query)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var client = ctx.CreateClient();
            return Task.Run(async () => await client.PingAsync(cts.Token) ? (await query(client, cts.Token)).ToList() : [])
                .GetAwaiter().GetResult()
                .Select(v => new CompletionItem(v.Contains(' ') ? $"\"{v}\"" : v))
                .ToList();
        }
        catch
        {
            return [];
        }
    }
}
