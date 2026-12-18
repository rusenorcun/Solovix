using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Takeover;

namespace Solovix.Daemon;

/// <summary>
/// solovix-daemon.exe: the windowless background host. `solovix start`, the GUI and the sign-in
/// Run value start this exe; `solovix daemon` runs the same host in the foreground of a console.
/// Exit codes: 0 stopped normally, 1 another daemon already runs, 2 start-up failed.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var options = DaemonArgs.Parse(args, Environment.ProcessPath);
        var host = DaemonHost.TryAcquire(options);
        if (host is null) return 1;

        using var sessionWatch = WindowsSessionWatcher.Start(host);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => host.StopAsync().Wait(TimeSpan.FromSeconds(20));
        try
        {
            await host.StartAsync();
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(options.Paths.RunDirectory);
                File.WriteAllText(Path.Combine(options.Paths.RunDirectory, "daemon-error.txt"), $"{DateTimeOffset.Now:O}\n{ex}");
            }
            catch
            {
            }
            await host.DisposeAsync();
            return 2;
        }
        await host.WaitForShutdownAsync();
        return 0;
    }
}

/// <summary>
/// Listens for Windows logoff / shutdown on a hidden window (`WM_ENDSESSION`) so the daemon restores engine
/// settings without restarting engines that Windows is already closing. The daemon is a WinExe with no console,
/// so console control events never reach it.
/// </summary>
internal sealed class WindowsSessionWatcher : IDisposable
{
    private const uint WmQueryEndSession = 0x0011;
    private const uint WmEndSession = 0x0016;
    private const uint WmClose = 0x0010;
    private const uint WmQuit = 0x0012;

    private static DaemonHost? s_host;
    private IntPtr _hwnd;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Msg lpmsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    private WindowsSessionWatcher(DaemonHost host)
    {
        s_host = host;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => RunMessageLoop(ready)) { IsBackground = true, Name = "SolovixSessionWatch" };
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    public static WindowsSessionWatcher Start(DaemonHost host) => new(host);

    private unsafe void RunMessageLoop(ManualResetEventSlim ready)
    {
        const string className = "SolovixDaemonSessionWindow";
        var classNamePtr = Marshal.StringToHGlobalUni(className);
        try
        {
            var wc = new WndClassExW
            {
                cbSize = (uint)sizeof(WndClassExW),
                lpfnWndProc = &WndProc,
                hInstance = GetModuleHandleW(null),
                lpszClassName = classNamePtr
            };
            RegisterClassExW(ref wc);
            _hwnd = CreateWindowExW(0, className, "SolovixSession", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(classNamePtr);
            ready.Set();
        }

        if (_hwnd == IntPtr.Zero) return;
        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WmQuit) break;
            DispatchMessageW(ref msg);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmQueryEndSession:
                // Only a question: another program can still cancel the shutdown, so nothing is marked yet.
                return new IntPtr(1);
            case WmEndSession:
                // wParam = 0: the shutdown was cancelled and the daemon keeps running as before.
                // A daemon the boot task started (session 0) outlives sign-outs; only shutdown ends it.
                if (wParam != IntPtr.Zero && !(IsSignOut(lParam) && WindowsSession.HasNoDesktop) && s_host is { } host)
                {
                    host.NotifyWindowsSessionEnding();
                    try { host.StopAsync().Wait(TimeSpan.FromSeconds(8)); } catch (AggregateException) { }
                }
                return IntPtr.Zero;
            case WmClose:
                DestroyWindow(hWnd);
                PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private const long EndSessionLogoff = 0x80000000;

    private static bool IsSignOut(IntPtr lParam) => (lParam.ToInt64() & EndSessionLogoff) != 0;

    public void Dispose()
    {
        var hwnd = Interlocked.Exchange(ref _hwnd, IntPtr.Zero);
        if (hwnd != IntPtr.Zero) PostMessageW(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        s_host = null;
    }
}

/// <summary>Optional overrides (used by tests and diagnostics): --data-dir, --run-dir, --pipe, --port.</summary>
public static class DaemonArgs
{
    public static DaemonHostOptions Parse(string[] args, string? exePath)
    {
        string? Get(string name)
        {
            var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        var dataDir = Get("--data-dir");
        var runDir = Get("--run-dir");
        var pipe = Get("--pipe");
        var port = int.TryParse(Get("--port"), out var p) ? p : (int?)null;
        return new DaemonHostOptions
        {
            Paths = dataDir is null ? ConfigPaths.Default : new ConfigPaths(dataDir, runDir),
            PipeName = pipe ?? ControlPipe.DefaultName,
            MutexName = ControlPipe.MutexNameFor(pipe ?? ControlPipe.DefaultName),
            GatewayPortOverride = port,
            ExePath = exePath
        };
    }
}
