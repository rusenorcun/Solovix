using System.IO;
using System.Diagnostics;

namespace Solovix.Core.Control;

public enum InstallType
{
    GuiAndTerminal,
    GuiOnly,
    TerminalOnly
}

/// <summary>
/// What the installer copies and registers for each install type. Pure where possible; this file is also
/// compiled into Solovix-Setup and Solovix.Uninstall (linked), so it depends on nothing but the BCL and Registration.cs.
/// </summary>
public static class InstallPlan
{
    public const string BinFolder = "bin";
    public const string GuiExe = "Solovix.App.exe";
    public const string UninstallExe = "Solovix.Uninstall.exe";

    // Programs and Features (ARP) entry. winget matches installs by these: keep DisplayName and Publisher fixed
    // and DisplayVersion equal to the release version (= the manifest's PackageVersion).
    public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Solovix";
    public const string ProductName = "Solovix";
    public const string Publisher = "rusenorcun";

    /// <summary>"1.2.3" from an assembly's informational version ("1.2.3+commit" → "1.2.3").</summary>
    public static string ProductVersion(System.Reflection.Assembly assembly)
    {
        var info = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) return info.Split('+')[0];
        var v = assembly.GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    public static bool HasGui(InstallType type) => type != InstallType.TerminalOnly;

    /// <summary>
    /// Whether a payload file (path relative to the install folder) is installed. Terminal only keeps the
    /// terminal folder (bin\) and the uninstaller; every GUI type gets everything (the GUI hosts nothing itself,
    /// it starts bin\solovix-daemon.exe).
    /// </summary>
    public static bool IncludeFile(InstallType type, string relativePath)
    {
        var p = relativePath.Replace('/', '\\').TrimStart('\\');
        if (p.Length == 0 || p.EndsWith('\\')) return false; // folder entries of the zip
        if (HasGui(type)) return true;
        return p.StartsWith(BinFolder + "\\", StringComparison.OrdinalIgnoreCase)
               || p.Equals(UninstallExe, StringComparison.OrdinalIgnoreCase);
    }

    public static string BinDirectory(string installDir) => Path.Combine(installDir, BinFolder);

    /// <summary>The Run value: GUI installs start the GUI minimized (which ensures the daemon), Terminal only starts the daemon.</summary>
    public static string AutostartCommand(InstallType type, string installDir) => HasGui(type)
        ? AutostartRegistration.GuiCommand(Path.Combine(installDir, GuiExe))
        : AutostartRegistration.DaemonCommand(Path.Combine(BinDirectory(installDir), "solovix-daemon.exe"));

    /// <summary>The install type of an existing install folder (null: nothing installed there).</summary>
    public static InstallType? Detect(string installDir)
    {
        var gui = File.Exists(Path.Combine(installDir, GuiExe));
        var cli = File.Exists(Path.Combine(BinDirectory(installDir), "solovix.exe"));
        return gui && cli ? InstallType.GuiAndTerminal : gui ? InstallType.GuiOnly : cli ? InstallType.TerminalOnly : null;
    }

    /// <summary>Releases any taken-over engine ports (`bin\solovix.exe release --all --yes --quiet`) before uninstall.</summary>
    public static void ReleaseTakenOverEngines(string installDir, TimeSpan timeout)
    {
        var cli = Path.Combine(BinDirectory(installDir), "solovix.exe");
        if (!File.Exists(cli)) return;
        try
        {
            // No redirected output: an unread pipe could stall the CLI before it finishes.
            using var rel = Process.Start(new ProcessStartInfo(cli, "release --all --yes --quiet")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            rel?.WaitForExit((int)timeout.TotalMilliseconds);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Stops Solovix programs that run from <paramref name="installDir"/>: first asks the daemon to shut down
    /// (`bin\solovix.exe stop`), then ends whatever is left. Programs started from elsewhere are left alone.
    /// </summary>
    public static void StopRunning(string installDir, TimeSpan timeout)
    {
        var root = Path.GetFullPath(installDir).TrimEnd('\\') + "\\";
        var cli = Path.Combine(BinDirectory(installDir), "solovix.exe");
        if (File.Exists(cli))
        {
            try
            {
                using var stop = Process.Start(new ProcessStartInfo(cli, "stop --quiet")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                stop?.WaitForExit((int)timeout.TotalMilliseconds);
            }
            catch
            {
            }
        }

        foreach (var name in new[] { "Solovix.App", "solovix-daemon", "solovix" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (path is null || !Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(5000);
                }
                catch
                {
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
    }
}
