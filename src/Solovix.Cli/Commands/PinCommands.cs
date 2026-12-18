using System.Text.Json.Nodes;
using System.CommandLine;
using Solovix.Core.Config;
using Solovix.Core.Control;

namespace Solovix.Cli.Commands;

/// <summary>pin list | add | remove | enable | disable — fixed ports that forward to one engine.</summary>
public static class PinCommands
{
    public static Command Build(CliContext ctx)
    {
        var cmd = new Command("pin", ctx.L("Sabit portları yönetir (ör. 8082 → Strata 18082).", "Manage pinned ports (e.g. 8082 → Strata 18082)."));

        cmd.With(new Command("list", ctx.L("Sabit portlar ve dinleme durumu.", "Pinned ports and whether they listen.")).Does(ctx, async (_, ct) =>
        {
            using var client = ctx.CreateClient();
            List<PinDto> pins;
            if (await client.PingAsync(ct))
            {
                pins = await client.GetPinsAsync(ct);
            }
            else
            {
                var view = (await ConfigAccess.ReadAsync(ctx, ct)).View;
                pins = view.Pins.Pins.Select(p => new PinDto(p.Name, p.Port, $"{p.TargetHost}:{p.TargetPort}", p.Enabled, false, null)).ToList();
            }
            ctx.Result(pins, () => Table.Write(ctx, ["PORT", "TARGET", "NAME", "ENABLED", "LISTENING"],
                pins.Select(p => (IReadOnlyList<string>)[p.Port.ToString(), p.Target, p.Name, Fmt.Bool(ctx, p.Enabled),
                    p.Error is not null ? ctx.Red(p.Error) : p.Listening ? ctx.Green(ctx.L("evet", "yes")) : ctx.Dim(ctx.L("hayır", "no"))])));
            return ExitCodes.Ok;
        }));

        var port = PortArg(ctx);
        var target = new Argument<string>("target") { Description = ctx.L("Hedef host:port (ör. 127.0.0.1:18082)", "Target host:port (e.g. 127.0.0.1:18082)") };
        var name = new Option<string>("--name") { Description = ctx.L("Görünen ad", "Display name") };
        cmd.With(new Command("add", ctx.L("Sabit port ekler.", "Add a pinned port.")).With(port, target, name).Does(ctx, async (pr, ct) =>
            await WriteAsync(ctx, ConfigOp.PinAdd(pr.GetValue(port), pr.GetValue(target)!, pr.GetValue(name)), pr.GetValue(port), ctx.L("eklendi", "added"), ct)));

        foreach (var (verb, op, tr, en) in new[]
                 {
                     ("remove", ConfigOp.Ops.PinRemove, "Sabit portu siler.", "Remove a pinned port."),
                     ("enable", ConfigOp.Ops.PinEnable, "Sabit portu açar.", "Enable a pinned port."),
                     ("disable", ConfigOp.Ops.PinDisable, "Sabit portu kapatır.", "Disable a pinned port.")
                 })
        {
            var p = PortArg(ctx);
            cmd.With(new Command(verb, ctx.L(tr, en)).With(p).Does(ctx, async (pr, ct) =>
                await WriteAsync(ctx, new ConfigOp(op, Port: pr.GetValue(p)), pr.GetValue(p), verb, ct)));
        }
        return cmd;
    }

    private static Argument<int> PortArg(CliContext ctx) => new("port") { Description = ctx.L("Dinlenecek port", "Port to listen on") };

    private static async Task<int> WriteAsync(CliContext ctx, ConfigOp op, int port, string verb, CancellationToken ct)
    {
        var r = await ConfigAccess.ApplyAsync(ctx, [op], ct);
        ctx.Result(new JsonObject { ["ok"] = true, ["port"] = port, ["changed"] = r.Result.Changed, ["daemon"] = ConfigAccess.DaemonState(r.Online) },
            () => ctx.Info(ctx.Green("✓ ") + $"{port}: {verb}" + (r.Online ? "" : ctx.Dim(ctx.L(" (servis çalışmıyor; değişiklik dosyaya kaydedildi)", " (service not running; change saved to file)")))));
        return ExitCodes.Ok;
    }
}
