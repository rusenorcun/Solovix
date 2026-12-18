using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Solovix.Core.Control;

/// <summary>
/// Where the Solovix executables live. Installed layout: &lt;install&gt;\Solovix.App.exe and
/// &lt;install&gt;\bin\solovix.exe + solovix-daemon.exe. Dev builds copy the same bin\ next to the app.
/// </summary>
public static class SolovixLayout
{
    public const string CliExeName = "solovix.exe";
    public const string DaemonExeName = "solovix-daemon.exe";
    public const string GuiExeName = "Solovix.App.exe";

    /// <summary>Finds an exe in: the given folder, its bin\ subfolder, its parent (when in bin\), SOLOVIX_BIN, then PATH.</summary>
    public static string? Find(string exeName, string? startDirectory = null)
    {
        var dirs = new List<string>();
        var start = startDirectory ?? AppContext.BaseDirectory;
        dirs.Add(start);
        dirs.Add(Path.Combine(start, "bin"));
        var parent = Directory.GetParent(start.TrimEnd('\\', '/'))?.FullName;
        if (parent is not null)
        {
            dirs.Add(parent);
            dirs.Add(Path.Combine(parent, "bin"));
        }
        if (Environment.GetEnvironmentVariable("SOLOVIX_BIN") is { Length: > 0 } env) dirs.Add(env);
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries));

        foreach (var d in dirs)
        {
            try
            {
                var candidate = Path.Combine(d.Trim().Trim('"'), exeName);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }
}

/// <summary>Starts the background daemon detached from the caller (no window, survives the terminal) and waits for its pipe.</summary>
public static class DaemonLauncher
{
    public sealed record LaunchResult(bool Ok, bool AlreadyRunning, int? Pid, string? Error);

    public static async Task<LaunchResult> EnsureRunningAsync(string daemonExe, string pipeName, TimeSpan timeout, string? arguments = null, CancellationToken ct = default)
    {
        using var client = new ControlClient(pipeName);
        if (await client.PingAsync(ct)) return new LaunchResult(true, true, null, null);
        if (!File.Exists(daemonExe)) return new LaunchResult(false, false, null, $"Not found: {daemonExe}");

        int pid;
        try
        {
            pid = StartDetached(daemonExe, arguments ?? string.Empty);
        }
        catch (Win32Exception ex)
        {
            return new LaunchResult(false, false, null, ex.Message);
        }

        System.Diagnostics.Process? proc = null;
        try { proc = System.Diagnostics.Process.GetProcessById(pid); } catch (ArgumentException) { }
        using var _ = proc;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200, ct);
            if (await client.PingAsync(ct)) return new LaunchResult(true, false, pid, null);
            if (proc is null ? !IsAlive(pid) : proc.HasExited)
            {
                // A second daemon exits at once when one already owns the mutex; it may just be starting.
                if (await client.PingAsync(ct)) return new LaunchResult(true, true, null, null);
                var code = proc is null ? (int?)null : SafeExitCode(proc);
                var why = code switch
                {
                    1 => "another Solovix daemon is already running for this user",
                    2 => "it could not start (see daemon-error.txt in the run folder)",
                    null => "unknown exit code",
                    _ => $"exit code {code}"
                };
                return new LaunchResult(false, false, pid, $"The daemon exited during start-up: {why}.");
            }
        }
        return new LaunchResult(false, false, pid, $"The daemon did not answer within {timeout.TotalSeconds:0} s.");
    }

    private static int? SafeExitCode(System.Diagnostics.Process p)
    {
        try { return p.ExitCode; } catch (InvalidOperationException) { return null; }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
        IntPtr env, string? cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    /// <summary>CreateProcess with no window, its own process group and (when allowed) outside the caller's job object.</summary>
    public static int StartDetached(string exe, string arguments)
    {
        const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
        const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
        const uint DETACHED_PROCESS = 0x00000008;

        var cwd = Path.GetDirectoryName(exe);
        foreach (var flags in new[] { CREATE_NEW_PROCESS_GROUP | DETACHED_PROCESS | CREATE_BREAKAWAY_FROM_JOB, CREATE_NEW_PROCESS_GROUP | DETACHED_PROCESS })
        {
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
            var cmd = new StringBuilder($"\"{exe}\" {arguments}".TrimEnd());
            if (CreateProcessW(exe, cmd, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, cwd, ref si, out var pi))
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return pi.dwProcessId;
            }
            var err = Marshal.GetLastWin32Error();
            if (err != 5) throw new Win32Exception(err); // 5 = access denied: the job forbids breakaway, retry inside it
        }
        throw new Win32Exception(5);
    }
}
