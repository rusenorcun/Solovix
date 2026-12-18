using System.Text.Json.Nodes;
using System.CommandLine;
using System.Diagnostics;
using Solovix.Core.Engines;

namespace Solovix.Cli.Commands;

/// <summary>strata list | sync | &lt;anything else&gt; (passed to strata.cmd).</summary>
public static class StrataCommands
{
    public static Command Build(CliContext ctx)
    {
        var cmd = new Command("strata", ctx.L(
            "Strata ön ayarları; diğer argümanlar strata.cmd'ye iletilir (ör. solovix strata monitor).",
            "Strata presets; other arguments go to strata.cmd (e.g. solovix strata monitor)."));

        cmd.With(new Command("list", ctx.L("Bu bilgisayardaki Strata ön ayarları.", "Strata presets on this PC.")).Does(ctx, (_, _) =>
        {
            var root = ctx.StrataRoot ?? StrataPresetLocator.DefaultStrataRoot;
            var presets = StrataPresetLocator.Discover(root).ToList();
            var json = new JsonArray(presets.Select(p => (JsonNode)new JsonObject
            {
                ["preset"] = p.Preset, ["port"] = p.Port, ["model"] = p.ModelName, ["engine_id"] = StrataPresetSync.IdFor(p.Preset), ["file"] = p.FilePath
            }).ToArray());
            ctx.Result(json, () => Table.Write(ctx, ["PRESET", "PORT", "MODEL", "ENGINE ID"],
                presets.Select(p => (IReadOnlyList<string>)[p.Preset, p.Port.ToString(), p.ModelName, StrataPresetSync.IdFor(p.Preset)])));
            return Task.FromResult(ExitCodes.Ok);
        }));

        cmd.With(new Command("sync", ctx.L("Strata ön ayarlarını motor olarak ekler/günceller.", "Add or update Strata presets as engines.")).Does(ctx, async (_, ct) =>
        {
            using var client = await Daemon.RequireAsync(ctx, ct);
            var r = await client.StrataSyncAsync(ct);
            ctx.Result(r, () => ctx.Info(ctx.Green("✓ ") + r.Message));
            return ExitCodes.Ok;
        }));

        // Anything else: hand the raw arguments to strata.cmd.
        var rest = new Argument<string[]>("args") { Description = ctx.L("strata.cmd argümanları", "strata.cmd arguments"), Arity = ArgumentArity.ZeroOrMore };
        cmd.With(rest);
        cmd.TreatUnmatchedTokensAsErrors = false;
        cmd.Does(ctx, async (pr, ct) =>
        {
            var args = (pr.GetValue(rest) ?? []).Concat(pr.UnmatchedTokens).ToArray();
            var exe = FindStrata(ctx);
            if (exe is null)
            {
                throw new CliException(ExitCodes.NotFound, "not_found",
                    ctx.L("strata.cmd bulunamadı (PATH ya da %LOCALAPPDATA%\\Strata\\terminal\\current\\bin).", "strata.cmd not found (PATH or %LOCALAPPDATA%\\Strata\\terminal\\current\\bin)."));
            }
            var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync(ct);
            return p.ExitCode;
        });
        return cmd;
    }

    public static string? FindStrata(CliContext ctx)
    {
        var root = ctx.StrataRoot ?? StrataPresetLocator.DefaultStrataRoot;
        var local = Path.Combine(root, "terminal", "current", "bin", "strata.cmd");
        if (File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var f = Path.Combine(dir.Trim(), "strata.cmd");
                if (File.Exists(f)) return f;
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }
}
