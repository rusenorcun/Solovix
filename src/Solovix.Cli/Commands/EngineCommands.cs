using System.Text.Json.Nodes;
using System.CommandLine;
using System.CommandLine.Parsing;
using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Models;

namespace Solovix.Cli.Commands;

/// <summary>engine list | show | add | edit | remove | enable | disable | test | start | stop</summary>
public static class EngineCommands
{
    private sealed class EngineOptions
    {
        public required Option<string> Type, Host, Name, Models, Cmd, Args, Cwd, Service;
        public required Option<int?> Port, StartupTimeout;
        public required Option<long?> SizeMb;
        public required Option<bool?> AutoStart, Restore, Enabled;

        public Symbol[] All => [Type, Host, Port, Name, Models, SizeMb, AutoStart, Cmd, Args, Cwd, Service, StartupTimeout, Restore, Enabled];

        /// <summary>Copies only the options the user gave onto the document.</summary>
        public void ApplyTo(ParseResult pr, EngineDocument d)
        {
            bool Has(Option o) => pr.GetResult(o) is not null;
            if (Has(Type)) d.Type = pr.GetValue(Type)!;
            if (Has(Host)) d.Host = pr.GetValue(Host)!;
            if (Has(Port)) d.Port = pr.GetValue(Port) ?? d.Port;
            if (Has(Name)) d.Name = pr.GetValue(Name)!;
            if (Has(Models)) d.Models = (pr.GetValue(Models) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (Has(SizeMb)) d.EstimatedSizeMb = pr.GetValue(SizeMb);
            if (Has(AutoStart)) d.AutoStart = pr.GetValue(AutoStart) ?? true;
            if (Has(Cmd)) d.StartCommand = pr.GetValue(Cmd)!;
            if (Has(Args)) d.StartArguments = pr.GetValue(Args)!;
            if (Has(Cwd)) d.WorkingDirectory = pr.GetValue(Cwd)!;
            if (Has(Service))
            {
                d.ServiceName = pr.GetValue(Service)!;
                d.StartMode = string.IsNullOrWhiteSpace(d.ServiceName) ? EngineStartMode.Process : EngineStartMode.WindowsService;
            }
            if (Has(StartupTimeout)) d.StartupTimeoutSec = pr.GetValue(StartupTimeout) ?? d.StartupTimeoutSec;
            if (Has(Restore)) d.RestoreAfterRequest = pr.GetValue(Restore) ?? true;
            if (Has(Enabled)) d.Enabled = pr.GetValue(Enabled) ?? true;
        }
    }

    private static EngineOptions Options(CliContext ctx) => new()
    {
        Type = new("--type") { Description = "ollama | strata | lmstudio | llamacpp | vllm | openai" },
        Host = new("--host") { Description = ctx.L("Adres (varsayılan 127.0.0.1)", "Address (default 127.0.0.1)") },
        Port = new("--port") { Description = ctx.L("Port", "Port") },
        Name = new("--name") { Description = ctx.L("Görünen ad", "Display name") },
        Models = new("--models") { Description = ctx.L("Virgülle ayrılmış model adları (motor kapalıyken listelenir)", "Comma separated model names (listed while the engine is off)") },
        SizeMb = new("--size-mb") { Description = ctx.L("Tahmini model boyutu (MB)", "Estimated model size (MB)") },
        AutoStart = new("--auto-start") { Description = ctx.L("İstek gelince motoru başlat", "Start the engine when a request needs it"), Arity = ArgumentArity.ZeroOrOne },
        Cmd = new("--cmd") { Description = ctx.L("Başlatma komutu", "Start command") },
        Args = new("--args") { Description = ctx.L("Başlatma argümanları", "Start arguments") },
        Cwd = new("--cwd") { Description = ctx.L("Çalışma klasörü", "Working directory") },
        Service = new("--service") { Description = ctx.L("Windows servis adı (komut yerine)", "Windows service name (instead of a command)") },
        StartupTimeout = new("--startup-timeout") { Description = ctx.L("Başlama için beklenecek saniye", "Seconds to wait for start-up") },
        Restore = new("--restore") { Description = ctx.L("İstekten sonra motoru eski haline getir", "Restore the engine's state after the request"), Arity = ArgumentArity.ZeroOrOne },
        Enabled = new("--enabled") { Description = ctx.L("Etkin", "Enabled"), Arity = ArgumentArity.ZeroOrOne }
    };

