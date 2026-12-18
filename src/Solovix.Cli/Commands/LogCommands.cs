using System.Text.Json.Nodes;
using System.CommandLine;
using Solovix.Core;
using Solovix.Core.Control;
using Solovix.Core.Logging;
using Solovix.Core.Models;

namespace Solovix.Cli.Commands;

/// <summary>logs requests | lifecycle | path — through the daemon, or straight from the log files.</summary>
public static class LogCommands
{
    public static Command Build(CliContext ctx)
    {
        var cmd = new Command("logs", ctx.L("İstek ve yaşam döngüsü günlükleri.", "Request and lifecycle logs."));
        cmd.With(Logs(ctx, "requests", ctx.L("Gateway'den geçen istekler.", "Requests that went through the gateway."),
            (c, q, ct) => c.GetRequestLogsAsync(q, ct),
            (store, q) => LogQueries.Apply(store.GetRecentRequests(5000), q),
            e => e.TimestampUtc,
            (e) => [Fmt.Time(e.TimestampUtc), e.HttpStatus.ToString(), e.Outcome, e.ResolvedModel ?? e.RequestedModel, e.Engine ?? "-", $"{e.DurationMs} ms", e.ClientApp],
            ["TIME", "HTTP", "OUTCOME", "MODEL", "ENGINE", "TOOK", "CLIENT"]));
        cmd.With(Logs(ctx, "lifecycle", ctx.L("Yükleme, boşaltma, park, motor başlatma gibi olaylar.", "Events like load, unload, park, engine start."),
            (c, q, ct) => c.GetLifecycleLogsAsync(q, ct),
            (store, q) => LogQueries.Apply(store.GetRecentLifecycle(5000), q),
            e => e.TimestampUtc,
            (e) => [Fmt.Time(e.TimestampUtc), e.EventType, e.Engine ?? "-", e.Model ?? "-", e.Details],
            ["TIME", "EVENT", "ENGINE", "MODEL", "DETAILS"]));

        cmd.With(new Command("path", ctx.L("Günlük klasörü.", "The log folder.")).Does(ctx, (_, _) =>
        {
            ctx.Result(new JsonObject { ["path"] = ctx.Paths.LogsDirectory }, () => ctx.Out.WriteLine(ctx.Paths.LogsDirectory));
            return Task.FromResult(ExitCodes.Ok);
        }));
        return cmd;
    }

    private static Command Logs<T>(
        CliContext ctx, string name, string description,
        Func<ControlClient, LogQuery, CancellationToken, Task<List<T>>> online,
        Func<LogStore, LogQuery, List<T>> offline,
        Func<T, DateTimeOffset> time,
        Func<T, string[]> row,
        string[] headers)
    {
        var tail = new Option<int>("--tail", "-n") { Description = ctx.L("Son kaç kayıt (varsayılan 50)", "How many recent entries (default 50)"), DefaultValueFactory = _ => 50 };
        var follow = new Option<bool>("--follow", "-f") { Description = ctx.L("Yeni kayıtları izle (Ctrl+C ile çık).", "Keep printing new entries (Ctrl+C to stop).") };
        var filter = new Option<string?>("--filter") { Description = ctx.L("Metin içeren kayıtlar (model, motor, istemci ...)", "Entries containing text (model, engine, client ...)") };
        var outcome = new Option<string?>("--outcome") { Description = ctx.L("Sonuç/olay türü (ör. error, gaming_mode_on)", "Outcome / event type (e.g. error, gaming_mode_on)") };

        return new Command(name, description).With(tail, follow, filter, outcome).Does(ctx, async (pr, ct) =>
        {
            var q = new LogQuery(pr.GetValue(tail), null, pr.GetValue(filter), pr.GetValue(outcome));
            var doFollow = pr.GetValue(follow);
            using var client = ctx.CreateClient();
            var isOnline = await client.PingAsync(ct);
            var store = isOnline ? null : new LogStore(ctx.Paths.LogsDirectory, retentionDays: 0);

            var items = isOnline ? await online(client, q, ct) : offline(store!, q);
            if (!doFollow)
            {
                ctx.Result(items, () => Table.Write(ctx, headers, items.Select(e => (IReadOnlyList<string>)row(e))));
                return ExitCodes.Ok;
            }

            // Follow: JSON lines in --json mode, one aligned line per entry otherwise.
            void Print(IEnumerable<T> batch)
            {
                foreach (var e in batch)
                {
                    ctx.Out.WriteLine(ctx.Json ? CoreJson.Serialize(e, ControlJson.Options) : string.Join("  ", row(e)));
                }
                ctx.Out.Flush();
            }

            if (!isOnline) throw Daemon.NotRunning(ctx);
            Print(items);
            var since = items.Count > 0 ? time(items[^1]) : DateTimeOffset.UtcNow;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    var next = await online(client, q with { Tail = 0, Since = since }, ct);
                    if (next.Count == 0) continue;
                    Print(next);
                    since = time(next[^1]);
                }
            }
            catch (OperationCanceledException)
            {
            }
            return ExitCodes.Ok;
        });
    }
}
