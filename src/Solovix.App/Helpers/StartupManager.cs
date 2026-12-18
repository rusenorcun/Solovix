using System.IO;
using Solovix.Core.Control;

namespace Solovix.App.Helpers;

/// <summary>"Start with Windows" and "Add solovix to PATH": the same Core code the CLI and the installer use.</summary>
public static class StartupManager
{
    private static readonly AutostartRegistration Autostart = new(new RegistryRunKeyStore());
    private static readonly PathRegistration UserPath = new(new RegistryUserPathStore());
    private static readonly BootStartRegistration BootStart = BootStartRegistration.ForCurrentUser();

    /// <summary>The Run value is the only record of this choice (installer, GUI and CLI all write it).</summary>
    public static bool IsEnabled()
    {
        try { return Autostart.IsEnabled; } catch { return false; }
    }

    public static void SetStartWithWindows(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                Autostart.Disable();
                return;
            }
            // Keep a daemon-only registration if that is what is there; else start this app minimized.
            if (Autostart.Command is { } existing && existing.Contains(SolovixLayout.DaemonExeName, StringComparison.OrdinalIgnoreCase)) return;
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe)) Autostart.Enable(AutostartRegistration.GuiCommand(exe));
        }
        catch
        {
            // Non-fatal if the registry is restricted.
        }
    }

    public static bool IsStartBeforeSignIn()
    {
        try { return BootStart.IsEnabled; } catch { return false; }
    }

    /// <summary>The boot task that starts the daemon before sign-in. Returns the error, or null when it worked.</summary>
    public static string? SetStartBeforeSignIn(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                BootStart.Disable();
                return null;
            }
            var daemon = SolovixLayout.Find(SolovixLayout.DaemonExeName, AppContext.BaseDirectory);
            if (daemon is null) return SolovixLayout.DaemonExeName;
            BootStart.Enable(daemon);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Folder of solovix.exe next to this app (null when the terminal part is not installed).</summary>
    public static string? CliDirectory
    {
        get
        {
            var exe = SolovixLayout.Find(SolovixLayout.CliExeName, AppContext.BaseDirectory);
            return exe is null ? null : Path.GetDirectoryName(exe);
        }
    }

    public static bool IsOnPath()
    {
        try { return CliDirectory is { } dir && UserPath.IsRegistered(dir); } catch { return false; }
    }

    public static void SetOnPath(bool on)
    {
        if (CliDirectory is not { } dir) return;
        try
        {
            if (on) UserPath.Add(dir);
            else UserPath.Remove(dir);
        }
        catch
        {
            // Non-fatal if the registry is restricted.
        }
    }
}
