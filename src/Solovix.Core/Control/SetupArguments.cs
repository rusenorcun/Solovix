using System.IO;

namespace Solovix.Core.Control;

/// <summary>How much the installer may show: Normal = the wizard, Silent = progress only, Quiet = nothing.</summary>
public enum SetupUiLevel
{
    Normal,
    Silent,
    Quiet
}

/// <summary>
/// Command line of Solovix-Setup.exe (the launcher) and of the wizard it starts; both take the same arguments
/// and the launcher passes them all on. BCL-only: linked into the NativeAOT launcher and the WPF wizard.
/// <code>
/// /quiet | /silent            no questions (Quiet: no window, Silent: progress only)
/// /type=full|gui|terminal     install type (default full = GUI + Terminal)
/// /dir=PATH                   install folder (default %ProgramFiles%\Solovix)
/// /noautostart /nopath /nodesktop /nostartmenu
/// /launch | /nolaunch         open Solovix when done (default: yes with the wizard, no when quiet/silent)
/// /installruntime             quiet/silent: may download and install the .NET Desktop Runtime
/// </code>
/// Prefixes "/", "-" and "--" all work; values take "=" or ":".
/// </summary>
public sealed record SetupArguments
{
    public SetupUiLevel Ui { get; init; } = SetupUiLevel.Normal;
    public InstallType Type { get; init; } = InstallType.GuiAndTerminal;
    public string? Directory { get; init; }
    public bool Autostart { get; init; } = true;
    public bool AddToPath { get; init; } = true;
    public bool DesktopShortcut { get; init; } = true;
    public bool StartMenu { get; init; } = true;
    public bool? Launch { get; init; }
    public bool InstallRuntime { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];

    public bool Unattended => Ui != SetupUiLevel.Normal;

    /// <summary>Open Solovix when done: the wizard's default is yes, an unattended install's is no.</summary>
    public bool LaunchAfterInstall => Launch ?? !Unattended;

    public static string DefaultDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Solovix");

    public string InstallDirectory => string.IsNullOrWhiteSpace(Directory) ? DefaultDirectory : Directory!;

    public static SetupArguments Parse(IEnumerable<string> args)
    {
        var r = new SetupArguments();
        var errors = new List<string>();
        foreach (var raw in args)
        {
            var a = raw.Trim();
            if (a.Length == 0) continue;
            var body = a.StartsWith("--", StringComparison.Ordinal) ? a[2..]
                : a[0] is '/' or '-' ? a[1..]
                : null;
            if (body is null)
            {
                errors.Add($"Unknown argument: {raw}");
                continue;
            }
            var sep = body.IndexOfAny(['=', ':']);
            var name = (sep < 0 ? body : body[..sep]).ToLowerInvariant();
            var value = sep < 0 ? null : body[(sep + 1)..].Trim().Trim('"');

            switch (name)
            {
                case "quiet" or "q" or "verysilent":
                    r = r with { Ui = SetupUiLevel.Quiet };
                    break;
                case "silent" or "passive" or "s":
                    if (r.Ui != SetupUiLevel.Quiet) r = r with { Ui = SetupUiLevel.Silent };
                    break;
                case "type":
                    var t = ParseType(value);
                    if (t is null) errors.Add($"Unknown install type '{value}' (full, gui, terminal).");
                    else r = r with { Type = t.Value };
                    break;
                case "dir":
                    if (string.IsNullOrWhiteSpace(value)) errors.Add("/dir needs a folder, e.g. /dir=\"C:\\Solovix\".");
                    else if (!Path.IsPathFullyQualified(value)) errors.Add($"/dir must be a full path: {value}");
                    else r = r with { Directory = value };
                    break;
                case "noautostart": r = r with { Autostart = false }; break;
                case "nopath": r = r with { AddToPath = false }; break;
                case "nodesktop": r = r with { DesktopShortcut = false }; break;
                case "nostartmenu": r = r with { StartMenu = false }; break;
                case "launch": r = r with { Launch = true }; break;
                case "nolaunch": r = r with { Launch = false }; break;
                case "installruntime": r = r with { InstallRuntime = true }; break;
                default:
                    errors.Add($"Unknown argument: {raw}");
                    break;
            }
        }
        return r with { Errors = errors };
    }

    public static InstallType? ParseType(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "full" or "both" or "all" or "gui+terminal" => InstallType.GuiAndTerminal,
        "gui" or "guionly" => InstallType.GuiOnly,
        "terminal" or "cli" or "terminalonly" => InstallType.TerminalOnly,
        _ => null
    };

    public const string Usage =
        "Solovix-Setup.exe [/quiet | /silent] [/type=full|gui|terminal] [/dir=PATH] [/noautostart] [/nopath] [/nodesktop] [/nostartmenu] [/launch | /nolaunch] [/installruntime]";
}

/// <summary>Exit codes of the launcher and the wizard (MSI-style where one exists, so winget maps them).</summary>
public static class SetupExitCodes
{
    public const int Ok = 0;
    public const int Error = 1603;            // ERROR_INSTALL_FAILURE
    public const int Cancelled = 1602;        // ERROR_INSTALL_USEREXIT
    public const int InvalidArguments = 87;   // ERROR_INVALID_PARAMETER
    public const int RebootRequired = 3010;   // ERROR_SUCCESS_REBOOT_REQUIRED
    public const int RuntimeMissing = 0x2C0;  // 704: .NET Desktop Runtime missing and not allowed to install it
    public const int DownloadFailed = 0x2C1;  // 705: runtime download failed (no network)
    public const int SignatureInvalid = 0x2C2; // 706: the downloaded runtime is not signed by Microsoft
}

/// <summary>What the launcher does about the .NET Desktop Runtime.</summary>
public enum RuntimeStep
{
    RunWizard,          // present
    InstallBundled,     // offline package: install the runtime it carries
    AskToDownload,      // interactive: ask, then download from Microsoft
    Download,           // unattended with /installruntime
    FailMissing         // unattended without /installruntime: exit RuntimeMissing
}

public static class RuntimePlan
{
    public static RuntimeStep Decide(SetupArguments args, bool runtimePresent, bool bundled)
    {
        if (runtimePresent) return RuntimeStep.RunWizard;
        if (bundled) return RuntimeStep.InstallBundled;
        if (!args.Unattended) return RuntimeStep.AskToDownload;
        return args.InstallRuntime ? RuntimeStep.Download : RuntimeStep.FailMissing;
    }
}
