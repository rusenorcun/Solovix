using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Solovix.App.Helpers;

public static class Win11WindowHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmSbtNone = 1;
    private const int DwmSbtMainWindow = 2; // Mica
    private const int DwmwcpRound = 2;

    // DWMWA_SYSTEMBACKDROP_TYPE is honoured from Windows 11 22H2 (build 22621).
    private const int MicaMinBuild = 22621;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    public static bool IsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int i) return i == 0;
        }
        catch
        {
            // Default to dark if unavailable
        }
        return true;
    }

    /// <summary>Windows "Transparency effects" switch; Mica is pointless (and drawn opaque) when it is off.</summary>
    private static bool IsTransparencyEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("EnableTransparency") is int i) return i != 0;
        }
        catch
        {
            // Assume enabled
        }
        return true;
    }

    public static bool IsMicaSupported =>
        Environment.OSVersion.Version.Build >= MicaMinBuild &&
        IsTransparencyEnabled() &&
        !SystemParameters.HighContrast;

    /// <summary>Dark title bar, rounded corners. Dialogs use this; they keep their opaque background.</summary>
    public static void ApplyWin11Chrome(Window window, bool isDark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        try
        {
            var dark = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

            var round = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        }
        catch
        {
            // Older Windows builds ignore unsupported attributes cleanly
        }
    }

    /// <summary>
    /// Turns on the Mica backdrop and makes the window's own background transparent so it shows
    /// through the translucent sidebar/content brushes. On Windows 10, with transparency effects off,
    /// in high contrast, or if DWM refuses, the window keeps the solid <paramref name="fallbackBrushKey"/>.
    /// </summary>
    public static bool ApplyMicaBackdrop(Window window, bool isDark, string fallbackBrushKey)
    {
        ApplyWin11Chrome(window, isDark);

        var hwnd = new WindowInteropHelper(window).Handle;
        var ok = false;
        if (hwnd != IntPtr.Zero && IsMicaSupported)
        {
            try
            {
                var mica = DwmSbtMainWindow;
                ok = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref mica, sizeof(int)) == 0;
                if (ok)
                {
                    var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                    ok = DwmExtendFrameIntoClientArea(hwnd, ref margins) == 0;
                }
                if (ok && HwndSource.FromHwnd(hwnd) is { CompositionTarget: not null } src)
                {
                    src.CompositionTarget.BackgroundColor = System.Windows.Media.Colors.Transparent;
                }
                else
                {
                    ok = false;
                }
            }
            catch
            {
                ok = false;
            }

            if (!ok)
            {
                try
                {
                    var none = DwmSbtNone;
                    _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref none, sizeof(int));
                }
                catch
                {
                    // Ignore
                }
            }
        }

        if (ok)
        {
            window.Background = System.Windows.Media.Brushes.Transparent;
        }
        else
        {
            window.SetResourceReference(Window.BackgroundProperty, fallbackBrushKey);
        }
        return ok;
    }
}
