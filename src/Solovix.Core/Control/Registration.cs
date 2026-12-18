using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Solovix.Core.Control;

/// <summary>HKCU\...\CurrentVersion\Run values (abstracted so tests never touch the real key).</summary>
public interface IRunKeyStore
{
    string? Get(string name);
    void Set(string name, string value);
    void Delete(string name);
}

/// <summary>The user PATH in HKCU\Environment (abstracted so tests never touch the real one).</summary>
public interface IUserPathStore
{
    string? Read();
    void Write(string value);

    /// <summary>Tells running programs (Explorer, new terminals) that the environment changed.</summary>
    void Broadcast();
}

public sealed class RegistryRunKeyStore : IRunKeyStore
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? Get(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(name) as string;
    }

    public void Set(string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    public void Delete(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

public sealed class RegistryUserPathStore : IUserPathStore
{
    private const string EnvKey = "Environment";

    public string? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(EnvKey);
        return key?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    public void Write(string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(EnvKey, writable: true);
        // Keep %VARS% working: the user PATH is normally REG_EXPAND_SZ.
        var kind = value.Contains('%') || key.GetValueNames().Contains("Path", StringComparer.OrdinalIgnoreCase) && key.GetValueKind("Path") == RegistryValueKind.ExpandString
            ? RegistryValueKind.ExpandString
            : RegistryValueKind.String;
        key.SetValue("Path", value, kind);
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

    public void Broadcast()
    {
        const uint WM_SETTINGCHANGE = 0x001A;
        const uint SMTO_ABORTIFHUNG = 0x0002;
        _ = SendMessageTimeout(new IntPtr(0xffff), WM_SETTINGCHANGE, UIntPtr.Zero, "Environment", SMTO_ABORTIFHUNG, 3000, out _);
    }
}

/// <summary>Adds/removes one folder in the user PATH. Shared by the installer, the GUI toggle and `solovix path`.</summary>
public sealed class PathRegistration(IUserPathStore store)
{
    public static PathRegistration ForCurrentUser() => new(new RegistryUserPathStore());

    private static string Norm(string p)
        => Environment.ExpandEnvironmentVariables(p.Trim().Trim('"')).TrimEnd('\\', '/').ToLowerInvariant();

    private static List<string> Entries(string? path)
        => (path ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries).Select(e => e.Trim()).Where(e => e.Length > 0).ToList();

    public bool IsRegistered(string directory)
        => Entries(store.Read()).Any(e => Norm(e) == Norm(directory));

    /// <returns>true when PATH was changed.</returns>
    public bool Add(string directory)
    {
        var entries = Entries(store.Read());
        if (entries.Any(e => Norm(e) == Norm(directory))) return false;
        entries.Add(directory.Trim().TrimEnd('\\'));
        store.Write(string.Join(";", entries));
        store.Broadcast();
        return true;
    }

    /// <returns>true when PATH was changed.</returns>
    public bool Remove(string directory)
    {
        var entries = Entries(store.Read());
        var kept = entries.Where(e => Norm(e) != Norm(directory)).ToList();
        if (kept.Count == entries.Count) return false;
        store.Write(string.Join(";", kept));
        store.Broadcast();
        return true;
    }
}

/// <summary>The "Solovix" Run value: starts the GUI (minimized) or the background daemon at sign-in.</summary>
public sealed class AutostartRegistration(IRunKeyStore store)
{
    public const string ValueName = "Solovix";

    public static AutostartRegistration ForCurrentUser() => new(new RegistryRunKeyStore());

    public static string GuiCommand(string appExe) => $"\"{appExe}\" --minimized";

    public static string DaemonCommand(string daemonExe) => $"\"{daemonExe}\"";

    public string? Command => store.Get(ValueName) is { Length: > 0 } v ? v : null;

    public bool IsEnabled => Command is not null;

    public void Enable(string command) => store.Set(ValueName, command);

    public void Disable() => store.Delete(ValueName);
}

/// <summary>Windows Task Scheduler tasks (abstracted so tests never touch the real one).</summary>
public interface IScheduledTaskStore
{
    /// <summary>The task's XML, or null when there is no such task.</summary>
    string? GetXml(string name);

    /// <summary>Creates or replaces the task; throws when Windows refuses (or UAC is declined).</summary>
    void Create(string name, string xml);

    void Delete(string name);
}

/// <summary>schtasks.exe; a boot task needs administrator rights, so a non-elevated caller gets one UAC prompt.</summary>
public sealed class SchtasksStore : IScheduledTaskStore
{
    private static string Exe => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    public string? GetXml(string name)
    {
        var psi = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // schtasks writes the XML as 8-bit text even though it declares UTF-16.
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var a in new[] { "/Query", "/TN", name, "/XML" }) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return null;
            var errTask = p.StandardError.ReadToEndAsync();
            var xml = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            _ = errTask.Result;
            return p.ExitCode == 0 && xml.Contains("<Task", StringComparison.Ordinal) ? xml : null;
        }
        catch
        {
            return null;
        }
    }

    public void Create(string name, string xml)
    {
        var file = Path.Combine(Path.GetTempPath(), $"solovix-task-{Guid.NewGuid():N}.xml");
        File.WriteAllText(file, xml, Encoding.Unicode);
        try
        {
            Run($"/Create /TN \"{name}\" /XML \"{file}\" /F");
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    public void Delete(string name) => Run($"/Delete /TN \"{name}\" /F");

    private static void Run(string arguments)
    {
        var elevated = IsElevated();
        var psi = new ProcessStartInfo(Exe, arguments)
        {
            UseShellExecute = !elevated,
            Verb = elevated ? string.Empty : "runas",
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("schtasks did not start.");
            if (!p.WaitForExit(60000)) throw new InvalidOperationException("schtasks did not finish.");
            if (p.ExitCode != 0) throw new InvalidOperationException($"schtasks exited with {p.ExitCode}.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Administrator permission was declined.", ex);
        }
    }

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

/// <summary>
/// The "Solovix" boot task: starts the daemon when Windows starts, before anyone signs in (Wake-on-LAN,
/// a headless server). It runs as the installing user with S4U, so no password is stored and the daemon
/// uses that user's settings. The sign-in Run value stays for the tray app; a second daemon just exits.
/// </summary>
public sealed class BootStartRegistration(IScheduledTaskStore store)
{
    public const string TaskName = "Solovix";

    public static BootStartRegistration ForCurrentUser() => new(new SchtasksStore());

    /// <summary>The daemon the boot task starts, or null when there is no boot task.</summary>
    public string? DaemonPath
    {
        get
        {
            var xml = store.GetXml(TaskName);
            if (xml is null) return null;
            var start = xml.IndexOf("<Command>", StringComparison.Ordinal);
            var end = xml.IndexOf("</Command>", StringComparison.Ordinal);
            return start >= 0 && end > start
                ? System.Net.WebUtility.HtmlDecode(xml[(start + 9)..end]).Trim().Trim('"')
                : string.Empty;
        }
    }

    public bool IsEnabled => DaemonPath is not null;

    public void Enable(string daemonExe)
    {
        using var id = WindowsIdentity.GetCurrent();
        store.Create(TaskName, TaskXml(daemonExe, id.User?.Value ?? id.Name));
    }

    /// <summary>Removes the boot task; with <paramref name="onlyUnder"/>, only one that starts a daemon from that folder.</summary>
    public bool Disable(string? onlyUnder = null)
    {
        if (DaemonPath is not { } path) return false;
        if (onlyUnder is not null && !path.StartsWith(onlyUnder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        store.Delete(TaskName);
        return true;
    }

    public static string TaskXml(string daemonExe, string user)
    {
        static string E(string v) => SecurityElement.Escape(v);
        var dir = Path.GetDirectoryName(daemonExe) ?? string.Empty;
        // Priority 5: the scheduler's default (7) would run the gateway below normal priority.
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Starts Solovix when Windows starts, before sign-in.</Description>
              </RegistrationInfo>
              <Triggers>
                <BootTrigger>
                  <Enabled>true</Enabled>
                </BootTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{E(user)}</UserId>
                  <LogonType>S4U</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>3</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{E(daemonExe)}"</Command>
                  <WorkingDirectory>{E(dir)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
