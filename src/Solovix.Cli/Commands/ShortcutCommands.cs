using System.CommandLine;
using System.Text.Json.Nodes;
using Solovix.Core.Config;
using Solovix.Core.Control;

namespace Solovix.Cli.Commands;

/// <summary>Short forms of common settings: policy, gaming, safepark, origin, ignore-port, scan.</summary>
public static class ShortcutCommands
{
    public static IEnumerable<Command> Build(CliContext ctx)
    {
        yield return Policy(ctx);
        yield return Gaming(ctx);
        yield return SafePark(ctx);
        yield return ListCommand(ctx, "origin", "gateway.allowed_origins", ConfigOp.Ops.OriginAdd, ConfigOp.Ops.OriginRemove, isPort: false,
            ctx.L("Gateway'i çağırabilecek tarayıcı kökenleri (CORS).", "Browser origins allowed to call the gateway (CORS)."),
            ctx.L("Köken (ör. http://localhost:3000)", "Origin (e.g. http://localhost:3000)"));
        yield return ListCommand(ctx, "ignore-port", "gateway.ignore_ports", ConfigOp.Ops.IgnorePortAdd, ConfigOp.Ops.IgnorePortRemove, isPort: true,
            ctx.L("Motor taramasının hiç yoklamayacağı portlar.", "Ports engine discovery never probes."),
            ctx.L("Port", "Port"));
        yield return Scan(ctx);
    }

    private static Command Policy(CliContext ctx)
    {
        var cmd = new Command("policy", ctx.L("Kuyruk ve bellek politikası.", "Queue and memory policy."));
        var queue = new Argument<string?>("value") { Description = "fifo | loaded | affinity | smallest", Arity = ArgumentArity.ZeroOrOne };
        queue.CompletionSources.Add("fifo", "loaded", "affinity", "smallest");
        cmd.With(new Command("queue", ctx.L("Kuyruk politikası (boşsa gösterir).", "Queue policy (shows it when empty).")).With(queue)
            .Does(ctx, (pr, ct) => SetOrShowAsync(ctx, "queue.policy", pr.GetValue(queue), ct)));
        var eviction = new Argument<string?>("value") { Description = "unload | park", Arity = ArgumentArity.ZeroOrOne };
        eviction.CompletionSources.Add("unload", "park");
        cmd.With(new Command("eviction", ctx.L("VRAM boşaltma politikası (boşsa gösterir).", "VRAM eviction policy (shows it when empty).")).With(eviction)
            .Does(ctx, (pr, ct) => SetOrShowAsync(ctx, "memory.eviction", pr.GetValue(eviction), ct)));
        return cmd;
    }

    private static Command Gaming(CliContext ctx)
    {
        var cmd = new Command("gaming", ctx.L("Oyun modu: açıkken tüm çıkarım istekleri reddedilir.", "Gaming mode: while on, every inference request is refused."));
        cmd.With(new Command("on", ctx.L("Oyun modunu açar.", "Turn gaming mode on.")).Does(ctx, (_, ct) => SetGamingAsync(ctx, true, ct)));
        cmd.With(new Command("off", ctx.L("Oyun modunu kapatır.", "Turn gaming mode off.")).Does(ctx, (_, ct) => SetGamingAsync(ctx, false, ct)));
        cmd.With(new Command("status", ctx.L("Oyun modu durumu.", "Gaming mode state.")).Does(ctx, (_, ct) => SetOrShowAsync(ctx, "gaming.enabled", null, ct)));
        return cmd;
    }

    private static async Task<int> SetGamingAsync(CliContext ctx, bool on, CancellationToken ct)
    {
        using var client = ctx.CreateClient();
        if (await client.PingAsync(ct))
        {
            await client.SetGamingAsync(on, ct);
            ctx.Result(new JsonObject { ["ok"] = true, ["key"] = "gaming.enabled", ["value"] = on, ["daemon"] = "running" },
                () => ctx.Info(ctx.Green("✓ ") + ctx.L("Oyun modu: ", "Gaming mode: ") + Fmt.Bool(ctx, on)));
            return ExitCodes.Ok;
        }
        return await SetOrShowAsync(ctx, "gaming.enabled", on ? "on" : "off", ct);
    }

