using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using Solovix.Core.Control;

namespace Solovix.Uninstall;

public static class UninstallerEngine
{
    private const string UninstallRegPath = InstallPlan.UninstallKey;

    public static async Task RunAsync(bool deleteUserData, Action<string> reportProgress)
    {
        var installDir = ResolveInstallDirectory();

        reportProgress("Restoring taken-over engine ports...");
        await Task.Run(() => InstallPlan.ReleaseTakenOverEngines(installDir, TimeSpan.FromSeconds(20)));

        reportProgress("Stopping Solovix processes...");
        // The daemon is asked to shut down first, then whatever still runs from the install folder ends.
        await Task.Run(() => InstallPlan.StopRunning(installDir, TimeSpan.FromSeconds(20)));
        await Task.Delay(400);

        reportProgress("Removing PATH entry, startup and uninstall registry entries...");
        try
        {
            PathRegistration.ForCurrentUser().Remove(InstallPlan.BinDirectory(installDir));
        }
        catch { }

        try
        {
            // Only our own Run value: one that points into this install folder (GUI or daemon-only).
            var autostart = AutostartRegistration.ForCurrentUser();
            if (autostart.Command is { } cmd && cmd.Contains(installDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                autostart.Disable();
            }
        }
        catch { }

        try
        {
            BootStartRegistration.ForCurrentUser().Disable(onlyUnder: installDir);
        }
        catch { }

        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(UninstallRegPath, throwOnMissingSubKey: false);
        }
        catch { }

        reportProgress("Removing Start Menu and Desktop shortcuts...");
        try
        {
            var commonStart = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                "Solovix");
            if (Directory.Exists(commonStart))
                Directory.Delete(commonStart, recursive: true);

            var userStart = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                "Solovix");
            if (Directory.Exists(userStart))
                Directory.Delete(userStart, recursive: true);

            var commonDesktop = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                "Solovix.lnk");
            if (File.Exists(commonDesktop)) File.Delete(commonDesktop);

            var userDesktop = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "Solovix.lnk");
            if (File.Exists(userDesktop)) File.Delete(userDesktop);
        }
        catch { }

        if (deleteUserData)
        {
            reportProgress("Deleting settings and logs...");
            try
            {
                var appData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Solovix");
                if (Directory.Exists(appData))
                    Directory.Delete(appData, recursive: true);
                // Daemon run state (daemon.json, error file) lives in %LOCALAPPDATA%\Solovix.
                var localData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Solovix");
                if (Directory.Exists(localData))
                    Directory.Delete(localData, recursive: true);
            }
            catch { }
        }

        reportProgress("Cleaning installation directory...");
        var currentExe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
        {
            foreach (var file in Directory.GetFiles(installDir, "*", SearchOption.AllDirectories))
            {
                if (!string.IsNullOrWhiteSpace(currentExe) &&
                    string.Equals(Path.GetFullPath(file), Path.GetFullPath(currentExe), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try { File.Delete(file); } catch { }
            }

            // Schedule self-deletion after this process exits
            try
            {
                var cleanDir = installDir.TrimEnd('\\');
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c ping 127.0.0.1 -n 3 > nul & rd /s /q \"{cleanDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            catch { }
        }
    }

    public static string ResolveInstallDirectory()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(UninstallRegPath);
            var loc = key?.GetValue("InstallLocation")?.ToString();
            if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
            {
                return loc;
            }
        }
        catch { }

        return Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
    }
}
