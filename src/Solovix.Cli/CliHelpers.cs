using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Models;

namespace Solovix.Cli;

public static class Table
{
    /// <summary>Plain aligned columns (no box drawing, so output stays copy/paste friendly).</summary>
    public static void Write(CliContext ctx, IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
    {
        var all = rows.ToList();
        var widths = headers.Select((h, i) => Math.Max(h.Length, all.Count == 0 ? 0 : all.Max(r => i < r.Count ? Visible(r[i]) : 0))).ToArray();
        ctx.Out.WriteLine(ctx.Bold(string.Join("  ", headers.Select((h, i) => h.PadRight(widths[i]))).TrimEnd()));
        foreach (var r in all)
        {
            ctx.Out.WriteLine(string.Join("  ", r.Select((c, i) => c + new string(' ', Math.Max(0, widths[i] - Visible(c))))).TrimEnd());
        }
        if (all.Count == 0) ctx.Out.WriteLine(ctx.Dim(ctx.L("(boş)", "(none)")));
    }

    /// <summary>Width on screen: colour codes (ESC[...m) take no room.</summary>
    public static int Visible(string text)
    {
        var n = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\u001b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                i += 2;
                while (i < text.Length && text[i] != 'm') i++;
                continue;
            }
            n++;
        }
        return n;
    }
}

/// <summary>Reads and changes settings through the daemon when it runs, else straight in the files.</summary>
public static class ConfigAccess
{
    public sealed record ReadResult(ConfigView View, bool Online);
    public sealed record WriteResult(ConfigOpsResult Result, bool Online);

    public static async Task<ReadResult> ReadAsync(CliContext ctx, CancellationToken ct)
    {
        using var client = ctx.CreateClient();
        if (await client.PingAsync(ct)) return new ReadResult(await client.GetConfigAsync(ct), true);
        using var store = new SettingsStore(ctx.Paths);
        return new ReadResult(ConfigView.From(store.Current, store.Errors, ctx.Paths), false);
    }

    public static async Task<WriteResult> ApplyAsync(CliContext ctx, IReadOnlyList<ConfigOp> ops, CancellationToken ct)
    {
        using var client = ctx.CreateClient();
        if (await client.PingAsync(ct)) return new WriteResult(await client.ApplyOpsAsync(ops, ct), true);

        using var store = new SettingsStore(ctx.Paths);
        var before = store.Current;
        var next = before.Clone();
        foreach (var op in ops) ConfigOps.Apply(next, op);
        var changed = ConfigOps.Diff(before, next).Count > 0;
        if (changed || !File.Exists(ctx.Paths.ConfigFile)) store.Update(next);
        return new WriteResult(new ConfigOpsResult(changed, ConfigView.From(store.Current, store.Errors, ctx.Paths)), false);
    }

    public static string DaemonState(bool online) => online ? "running" : "offline";
}

public static class Daemon
{
    /// <summary>A client to a running daemon, or exit code 3 with the `solovix start` hint.</summary>
    public static async Task<ControlClient> RequireAsync(CliContext ctx, CancellationToken ct)
    {
        var client = ctx.CreateClient();
        if (await client.PingAsync(ct)) return client;
        client.Dispose();
        throw NotRunning(ctx);
    }

    public static CliException NotRunning(CliContext ctx)
    {
        // The pipe exists but we could not talk to it: the daemon runs, usually as administrator.
        using var client = ctx.CreateClient();
        if (ControlClient.PipeExists(client.PipeName))
            return new(ExitCodes.DaemonNotRunning, "daemon_unreachable",
                ctx.L("Solovix arka plan servisi çalışıyor ama bu terminal ona erişemiyor (servis yönetici olarak başlatılmış).",
                      "The Solovix daemon is running but this terminal cannot reach it (it was started as administrator)."),
                ctx.L("Solovix'i tepsiden kapatıp normal başlatın ya da yönetici terminali kullanın.",
                      "Exit Solovix from the tray and start it normally, or use an administrator terminal."));

        return new(ExitCodes.DaemonNotRunning, "daemon_not_running",
            ctx.L("Solovix arka plan servisi çalışmıyor.", "The Solovix daemon is not running."),
            ctx.L("Başlatmak için: solovix start", "Start it with: solovix start"));
    }

    public static async Task<DaemonLauncher.LaunchResult> StartAsync(CliContext ctx, CancellationToken ct)
    {
        if (ctx.StartDaemonOverride is not null) return await ctx.StartDaemonOverride(ctx, ct);
        var exe = SolovixLayout.Find(SolovixLayout.DaemonExeName, ctx.BinDirectory);
        if (exe is null)
        {
            return new DaemonLauncher.LaunchResult(false, false, null,
                ctx.L($"{SolovixLayout.DaemonExeName} bulunamadı ({ctx.BinDirectory}).", $"{SolovixLayout.DaemonExeName} not found ({ctx.BinDirectory})."));
        }
        var args = ctx.Paths.DataDirectory.Equals(ConfigPaths.DefaultDataDirectory, StringComparison.OrdinalIgnoreCase) && ctx.PipeName == ControlPipe.DefaultName
            ? null
            : $"--data-dir \"{ctx.Paths.DataDirectory}\" --run-dir \"{ctx.Paths.RunDirectory}\" --pipe {ctx.PipeName}";
        return await DaemonLauncher.EnsureRunningAsync(exe, ctx.PipeName, ctx.StartTimeout, args, ct);
    }
}

public static class Fmt
{
    public static string Mb(double? mb) => mb is null ? "-" : mb >= 1024 ? $"{mb / 1024:0.0} GB" : $"{mb:0} MB";

    /// <summary>Where a loaded model sits: VRAM or RAM (parked).</summary>
    public static string Where(string residency) => residency == "ram_parked" ? "RAM" : "VRAM";

    public static string Bool(CliContext ctx, bool v) => v ? ctx.Green(ctx.L("açık", "on")) : ctx.Dim(ctx.L("kapalı", "off"));

    public static string Online(CliContext ctx, bool v) => v ? ctx.Green("online") : ctx.Red("offline");

    public static string Time(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    public static AppSettings Settings(ConfigView v) => v.ToSettings();
}
