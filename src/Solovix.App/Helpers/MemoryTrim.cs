using System.Runtime;
using System.Runtime.InteropServices;

namespace Solovix.App.Helpers;

/// <summary>Gives memory back to Windows once the GUI lives only in the tray.</summary>
internal static class MemoryTrim
{
    public static void Run()
    {
        // Finalizers of the closed window (icons, HWND wrappers) run first, then one aggressive,
        // compacting GC gives the freed heap back to the OS.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        // Pages not touched again (most of WPF's start-up and layout code) stay out of the working set.
        SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);
}
