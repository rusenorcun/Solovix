using System.Text.Json.Nodes;
using System.CommandLine;
using System.CommandLine.Parsing;
using Solovix.Cli.Commands;
using Solovix.Core.Config;
using Solovix.Core.Control;

namespace Solovix.Cli;

public static class CliApp
{
    public static readonly Option<bool> JsonOption = new("--json") { Description = "Machine-readable JSON output / JSON çıktı", Recursive = true };
    public static readonly Option<bool> QuietOption = new("--quiet", "-q") { Description = "Only data, no messages / Yalnızca veri", Recursive = true };
    public static readonly Option<bool> NoColorOption = new("--no-color") { Description = "No ANSI colors / Renksiz", Recursive = true };
    public static readonly Option<string> LangOption = new("--lang") { Description = "tr | en", Recursive = true };

    /// <summary>Runs one command line (args without the program name). Never throws; returns the exit code.</summary>
    public static async Task<int> RunAsync(string[] args, CliContext ctx, CancellationToken ct = default)
    {
        ctx.Lang = ResolveLanguage(args, ctx);
        var root = BuildTree(ctx);
        var pr = root.Parse(args);
        ctx.Json = pr.GetValue(JsonOption);
        ctx.Quiet = pr.GetValue(QuietOption);
        ctx.NoColor = pr.GetValue(NoColorOption);

        if (args.Length == 0)
        {
            return ctx.IsTty && ctx.TuiRunner is not null
                ? await Guard(ctx, () => ctx.TuiRunner(ctx, ct))
                : await Guard(ctx, () => ServiceCommands.StatusAsync(ctx, ct));
        }

        if (pr.Errors.Count > 0)
        {
            var msg = string.Join(Environment.NewLine, pr.Errors.Select(e => e.Message));
            WriteError(ctx, new CliException(ExitCodes.Usage, "usage", msg, ctx.L("Yardım için: solovix --help", "See: solovix --help")));
            return ExitCodes.Usage;
        }

        var config = new InvocationConfiguration { Output = ctx.Out, Error = ctx.Err, EnableDefaultExceptionHandler = false };
        try
        {
            return await pr.InvokeAsync(config, ct);
        }
        catch (Exception ex)
        {
            return Fail(ctx, ex);
        }
    }

    public static string ResolveLanguage(string[] args, CliContext ctx)
    {
        var i = Array.FindIndex(args, a => a.Equals("--lang", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < args.Length && args[i + 1].ToLowerInvariant() is "tr" or "en") return args[i + 1].ToLowerInvariant();
        var eq = args.FirstOrDefault(a => a.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase));
        if (eq is not null && eq[7..].ToLowerInvariant() is "tr" or "en") return eq[7..].ToLowerInvariant();
        try
        {
            if (File.Exists(ctx.Paths.ConfigFile)) return new ConfigFileStore(ctx.Paths).Load().Settings.Language;
        }
        catch
        {
        }
        return System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "tr" ? "tr" : "en";
    }

    public static RootCommand BuildTree(CliContext ctx)
    {
        var root = new RootCommand(ctx.L(
            "Solovix: yerel LLM yönlendiricisi ve VRAM koordinatörü. Argümansız `solovix` terminal arayüzünü açar.",
            "Solovix: local LLM router and VRAM coordinator. `solovix` with no arguments opens the terminal UI."));
        root.Options.Add(JsonOption);
        root.Options.Add(QuietOption);
        root.Options.Add(NoColorOption);
        root.Options.Add(LangOption);

        foreach (var c in ServiceCommands.Build(ctx)) root.Subcommands.Add(c);
        root.Subcommands.Add(ModelCommands.Build(ctx));
        foreach (var c in ModelCommands.Shortcuts(ctx)) root.Subcommands.Add(c);
        root.Subcommands.Add(EngineCommands.Build(ctx));
        root.Subcommands.Add(PinCommands.Build(ctx));
        root.Subcommands.Add(ConfigCommands.Build(ctx));
        foreach (var c in ShortcutCommands.Build(ctx)) root.Subcommands.Add(c);
        root.Subcommands.Add(LogCommands.Build(ctx));
        root.Subcommands.Add(StrataCommands.Build(ctx));
        foreach (var c in ConnectCommands.Build(ctx)) root.Subcommands.Add(c);
        foreach (var c in TakeoverCommands.Build(ctx)) root.Subcommands.Add(c);
        foreach (var c in OtherCommands.Build(ctx, root)) root.Subcommands.Add(c);
        return root;
    }

