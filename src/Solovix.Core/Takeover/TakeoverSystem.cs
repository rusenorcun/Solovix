using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Solovix.Core.Engines;
using Solovix.Core.Models;

namespace Solovix.Core.Takeover;

/// <summary>
/// OS boundary for engine takeover: ports, processes, environment variables and engine CLIs.
/// Real machine implementation in <see cref="WindowsTakeoverSystem"/>; isolated implementation in <see cref="IsolatedTakeoverSystem"/>.
/// </summary>
public interface ITakeoverSystem
{
    int OllamaDefaultPort { get; }
    int LmStudioDefaultPort { get; }
    int HiddenPortOffset { get; }

    string HomeDirectory { get; }
    string LocalAppDataDirectory { get; }
    string AppDataDirectory { get; }
    string? StrataRoot { get; }

    /// <summary>A user environment variable (HKCU\Environment); tests keep it in memory.</summary>
    string? ReadUserEnvironment(string name);

    /// <summary>Writes (null deletes) a user environment variable and tells running programs.</summary>
    void WriteUserEnvironment(string name, string? value);

    PortOwner? FindPortOwner(int port);
    bool IsPortFree(int port);
    bool CanControlProcess(int pid);
    bool IsDockerProcess(PortOwner owner);
    (string? TaskName, string? ServiceName) FindAutostartOrigin(PortOwner owner);

    // Ollama
    bool IsOllamaWindowsService();
    string? FindOllamaExecutable();
    string? FindOllamaTrayExecutable();
    bool IsOllamaOwner(PortOwner owner);
    bool IsOllamaTrayRunning();
    bool IsOllamaProcessRunning();
    Task StopOllamaAsync(CancellationToken ct);
    Task<bool> StartOllamaAsync(int port, string? ollamaHostEnv, bool useTrayApp, CancellationToken ct);

    // Strata
    bool IsStrataOwner(PortOwner owner, string? strataRoot, BackendInfo? fingerprint);
    Task StopStrataPresetAsync(string strataRoot, string preset, int port, CancellationToken ct);
    Task<bool> StartStrataPresetAsync(string strataRoot, StrataLaunchPreset preset, CancellationToken ct);

    // LM Studio
    bool IsLmStudioInstalled();
    string? FindLmStudioCli();
    bool IsLmStudioOwner(PortOwner owner, BackendInfo? fingerprint);
    Task StopLmStudioServerAsync(CancellationToken ct);
    Task<bool> StartLmStudioServerAsync(int port, CancellationToken ct);
}

