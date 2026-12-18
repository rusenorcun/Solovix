using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Takeover;

namespace Solovix.Cli;

public static class ExitCodes
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int Usage = 2;
    public const int DaemonNotRunning = 3;
    public const int NotFound = 4;
    public const int Upstream = 5;
    public const int ConfigInvalid = 6;
}

/// <summary>A failure a command reports with a specific exit code.</summary>
public sealed class CliException(
    int exitCode,
    string code,
    string message,
    string? hint = null,
    IReadOnlyList<string>? candidates = null,
    PortConflictInfo? conflict = null) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
    public string Code { get; } = code;
    public string? Hint { get; } = hint;

    /// <summary>What the input could have meant (ambiguous model or provider names).</summary>
    public IReadOnlyList<string>? Candidates { get; } = candidates;

    /// <summary>Populated for port_in_use so --json includes port, pid, process and optional task/service.</summary>
    public PortConflictInfo? Conflict { get; } = conflict;
}

/// <summary>Everything a command needs from the outside world; tests swap the parts that touch the machine.</summary>
public sealed class CliContext
{
    public TextWriter Out { get; set; } = Console.Out;
    public TextWriter Err { get; set; } = Console.Error;
    public TextReader In { get; set; } = Console.In;

    public ConfigPaths Paths { get; init; } = ConfigPaths.Default;
    public string PipeName { get; init; } = ControlPipe.DefaultName;
    public IRunKeyStore RunKey { get; init; } = new RegistryRunKeyStore();
    public IScheduledTaskStore Tasks { get; init; } = new SchtasksStore();
    public IUserPathStore UserPath { get; init; } = new RegistryUserPathStore();

    /// <summary>Folder of solovix.exe (and solovix-daemon.exe).</summary>
    public string BinDirectory { get; init; } = AppContext.BaseDirectory.TrimEnd('\\');

    public string HomeDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Where `connect` looks for the tools' settings (tests use a temporary home).</summary>
    public Solovix.Core.Connections.ClientPaths Clients { get; init; } = Solovix.Core.Connections.ClientPaths.FromEnvironment();
    public string? StrataRoot { get; init; } = Solovix.Core.Engines.StrataPresetLocator.DefaultStrataRoot;
    public ITakeoverSystem? TakeoverSystem { get; init; }

    /// <summary>stdout is a console (not redirected): colors, prompts, live views and the TUI are allowed.</summary>
    public bool IsTty { get; init; } = !Console.IsOutputRedirected;
    public bool IsInteractiveInput { get; init; } = !Console.IsInputRedirected;

    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Replaces spawning solovix-daemon.exe (tests run the daemon in-process).</summary>
    public Func<CliContext, CancellationToken, Task<DaemonLauncher.LaunchResult>>? StartDaemonOverride { get; init; }

    /// <summary>Opens the terminal UI for `solovix` with no arguments (null: print status instead).</summary>
    public Func<CliContext, CancellationToken, Task<int>>? TuiRunner { get; set; }

    // Set from the global options of each invocation.
    public bool Json { get; set; }
    public bool Quiet { get; set; }
    public bool NoColor { get; set; }
    public string Lang { get; set; } = "en";

    public bool Color => IsTty && !NoColor && !Json && Environment.GetEnvironmentVariable("NO_COLOR") is null;

    public ControlClient CreateClient() => new(PipeName);

    /// <summary>A copy that writes to <paramref name="output"/> and never prompts (TUI command line).</summary>
    public CliContext ForCapture(TextWriter output) => new()
    {
        Out = output,
        Err = output,
        In = new StringReader(""),
        Paths = Paths,
        PipeName = PipeName,
        RunKey = RunKey,
        Tasks = Tasks,
        UserPath = UserPath,
        BinDirectory = BinDirectory,
        HomeDirectory = HomeDirectory,
        Clients = Clients,
        StrataRoot = StrataRoot,
        TakeoverSystem = TakeoverSystem,
        IsTty = false,
        IsInteractiveInput = false,
        StartTimeout = StartTimeout,
        StartDaemonOverride = StartDaemonOverride,
        Lang = Lang
    };

    public string L(string tr, string en) => Lang == "tr" ? tr : en;

    public void WriteJson(object? value) => Out.WriteLine(CliJson.Serialize(value));

    /// <summary>Writes the JSON shape in --json mode, otherwise runs the human formatter.</summary>
    public void Result(object? json, Action human)
    {
        if (Json) WriteJson(json);
        else human();
    }

    public void Info(string text)
    {
        if (!Json && !Quiet) Out.WriteLine(text);
    }

    public string Paint(string text, string ansi) => Color ? $"\u001b[{ansi}m{text}\u001b[0m" : text;
    public string Green(string t) => Paint(t, "32");
    public string Red(string t) => Paint(t, "31");
    public string Yellow(string t) => Paint(t, "33");
    public string Dim(string t) => Paint(t, "2");
    public string Bold(string t) => Paint(t, "1");

    /// <summary>Asks before a destructive action; in --json or non-interactive mode only --yes counts.</summary>
    public bool Confirm(bool yes, string question)
    {
        if (yes) return true;
        if (Json || !IsInteractiveInput)
        {
            throw new CliException(ExitCodes.Usage, "confirmation_required",
                L("Bu işlem geri alınamaz; etkileşimsiz/--json modunda --yes gerekir.", "This cannot be undone; pass --yes in non-interactive/--json mode."));
        }
        Out.Write($"{question} [y/N] ");
        var answer = In.ReadLine()?.Trim().ToLowerInvariant();
        return answer is "y" or "yes" or "e" or "evet";
    }

    /// <summary>The real context; SOLOVIX_DATA_DIR, SOLOVIX_RUN_DIR and SOLOVIX_PIPE point it elsewhere (tests, portable use).</summary>
    public static CliContext CreateDefault()
    {
        var data = Environment.GetEnvironmentVariable("SOLOVIX_DATA_DIR");
        var run = Environment.GetEnvironmentVariable("SOLOVIX_RUN_DIR");
        var pipe = Environment.GetEnvironmentVariable("SOLOVIX_PIPE");
        return new CliContext
        {
            Paths = string.IsNullOrWhiteSpace(data) && string.IsNullOrWhiteSpace(run)
                ? ConfigPaths.Default
                : new ConfigPaths(string.IsNullOrWhiteSpace(data) ? ConfigPaths.DefaultDataDirectory : data, string.IsNullOrWhiteSpace(run) ? null : run),
            PipeName = string.IsNullOrWhiteSpace(pipe) ? ControlPipe.DefaultName : pipe
        };
    }
}