    /// <summary>Every user-visible command path, e.g. "models unload" (hidden commands excluded).</summary>
    public static IEnumerable<string> CommandPaths(Command cmd, string prefix = "")
    {
        foreach (var sub in cmd.Subcommands.Where(s => !s.Hidden))
        {
            var path = (prefix + " " + sub.Name).Trim();
            yield return path;
            foreach (var p in CommandPaths(sub, path)) yield return p;
        }
    }

    /// <summary>Wraps a command body: maps failures to exit codes and error output.</summary>
    public static async Task<int> Guard(CliContext ctx, Func<Task<int>> body)
    {
        try
        {
            return await body();
        }
        catch (Exception ex)
        {
            return Fail(ctx, ex);
        }
    }

    private static int Fail(CliContext ctx, Exception ex)
    {
        var cli = ex switch
        {
            CliException c => c,
            DaemonNotRunningException => Daemon.NotRunning(ctx),
            ControlException c => new CliException(MapCode(c.Code, c.Status), c.Code, c.Message, candidates: c.Candidates),
            ConfigOpException c => new CliException(MapCode(c.Code, 0), c.Code, c.Message),
            OperationCanceledException => new CliException(ExitCodes.Error, "cancelled", ctx.L("İptal edildi.", "Cancelled.")),
            HttpRequestException h => new CliException(ExitCodes.Upstream, "upstream_error", h.Message),
            _ => new CliException(ExitCodes.Error, "error", ex.Message)
        };
        WriteError(ctx, cli);
        return cli.ExitCode;
    }

    public static int MapCode(string code, int status) => code switch
    {
        "not_found" => ExitCodes.NotFound,
        "invalid_value" or "invalid_op" or "usage" or "confirmation_required" or "ambiguous_engine" => ExitCodes.Usage,
        "upstream_error" or "port_in_use" or "takeover_failed" => ExitCodes.Upstream,
        "daemon_not_running" => ExitCodes.DaemonNotRunning,
        "config_invalid" => ExitCodes.ConfigInvalid,
        _ => status switch
        {
            404 => ExitCodes.NotFound,
            400 => ExitCodes.Usage,
            502 or 504 => ExitCodes.Upstream,
            _ => ExitCodes.Error
        }
    };

    private static void WriteError(CliContext ctx, CliException e)
    {
        if (ctx.Json)
        {
            var errObj = new JsonObject
            {
                ["code"] = e.Code,
                ["message"] = e.Message,
                ["hint"] = e.Hint,
                ["candidates"] = CliJson.Node(e.Candidates)
            };
            var root = new JsonObject
            {
                ["ok"] = false,
                ["exit_code"] = e.ExitCode,
                ["error"] = errObj
            };
            if (e.Conflict is { } c)
            {
                root["port"] = c.Port;
                root["pid"] = c.Pid;
                root["process"] = c.Process;
                errObj["port"] = c.Port;
                errObj["pid"] = c.Pid;
                errObj["process"] = c.Process;
                if (!string.IsNullOrWhiteSpace(c.Task))
                {
                    root["task"] = c.Task;
                    errObj["task"] = c.Task;
                }
                if (!string.IsNullOrWhiteSpace(c.Service))
                {
                    root["service"] = c.Service;
                    errObj["service"] = c.Service;
                }
            }
            ctx.WriteJson(root);
            return;
        }
        ctx.Err.WriteLine(ctx.Red(ctx.L("hata: ", "error: ")) + e.Message);
        if (e.Candidates is { Count: > 0 } list)
        {
            foreach (var c in list) ctx.Err.WriteLine("  " + c);
        }
        if (e.Hint is not null) ctx.Err.WriteLine(ctx.Dim(e.Hint));
    }
}

public static class CommandExtensions
{
    /// <summary>Sets the action with Solovix's error handling and exit codes.</summary>
    public static Command Does(this Command cmd, CliContext ctx, Func<ParseResult, CancellationToken, Task<int>> body)
    {
        cmd.SetAction((pr, ct) => CliApp.Guard(ctx, () => body(pr, ct)));
        return cmd;
    }

    public static Command With(this Command cmd, params Symbol[] symbols)
    {
        foreach (var s in symbols)
        {
            switch (s)
            {
                case Option o: cmd.Options.Add(o); break;
                case Argument a: cmd.Arguments.Add(a); break;
                case Command c: cmd.Subcommands.Add(c); break;
            }
        }
        return cmd;
    }
}