/// <summary>Safe no-side-effect system used when SolovixRuntime runs against a temporary directory without an explicit test harness.</summary>
public sealed class IsolatedTakeoverSystem : ITakeoverSystem
{
    public IsolatedTakeoverSystem(string rootDirectory, string? strataRoot = null)
    {
        HomeDirectory = Path.Combine(rootDirectory, "home");
        LocalAppDataDirectory = Path.Combine(HomeDirectory, "AppData", "Local");
        AppDataDirectory = Path.Combine(HomeDirectory, "AppData", "Roaming");
        // A daemon or CLI on a test/portable data folder must never rewrite the user's real Strata presets.
        StrataRoot = strataRoot is not null && !SamePath(strataRoot, StrataPresetLocator.DefaultStrataRoot) ? strataRoot : null;
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public int OllamaDefaultPort => 11434;
    public int LmStudioDefaultPort => 1234;
    public int HiddenPortOffset => 10000;
    public string HomeDirectory { get; }
    public string LocalAppDataDirectory { get; }
    public string AppDataDirectory { get; }
    public string? StrataRoot { get; }
    private readonly Dictionary<string, string> _env = new(StringComparer.OrdinalIgnoreCase);
    public string? ReadUserEnvironment(string name) => _env.GetValueOrDefault(name);
    public void WriteUserEnvironment(string name, string? value)
    {
        if (value is null) _env.Remove(name);
        else _env[name] = value;
    }

    public PortOwner? FindPortOwner(int port) => null;
    public bool IsPortFree(int port) => WindowsTakeoverSystem.CanBindLoopback(port);
    public bool CanControlProcess(int pid) => true;
    public bool IsDockerProcess(PortOwner owner) => false;
    public (string? TaskName, string? ServiceName) FindAutostartOrigin(PortOwner owner) => (null, null);

    public bool IsOllamaWindowsService() => false;
    public string? FindOllamaExecutable() => null;
    public string? FindOllamaTrayExecutable() => null;
    public bool IsOllamaOwner(PortOwner owner) => false;
    public bool IsOllamaTrayRunning() => false;
    public bool IsOllamaProcessRunning() => false;
    public Task StopOllamaAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<bool> StartOllamaAsync(int port, string? ollamaHostEnv, bool useTrayApp, CancellationToken ct) => Task.FromResult(false);

    public bool IsStrataOwner(PortOwner owner, string? strataRoot, BackendInfo? fingerprint) => fingerprint?.Engine == "strata";
    public Task StopStrataPresetAsync(string strataRoot, string preset, int port, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> StartStrataPresetAsync(string strataRoot, StrataLaunchPreset preset, CancellationToken ct) => Task.FromResult(false);

    public bool IsLmStudioInstalled() => false;
    public string? FindLmStudioCli() => null;
    public bool IsLmStudioOwner(PortOwner owner, BackendInfo? fingerprint) => fingerprint?.Engine == "lmstudio";
    public Task StopLmStudioServerAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<bool> StartLmStudioServerAsync(int port, CancellationToken ct) => Task.FromResult(false);
}

public sealed class WindowsTakeoverSystem : ITakeoverSystem
{
    private readonly IReadOnlyList<string> _pathDirs;

    public WindowsTakeoverSystem(
        string? homeDirectory = null,
        string? localAppDataDirectory = null,
        string? appDataDirectory = null,
        string? strataRoot = null,
        IReadOnlyList<string>? pathDirs = null,
        int ollamaDefaultPort = 11434,
        int lmStudioDefaultPort = 1234,
        int hiddenPortOffset = 10000)
    {
        HomeDirectory = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        LocalAppDataDirectory = localAppDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        AppDataDirectory = appDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        StrataRoot = strataRoot ?? StrataPresetLocator.DefaultStrataRoot;
        _pathDirs = pathDirs ?? (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        OllamaDefaultPort = ollamaDefaultPort;
        LmStudioDefaultPort = lmStudioDefaultPort;
        HiddenPortOffset = hiddenPortOffset;
    }

    public int OllamaDefaultPort { get; }
    public int LmStudioDefaultPort { get; }
    public int HiddenPortOffset { get; }
    public string HomeDirectory { get; }
    public string LocalAppDataDirectory { get; }
    public string AppDataDirectory { get; }
    public string? StrataRoot { get; }

    public string? ReadUserEnvironment(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey("Environment");
        return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    public void WriteUserEnvironment(string name, string? value)
    {
        using (var key = Registry.CurrentUser.CreateSubKey("Environment", writable: true))
        {
            if (value is null) key.DeleteValue(name, throwOnMissingValue: false);
            else key.SetValue(name, value, value.Contains('%') ? RegistryValueKind.ExpandString : RegistryValueKind.String);
        }
        // WM_SETTINGCHANGE "Environment": Explorer and newly started programs see the new value.
        _ = SendMessageTimeout(new IntPtr(0xffff), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 3000, out _);
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

    public PortOwner? FindPortOwner(int port) => PortOwnerLookup.FindListener(port);

    public bool IsPortFree(int port) => FindPortOwner(port) is null && CanBindLoopback(port);

    public static bool CanBindLoopback(int port)
    {
        if (port is < 1 or > 65535) return false;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public bool CanControlProcess(int pid)
    {
        const uint processTerminate = 0x0001;
        var handle = OpenProcess(processTerminate, false, pid);
        if (handle == IntPtr.Zero) return false;
        CloseHandle(handle);
        return true;
    }

    public bool IsDockerProcess(PortOwner owner)
    {
        var n = owner.ProcessName.ToLowerInvariant();
        return n is "com.docker.backend" or "vpnkit" or "wslrelay" or "docker-proxy" or "dockerd";
    }

    public (string? TaskName, string? ServiceName) FindAutostartOrigin(PortOwner owner)
    {
        var svc = Win32Services.FindServiceByPid(owner.ProcessId);
        if (!string.IsNullOrWhiteSpace(svc)) return (null, svc);

        var task = FindScheduledTaskHint(owner);
        return (task, null);
    }

    private static string? FindScheduledTaskHint(PortOwner owner)
    {
        // Check if parent process is Windows Task Scheduler's svchost ("Schedule" service) or taskeng/taskhostw.
        var schedulePid = Win32Services.FindServicePid("Schedule");
        var parentPid = Win32ProcessTree.FindParentPid(owner.ProcessId);
        if (parentPid is not null && schedulePid is not null && parentPid.Value == schedulePid.Value)
        {
            return "Task Scheduler";
        }
        if (parentPid is not null)
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid.Value);
                if (parent.ProcessName.Equals("taskeng", StringComparison.OrdinalIgnoreCase) ||
                    parent.ProcessName.Equals("taskhostw", StringComparison.OrdinalIgnoreCase))
                {
                    return "Task Scheduler";
                }
            }
            catch
            {
            }
        }

        // Legacy VRAM Proxy check by command hint or HKCU Run
        if (owner.CommandHint is not null && owner.CommandHint.Contains("vram-proxy", StringComparison.OrdinalIgnoreCase))
        {
            return "VRAM Proxy";
        }
        return null;
    }

    // Ollama -----------------------------------------------------------------------------------------

    public bool IsOllamaWindowsService() => Win32Services.IsServiceActiveOrAutoStart("Ollama");

    public string? FindOllamaTrayExecutable()
    {
        var candidate = Path.Combine(LocalAppDataDirectory, "Programs", "Ollama", "ollama app.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    public string? FindOllamaExecutable()
    {
        var standard = Path.Combine(LocalAppDataDirectory, "Programs", "Ollama", "ollama.exe");
        if (File.Exists(standard)) return standard;
        foreach (var dir in _pathDirs)
        {
            try
            {
                var p = Path.Combine(dir, "ollama.exe");
                if (File.Exists(p)) return p;
            }
            catch
            {
            }
        }
        return null;
    }

    public bool IsOllamaOwner(PortOwner owner)
    {
        var n = owner.ProcessName;
        return n.Equals("ollama", StringComparison.OrdinalIgnoreCase) ||
               n.Equals("ollama app", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsOllamaTrayRunning() => HasProcess("ollama app");

    public bool IsOllamaProcessRunning() => HasProcess("ollama") || HasProcess("ollama app");

    public async Task StopOllamaAsync(CancellationToken ct)
    {
        // Close tray app first so it does not respawn ollama.exe on the old port.
        KillProcessesByName("ollama app");
        KillProcessesByName("ollama");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (!IsOllamaProcessRunning()) return;
            await Task.Delay(200, ct);
        }
    }

    public Task<bool> StartOllamaAsync(int port, string? ollamaHostEnv, bool useTrayApp, CancellationToken ct)
    {
        // Without a desktop the tray app is invisible, and Ollama's own sign-in start would open a second one.
        var tray = useTrayApp && !WindowsSession.HasNoDesktop ? FindOllamaTrayExecutable() : null;
        var cli = FindOllamaExecutable();
        var file = tray ?? cli;
        if (file is null) return Task.FromResult(false);

        var psi = new ProcessStartInfo
        {
            FileName = file,
            Arguments = tray is not null ? string.Empty : "serve",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(file) ?? string.Empty
        };
        if (ollamaHostEnv is null) psi.Environment.Remove("OLLAMA_HOST");
        else psi.Environment["OLLAMA_HOST"] = ollamaHostEnv;

        try
        {
            using var p = Process.Start(psi);
            return Task.FromResult(p is not null);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    // Strata -----------------------------------------------------------------------------------------

    public bool IsStrataOwner(PortOwner owner, string? strataRoot, BackendInfo? fingerprint)
    {
        if (fingerprint?.Engine != "strata") return false;
        if (owner.ProcessName.Equals("strata", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(strataRoot) && owner.CommandHint is not null)
        {
            var root = Path.GetFullPath(strataRoot).TrimEnd('\\') + "\\";
            try
            {
                if (Path.GetFullPath(owner.CommandHint).StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }
        // Any other program answering like Strata (e.g. the old vram-proxy.py) is not Strata: Solovix leaves it alone.
        return false;
    }

    public async Task StopStrataPresetAsync(string strataRoot, string preset, int port, CancellationToken ct)
    {
        var strataCmd = Path.Combine(strataRoot, "terminal", "current", "bin", "strata.cmd");
        if (File.Exists(strataCmd))
        {
            await RunCommandAsync("cmd.exe", $"/c \"\"{strataCmd}\" runtime stop --profile \"{preset}\" --wait 20\"", Path.GetDirectoryName(strataCmd), ct);
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (FindPortOwner(port) is null) return;
            await Task.Delay(250, ct);
        }
    }

    public Task<bool> StartStrataPresetAsync(string strataRoot, StrataLaunchPreset preset, CancellationToken ct)
    {
        var cmd = StrataPresetLocator.BuildLaunchCommand(strataRoot, preset);
        if (cmd is null) return Task.FromResult(false);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cmd.Value.FileName,
                Arguments = cmd.Value.Arguments,
                WorkingDirectory = cmd.Value.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            return Task.FromResult(p is not null);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    // LM Studio --------------------------------------------------------------------------------------

    public bool IsLmStudioInstalled()
        => Directory.Exists(Path.Combine(HomeDirectory, ".lmstudio")) ||
           Directory.Exists(Path.Combine(AppDataDirectory, "LM Studio")) ||
           Directory.Exists(Path.Combine(LocalAppDataDirectory, "Programs", "LM Studio"));

    public string? FindLmStudioCli()
    {
        foreach (var name in new[] { "lms.exe", "lms.cmd" })
        {
            var candidate = Path.Combine(HomeDirectory, ".lmstudio", "bin", name);
            if (File.Exists(candidate)) return candidate;
        }
        foreach (var dir in _pathDirs)
        {
            foreach (var name in new[] { "lms.exe", "lms.cmd" })
            {
                try
                {
                    var p = Path.Combine(dir, name);
                    if (File.Exists(p)) return p;
                }
                catch
                {
                }
            }
        }
        return null;
    }

    public bool IsLmStudioOwner(PortOwner owner, BackendInfo? fingerprint)
        => owner.ProcessName.Contains("LM Studio", StringComparison.OrdinalIgnoreCase) ||
           owner.ProcessName.Equals("lms", StringComparison.OrdinalIgnoreCase) ||
           fingerprint?.Engine == "lmstudio";

    public async Task StopLmStudioServerAsync(CancellationToken ct)
    {
        var cli = FindLmStudioCli();
        if (cli is null) return;
        await RunCommandAsync(cli, "server stop", Path.GetDirectoryName(cli), ct);
    }

    public async Task<bool> StartLmStudioServerAsync(int port, CancellationToken ct)
    {
        var cli = FindLmStudioCli();
        if (cli is null) return false;
        var exit = await RunCommandAsync(cli, $"server start --port {port}", Path.GetDirectoryName(cli), ct);
        return exit == 0;
    }

    // Helpers ----------------------------------------------------------------------------------------

    private static bool HasProcess(string name)
    {
        var list = Process.GetProcessesByName(name);
        foreach (var p in list) p.Dispose();
        return list.Length > 0;
    }

    private static void KillProcessesByName(string name)
    {
        foreach (var p in Process.GetProcessesByName(name))
        {
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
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

    /// <summary>Runs a CLI (lms, strata) hidden; output is read and dropped, and it is ended after 40 s.</summary>
    private static async Task<int> RunCommandAsync(string fileName, string arguments, string? workingDir, CancellationToken ct)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDir ?? string.Empty,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p is null) return -1;
            // Draining both pipes keeps a chatty CLI from blocking on a full buffer.
            var output = Task.WhenAll(p.StandardOutput.ReadToEndAsync(CancellationToken.None), p.StandardError.ReadToEndAsync(CancellationToken.None));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(40));
            try
            {
                await p.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }
            await output;
            return p.ExitCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return -1;
        }
    }
}

internal static class Win32Services
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ScManagerEnumerateService = 0x0004;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceWin32 = 0x00000030;
    private const uint ServiceActive = 0x00000001;
    private const int ScEnumProcessInfo = 0;
    private const int ServiceStatusProcessBytes = 36;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint dwAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr hService, int infoLevel, IntPtr lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryServiceConfigW(IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumServicesStatusExW(
        IntPtr hSCManager, int infoLevel, uint dwServiceType, uint dwServiceState,
        IntPtr lpServices, uint cbBufSize, out uint pcbBytesNeeded, out uint lpServicesReturned,
        ref uint lpResumeHandle, string? pszGroupName);

    public static bool IsServiceActiveOrAutoStart(string serviceName)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return false;
        try
        {
            var svc = OpenServiceW(scm, serviceName, ServiceQueryStatus | ServiceQueryConfig);
            if (svc == IntPtr.Zero) return false;
            try
            {
                var statusBuf = Marshal.AllocHGlobal(ServiceStatusProcessBytes);
                try
                {
                    if (QueryServiceStatusEx(svc, ScEnumProcessInfo, statusBuf, ServiceStatusProcessBytes, out _))
                    {
                        var state = Marshal.ReadInt32(statusBuf, 4); // dwCurrentState: 2 = START_PENDING, 4 = RUNNING
                        if (state is 2 or 4) return true;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(statusBuf);
                }

                QueryServiceConfigW(svc, IntPtr.Zero, 0, out var needed);
                if (needed < 8) return false;
                var cfgBuf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (QueryServiceConfigW(svc, cfgBuf, needed, out _))
                    {
                        var startType = Marshal.ReadInt32(cfgBuf, 4); // dwStartType: 2 = SERVICE_AUTO_START
                        return startType == 2;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(cfgBuf);
                }
                return false;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static int? FindServicePid(string serviceName)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return null;
        try
        {
            var svc = OpenServiceW(scm, serviceName, ServiceQueryStatus);
            if (svc == IntPtr.Zero) return null;
            try
            {
                var buf = Marshal.AllocHGlobal(ServiceStatusProcessBytes);
                try
                {
                    if (!QueryServiceStatusEx(svc, ScEnumProcessInfo, buf, ServiceStatusProcessBytes, out _)) return null;
                    var pid = Marshal.ReadInt32(buf, 28); // dwProcessId
                    return pid > 0 ? pid : null;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static string? FindServiceByPid(int pid)
    {
        if (pid <= 0) return null;
        var scm = OpenSCManagerW(null, null, ScManagerEnumerateService);
        if (scm == IntPtr.Zero) return null;
        try
        {
            uint resume = 0;
            EnumServicesStatusExW(scm, ScEnumProcessInfo, ServiceWin32, ServiceActive, IntPtr.Zero, 0, out var needed, out _, ref resume, null);
            if (needed == 0) return null;
            var buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                resume = 0;
                if (!EnumServicesStatusExW(scm, ScEnumProcessInfo, ServiceWin32, ServiceActive, buf, needed, out _, out var count, ref resume, null))
                    return null;

                var ptrSize = IntPtr.Size;
                var step = ptrSize == 8 ? 56 : 44;
                var pidOffset = 2 * ptrSize + 28;
                for (var i = 0; i < count; i++)
                {
                    var row = buf + i * step;
                    if (Marshal.ReadInt32(row, pidOffset) == pid)
                    {
                        return Marshal.PtrToStringUni(Marshal.ReadIntPtr(row, 0));
                    }
                }
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }
}

internal static class Win32ProcessTree
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, IntPtr processInformation, int processInformationLength, out int returnLength);

    public static int? FindParentPid(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        var size = 6 * IntPtr.Size;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQueryInformationProcess(handle, 0, buf, size, out _) != 0) return null;
            var parent = (int)Marshal.ReadIntPtr(buf, 5 * IntPtr.Size);
            return parent > 0 ? parent : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
            CloseHandle(handle);
        }
    }
}

/// <summary>
/// Session 0: the boot task started this daemon before anyone signed in. It has no desktop for the whole
/// time it runs, also after the user signs in, so it cannot show tray apps.
/// </summary>
public static class WindowsSession
{
    public static bool HasNoDesktop { get; } = OperatingSystem.IsWindows() && Process.GetCurrentProcess().SessionId == 0;
}