    private static Command SafePark(CliContext ctx)
    {
        var cmd = new Command("safepark", ctx.L("Park etmeden önce RAM'i denetler.", "Check RAM before parking a model."));
        cmd.With(new Command("on", ctx.L("Açar.", "Turn on.")).Does(ctx, (_, ct) => SetOrShowAsync(ctx, "memory.safe_parking", "on", ct)));
        cmd.With(new Command("off", ctx.L("Kapatır.", "Turn off.")).Does(ctx, (_, ct) => SetOrShowAsync(ctx, "memory.safe_parking", "off", ct)));
        cmd.With(new Command("status", ctx.L("Durumu gösterir.", "Show the state.")).Does(ctx, (_, ct) => SetOrShowAsync(ctx, "memory.safe_parking", null, ct)));
        return cmd;
    }

    private static Command ListCommand(CliContext ctx, string name, string key, string addOp, string removeOp, bool isPort, string description, string argDescription)
    {
        var cmd = new Command(name, description);
        cmd.With(new Command("list", ctx.L("Listeler.", "List.")).Does(ctx, async (_, ct) =>
        {
            var value = ConfigKeys.Get((await ConfigAccess.ReadAsync(ctx, ct)).View.ToSettings(), key) as JsonArray ?? [];
            ctx.Result(value, () =>
            {
                if (value.Count == 0) ctx.Info(ctx.Dim(ctx.L("(boş)", "(none)")));
                foreach (var v in value) ctx.Out.WriteLine(ConfigCommands.Plain(v));
            });
            return ExitCodes.Ok;
        }));
        foreach (var (verb, op, tr, en) in new[] { ("add", addOp, "Ekler.", "Add."), ("remove", removeOp, "Çıkarır.", "Remove.") })
        {
            var arg = new Argument<string>("value") { Description = argDescription };
            cmd.With(new Command(verb, ctx.L(tr, en)).With(arg).Does(ctx, async (pr, ct) =>
            {
                var raw = pr.GetValue(arg)!;
                ConfigOp configOp;
                if (isPort)
                {
                    if (!int.TryParse(raw, out var port) || port is < 1 or > 65535)
                        throw new CliException(ExitCodes.Usage, "invalid_value", ctx.L($"Geçersiz port: {raw}", $"Invalid port: {raw}"));
                    configOp = new ConfigOp(op, Port: port);
                }
                else
                {
                    configOp = new ConfigOp(op, Value: raw);
                }
                var r = await ConfigAccess.ApplyAsync(ctx, [configOp], ct);
                var value = ConfigKeys.Get(r.Result.Settings.ToSettings(), key);
                ctx.Result(new JsonObject { ["ok"] = true, ["key"] = key, ["value"] = CliJson.Node(value), ["changed"] = r.Result.Changed, ["daemon"] = ConfigAccess.DaemonState(r.Online) },
                    () => ctx.Info(ctx.Green("✓ ") + $"{key} = {ConfigCommands.Plain(value)}"));
                return ExitCodes.Ok;
            }));
        }
        return cmd;
    }

    private static Command Scan(CliContext ctx)
        => new Command("scan", ctx.L("Motorları şimdi yeniden tarar.", "Rescan engines now.")).Does(ctx, async (_, ct) =>
        {
            using var client = await Daemon.RequireAsync(ctx, ct);
            var found = await client.ScanAsync(ct);
            ctx.Result(found, () => Table.Write(ctx, ["ENGINE", "ADDRESS", "STATE", "MODELS"],
                found.Select(b => (IReadOnlyList<string>)[b.Engine, $"{b.Host}:{b.Port}", Fmt.Online(ctx, b.Online), b.Models.Count.ToString()])));
            return ExitCodes.Ok;
        });

    /// <summary>Shows the key when value is null, else sets it.</summary>
    private static async Task<int> SetOrShowAsync(CliContext ctx, string key, string? value, CancellationToken ct)
    {
        if (value is null)
        {
            var current = ConfigKeys.Get((await ConfigAccess.ReadAsync(ctx, ct)).View.ToSettings(), key);
            ctx.Result(new JsonObject { ["key"] = key, ["value"] = CliJson.Node(current) }, () => ctx.Out.WriteLine(ConfigCommands.Plain(current)));
            return ExitCodes.Ok;
        }
        var r = await ConfigAccess.ApplyAsync(ctx, [ConfigOp.Set(key, value)], ct);
        var now = ConfigKeys.Get(r.Result.Settings.ToSettings(), key);
        ctx.Result(new JsonObject { ["ok"] = true, ["key"] = key, ["value"] = CliJson.Node(now), ["changed"] = r.Result.Changed, ["daemon"] = ConfigAccess.DaemonState(r.Online) },
            () => ctx.Info(ctx.Green("✓ ") + $"{key} = {ConfigCommands.Plain(now)}"));
        return ExitCodes.Ok;
    }
}