    public static Command Build(CliContext ctx)
    {
        var cmd = new Command("engine", ctx.L("Motorları (Ollama, Strata, llama.cpp ...) yönetir.", "Manage engines (Ollama, Strata, llama.cpp ...)."));

        cmd.With(new Command("list", ctx.L("Elle eklenen ve bulunan motorlar.", "Added and discovered engines.")).Does(ctx, async (_, ct) =>
        {
            using var client = ctx.CreateClient();
            List<EngineDto> engines;
            if (await client.PingAsync(ct))
            {
                engines = await client.GetEnginesAsync(ct);
            }
            else
            {
                var view = (await ConfigAccess.ReadAsync(ctx, ct)).View;
                engines = view.Engines.Select(kv => new EngineDto(kv.Key, kv.Value.Name, kv.Value.Type, kv.Value.Host, kv.Value.Port, true,
                    kv.Value.Enabled, false, false, kv.Value.AutoStart, kv.Value.Models)).ToList();
            }
            ctx.Result(engines, () => Table.Write(ctx, ["ID", "TYPE", "ADDRESS", "STATE", "AUTO", "MODELS"],
                engines.Select(e => (IReadOnlyList<string>)[e.Id, e.Type, $"{e.Host}:{e.Port}",
                    !e.Enabled ? ctx.Dim(ctx.L("kapalı", "disabled")) : Fmt.Online(ctx, e.Online),
                    e.AutoStart ? ctx.L("evet", "yes") : "-", string.Join(", ", e.Models)])));
            return ExitCodes.Ok;
        }));

        var showId = IdArg(ctx);
        cmd.With(new Command("show", ctx.L("Bir motorun ayar dosyasını gösterir.", "Show an engine's config file.")).With(showId).Does(ctx, async (pr, ct) =>
        {
            var id = pr.GetValue(showId)!;
            var view = (await ConfigAccess.ReadAsync(ctx, ct)).View;
            if (!view.Engines.TryGetValue(id, out var doc))
                throw new CliException(ExitCodes.NotFound, "not_found", ctx.L($"'{id}' adlı motor yok.", $"No engine with id '{id}'."));
            ctx.Result(new JsonObject { ["id"] = id, ["file"] = ctx.Paths.EngineFile(id), ["engine"] = CliJson.Node(doc) }, () =>
            {
                ctx.Out.WriteLine(ctx.Dim(ctx.Paths.EngineFile(id)));
                ctx.Out.Write(ConfigFileStore.Serialize(doc));
            });
            return ExitCodes.Ok;
        }));

        var addId = IdArg(ctx);
        var addOpts = Options(ctx);
        cmd.With(new Command("add", ctx.L("Yeni motor ekler (dosya: engines\\<id>.json).", "Add an engine (file: engines\\<id>.json).")).With(addId).With(addOpts.All).Does(ctx, async (pr, ct) =>
        {
            var id = pr.GetValue(addId)!;
            var view = (await ConfigAccess.ReadAsync(ctx, ct)).View;
            if (view.Engines.ContainsKey(id))
                throw new CliException(ExitCodes.Usage, "exists", ctx.L($"'{id}' zaten var; değiştirmek için: solovix engine edit {id}", $"'{id}' already exists; to change it: solovix engine edit {id}"));
            if (pr.GetResult(addOpts.Port) is null)
                throw new CliException(ExitCodes.Usage, "usage", ctx.L("--port gerekli.", "--port is required."));
            var doc = new EngineDocument { Name = id, Type = "openai" };
            addOpts.ApplyTo(pr, doc);
            return await WriteAsync(ctx, [new ConfigOp(ConfigOp.Ops.EngineUpsert, Id: id, Engine: doc)], id, ctx.L("eklendi", "added"), ct);
        }));

        var editId = IdArg(ctx);
        var editOpts = Options(ctx);
        cmd.With(new Command("edit", ctx.L("Motorun yalnızca verilen alanlarını değiştirir.", "Change only the given fields of an engine.")).With(editId).With(editOpts.All).Does(ctx, async (pr, ct) =>
        {
            var id = pr.GetValue(editId)!;
            var view = (await ConfigAccess.ReadAsync(ctx, ct)).View;
            if (!view.Engines.TryGetValue(id, out var doc))
                throw new CliException(ExitCodes.NotFound, "not_found", ctx.L($"'{id}' adlı motor yok.", $"No engine with id '{id}'."));
            editOpts.ApplyTo(pr, doc);
            return await WriteAsync(ctx, [new ConfigOp(ConfigOp.Ops.EngineUpsert, Id: id, Engine: doc)], id, ctx.L("güncellendi", "updated"), ct);
        }));

        var rmId = IdArg(ctx);
        var yes = new Option<bool>("--yes", "-y") { Description = ctx.L("Onay sorma.", "Do not ask.") };
        cmd.With(new Command("remove", ctx.L("Motoru ve dosyasını siler.", "Delete an engine and its file.")).With(rmId, yes).Does(ctx, async (pr, ct) =>
        {
            var id = pr.GetValue(rmId)!;
            if (!ctx.Confirm(pr.GetValue(yes), ctx.L($"'{id}' silinsin mi?", $"Delete '{id}'?"))) return ExitCodes.Error;
            return await WriteAsync(ctx, [new ConfigOp(ConfigOp.Ops.EngineRemove, Id: id)], id, ctx.L("silindi", "removed"), ct);
        }));

        foreach (var (name, op, tr, en) in new[]
                 {
                     ("enable", ConfigOp.Ops.EngineEnable, "Motoru etkinleştirir.", "Enable an engine."),
                     ("disable", ConfigOp.Ops.EngineDisable, "Motoru devre dışı bırakır.", "Disable an engine.")
                 })
        {
            var id = IdArg(ctx);
            cmd.With(new Command(name, ctx.L(tr, en)).With(id).Does(ctx, async (pr, ct) =>
                await WriteAsync(ctx, [new ConfigOp(op, Id: pr.GetValue(id))], pr.GetValue(id)!, name, ct)));
        }

        foreach (var (name, tr, en) in new[]
                 {
                     ("test", "Motorun yanıt verip vermediğini dener.", "Check that the engine answers."),
                     ("start", "Motoru şimdi başlatır (başlatma komutuyla).", "Start the engine now (with its start command)."),
                     ("stop", "Solovix'in başlattığı motoru durdurur.", "Stop an engine Solovix started.")
                 })
        {
            var id = IdArg(ctx);
            cmd.With(new Command(name, ctx.L(tr, en)).With(id).Does(ctx, async (pr, ct) =>
            {
                using var client = await Daemon.RequireAsync(ctx, ct);
                var r = await client.EngineActionAsync(pr.GetValue(id)!, name, ct);
                ctx.Result(r, () => ctx.Info(ctx.Green("✓ ") + r.Message));
                return ExitCodes.Ok;
            }));
        }
        return cmd;
    }

    private static Argument<string> IdArg(CliContext ctx)
        => new("id") { Description = ctx.L("Motor id (dosya adı) ya da bulunan motor için motor:port", "Engine id (file name), or engine:port for a discovered one") };

    private static async Task<int> WriteAsync(CliContext ctx, List<ConfigOp> ops, string id, string verb, CancellationToken ct)
    {
        var r = await ConfigAccess.ApplyAsync(ctx, ops, ct);
        ctx.Result(new JsonObject { ["ok"] = true, ["id"] = id, ["changed"] = r.Result.Changed, ["daemon"] = ConfigAccess.DaemonState(r.Online), ["file"] = ctx.Paths.EngineFile(id) },
            () => ctx.Info(ctx.Green("✓ ") + $"{id}: {verb}" + (r.Online ? "" : ctx.Dim(ctx.L(" (servis çalışmıyor; değişiklik dosyaya kaydedildi)", " (service not running; change saved to file)")))));
        return ExitCodes.Ok;
    }
}
