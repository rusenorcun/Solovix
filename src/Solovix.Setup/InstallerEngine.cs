using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Win32;
using Solovix.Core.Control;

namespace Solovix.Setup;

public sealed record InstallOptions(
    string InstallDirectory,
    bool CreateStartMenuShortcuts,
    bool CreateDesktopShortcut,
    bool StartWithWindows,
    bool LaunchAfterInstall,
    InstallType InstallType = InstallType.GuiAndTerminal,
    bool AddToPath = true);

public static class InstallerEngine
{
    private const string ResourceName = "Solovix.Setup.payload.zip";
    private const string UninstallRegPath = InstallPlan.UninstallKey;

    /// <summary>The release version (build.bat passes -p:Version=...); written as the ARP DisplayVersion.</summary>
    public static string ProductVersion => InstallPlan.ProductVersion(typeof(InstallerEngine).Assembly);

    /// <summary>The install the command line asks for (defaults = the wizard's defaults).</summary>
    public static InstallOptions OptionsFrom(SetupArguments a) => new(
        InstallDirectory: a.InstallDirectory,
        CreateStartMenuShortcuts: a.StartMenu,
        CreateDesktopShortcut: a.DesktopShortcut,
        StartWithWindows: a.Autostart,
        LaunchAfterInstall: a.LaunchAfterInstall,
        InstallType: a.Type,
        AddToPath: a.AddToPath);

    public static async Task InstallAsync(InstallOptions options, Action<string, double> reportProgress)
    {
        var targetDir = Path.GetFullPath(options.InstallDirectory);
        var hasGui = InstallPlan.HasGui(options.InstallType);

        reportProgress("Stopping Solovix...", 10);
        // The daemon is asked to shut down first (so it saves state), then anything still running from this folder ends.
        await Task.Run(() => InstallPlan.StopRunning(targetDir, TimeSpan.FromSeconds(20)));
        await Task.Delay(300);

        Directory.CreateDirectory(targetDir);
        var previous = InstallPlan.Detect(targetDir);

        reportProgress($"Extracting files to {targetDir}...", 35);
        await Task.Run(() =>
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
                ?? throw new InvalidOperationException("Installer payload is missing. Build using build.bat.");
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                if (!InstallPlan.IncludeFile(options.InstallType, entry.FullName)) continue;
                var dest = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                if (!dest.StartsWith(targetDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }

            // Switching an existing GUI install to Terminal only: the GUI files of the old install go.
            if (!hasGui && previous is InstallType.GuiAndTerminal or InstallType.GuiOnly)
            {
                foreach (var file in Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(targetDir, file);
                    if (InstallPlan.IncludeFile(InstallType.TerminalOnly, rel)) continue;
                    try { File.Delete(file); } catch { }
                }
            }
        });

        var appExe = Path.Combine(targetDir, InstallPlan.GuiExe);
        var uninstallExe = Path.Combine(targetDir, InstallPlan.UninstallExe);
        var binDir = InstallPlan.BinDirectory(targetDir);

        reportProgress("Registering shortcuts...", 68);
        var startDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Solovix");
        var desktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Solovix.lnk");
        if (!hasGui)
        {
            // Terminal only: no GUI shortcuts (an earlier GUI install may have left some).
            TryDelete(Path.Combine(startDir, "Solovix.lnk"));
            TryDelete(desktopLink);
        }
        if (options.CreateStartMenuShortcuts)
        {
            Directory.CreateDirectory(startDir);
            if (hasGui) CreateShortcut(Path.Combine(startDir, "Solovix.lnk"), appExe, targetDir, "Solovix Local LLM & VRAM Coordinator");
            if (File.Exists(uninstallExe))
            {
                CreateShortcut(Path.Combine(startDir, "Uninstall Solovix.lnk"), uninstallExe, targetDir, "Uninstall Solovix");
            }
        }

        if (options.CreateDesktopShortcut && hasGui)
        {
            CreateShortcut(desktopLink, appExe, targetDir, "Solovix Local LLM & VRAM Coordinator");
        }

        reportProgress("Updating PATH and start with Windows...", 78);
        var path = PathRegistration.ForCurrentUser();
        if (options.AddToPath) path.Add(binDir);
        else path.Remove(binDir);

        var autostart = AutostartRegistration.ForCurrentUser();
        if (options.StartWithWindows) autostart.Enable(InstallPlan.AutostartCommand(options.InstallType, targetDir));
        else autostart.Disable();

        // Also before sign-in (Wake-on-LAN, a machine nobody signs in to): the wizard is elevated, so no prompt.
        try
        {
            var boot = BootStartRegistration.ForCurrentUser();
            if (options.StartWithWindows) boot.Enable(Path.Combine(binDir, "solovix-daemon.exe"));
            else boot.Disable(onlyUnder: targetDir);
        }
        catch
        {
            // Without the boot task Solovix still starts at sign-in.
        }

        reportProgress("Registering uninstaller...", 85);
        long totalBytes = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories)
            .Sum(f => new FileInfo(f).Length);

        using (var key = Registry.LocalMachine.CreateSubKey(UninstallRegPath, writable: true))
        {
            key.SetValue("DisplayName", InstallPlan.ProductName);
            key.SetValue("DisplayVersion", ProductVersion);
            key.SetValue("Publisher", InstallPlan.Publisher);
            key.SetValue("URLInfoAbout", "https://github.com/rusenorcun/Solovix");
            key.SetValue("InstallLocation", targetDir);
            key.SetValue("DisplayIcon", hasGui ? appExe : uninstallExe);
            key.SetValue("InstallType", options.InstallType.ToString());
            key.SetValue("UninstallString", $"\"{uninstallExe}\"");
            key.SetValue("QuietUninstallString", $"\"{uninstallExe}\" /quiet");
            key.SetValue("EstimatedSize", (int)(totalBytes / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        reportProgress("Done", 100);

        if (options.LaunchAfterInstall)
        {
            var launch = hasGui ? appExe : Path.Combine(binDir, "solovix-daemon.exe");
            if (File.Exists(launch))
            {
                // The wizard runs as administrator. Starting Solovix from here would give the app and its daemon
                // that admin token, and a normal terminal could then not open the daemon's pipe. Asking Explorer
                // to start it runs it as the signed-in user instead.
                var psi = Environment.IsPrivilegedProcess
                    ? new ProcessStartInfo("explorer.exe") { ArgumentList = { launch } }
                    : new ProcessStartInfo(launch) { UseShellExecute = true };
                psi.WorkingDirectory = hasGui ? targetDir : binDir;
                Process.Start(psi)?.Dispose();
            }
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch
        {
        }
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) return;
        var shell = Activator.CreateInstance(shellType);
        if (shell is null) return;

        var shortcut = shellType.InvokeMember(
            "CreateShortcut",
            BindingFlags.InvokeMethod,
            null,
            shell,
            [shortcutPath]);
        if (shortcut is null) return;

        var scType = shortcut.GetType();
        scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, [targetPath]);
        scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, [workingDir]);
        scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, [description]);
        scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, [$"{targetPath},0"]);
        scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
    }
}
