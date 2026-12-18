using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Solovix.Bootstrapper;

/// <summary>
/// Win32 TaskDialog: questions, messages with a clickable link, and a progress dialog driven by background work.
/// No WPF/WinForms, so the launcher stays a small NativeAOT exe. Falls back to MessageBox if comctl32 v6 is missing.
/// </summary>
internal static unsafe class Dialogs
{
    public const string Title = "Solovix Setup";

    public static bool Turkish { get; } = (GetUserDefaultUILanguage() & 0x3FF) == 0x1F;

    public static string L(string tr, string en) => Turkish ? tr : en;

    public enum Icon
    {
        None = 0,
        Warning = 0xFFFF,
        Error = 0xFFFE,
        Information = 0xFFFD,
        Shield = 0xFFFC
    }

    /// <summary>Yes/No question. Returns true for Yes.</summary>
    public static bool Ask(string instruction, string content, Icon icon = Icon.Shield)
        => Show(instruction, content, null, icon, TDCBF_YES_BUTTON | TDCBF_NO_BUTTON, defaultButton: IDYES) == IDYES;

    /// <summary>A message; <paramref name="link"/> (https only) is shown as a clickable link that opens in the browser.</summary>
    public static void Message(string instruction, string content, Icon icon = Icon.Information, string? link = null)
        => Show(instruction, content, link, icon, TDCBF_CLOSE_BUTTON, defaultButton: IDCLOSE);

    private static int Show(string instruction, string content, string? link, Icon icon, int buttons, int defaultButton)
    {
        try
        {
            var text = link is null ? content : $"{content}\n\n<a href=\"{link}\">{link}</a>";
            fixed (char* title = Title)
            fixed (char* main = instruction)
            fixed (char* body = text)
            {
                var cfg = new TASKDIALOGCONFIG
                {
                    cbSize = (uint)Unsafe.SizeOf<TASKDIALOGCONFIG>(),
                    dwFlags = TDF_ENABLE_HYPERLINKS | TDF_ALLOW_DIALOG_CANCELLATION | TDF_POSITION_RELATIVE_TO_WINDOW,
                    dwCommonButtons = buttons,
                    pszWindowTitle = (IntPtr)title,
                    hMainIcon = (IntPtr)(int)icon,
                    pszMainInstruction = (IntPtr)main,
                    pszContent = (IntPtr)body,
                    nDefaultButton = defaultButton,
                    pfCallback = (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr, int>)&MessageCallback
                };
                Check(TaskDialogIndirect(ref cfg, out var pressed, out _, out _));
                return pressed;
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or COMException)
        {
            var plain = link is null ? content : content + "\n\n" + link;
            var flags = (buttons & TDCBF_YES_BUTTON) != 0 ? MB_YESNO : MB_OK;
            flags |= icon switch { Icon.Error => MB_ICONERROR, Icon.Warning => MB_ICONWARNING, _ => MB_ICONINFORMATION };
            var r = MessageBoxW(IntPtr.Zero, instruction + "\n\n" + plain, Title, flags);
            return r == 6 ? IDYES : r == 7 ? IDNO : IDCLOSE;
        }
    }

    [UnmanagedCallersOnly]
    private static int MessageCallback(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr refData)
    {
        if (msg == TDN_HYPERLINK_CLICKED) OpenLink(Marshal.PtrToStringUni(lParam));
        return 0;
    }

    public static void OpenLink(string? url)
    {
        // Only our own https links are ever shown.
        if (url is null || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        ShellExecuteW(IntPtr.Zero, "open", url, null, null, 1);
    }

    // progress

    /// <summary>State shared between the progress dialog (UI thread) and the work it waits for.</summary>
    public sealed class Progress
    {
        public volatile int Percent = -1;         // -1 = marquee (unknown)
        public volatile string? Text;
        public volatile bool Done;
        public readonly CancellationTokenSource Cancel = new();
        public bool CanCancel;
    }

    private static Progress? _current;

    /// <summary>Runs <paramref name="work"/> while a progress dialog is shown; returns when the work has finished.</summary>
    public static T RunWithProgress<T>(string instruction, string content, bool canCancel, Func<Progress, Task<T>> work)
    {
        var p = new Progress { CanCancel = canCancel, Text = content };
        var task = Background.Start(p, work);

        _current = p;
        try
        {
            fixed (char* title = Title)
            fixed (char* main = instruction)
            fixed (char* body = content)
            {
                var cfg = new TASKDIALOGCONFIG
                {
                    cbSize = (uint)Unsafe.SizeOf<TASKDIALOGCONFIG>(),
                    dwFlags = TDF_SHOW_PROGRESS_BAR | TDF_CALLBACK_TIMER | TDF_POSITION_RELATIVE_TO_WINDOW | (canCancel ? TDF_ALLOW_DIALOG_CANCELLATION : 0),
                    dwCommonButtons = TDCBF_CANCEL_BUTTON,
                    pszWindowTitle = (IntPtr)title,
                    pszMainInstruction = (IntPtr)main,
                    pszContent = (IntPtr)body,
                    pfCallback = (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr, int>)&ProgressCallback,
                    cxWidth = 260
                };
                Check(TaskDialogIndirect(ref cfg, out _, out _, out _));
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or COMException)
        {
            // No TaskDialog: just wait.
        }
        finally
        {
            _current = null;
        }
        return task.GetAwaiter().GetResult();
    }

    private static string? _shownText;
    private static int _shownPercent = int.MinValue;

    [UnmanagedCallersOnly]
    private static int ProgressCallback(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr refData)
    {
        var p = _current;
        if (p is null) return 0;
        switch (msg)
        {
            case TDN_CREATED:
                _shownText = p.Text;
                _shownPercent = int.MinValue;
                if (!p.CanCancel) SendMessageW(hwnd, TDM_ENABLE_BUTTON, IDCANCEL, IntPtr.Zero);
                Update(hwnd, p);
                break;
            case TDN_TIMER:
                if (p.Done)
                {
                    SendMessageW(hwnd, TDM_CLICK_BUTTON, IDCANCEL, IntPtr.Zero);
                    break;
                }
                Update(hwnd, p);
                break;
            case TDN_BUTTON_CLICKED:
                if (p.Done) return 0;
                if (!p.CanCancel) return 1; // S_FALSE: keep the dialog open
                p.Cancel.Cancel();
                return 1;                   // closes once the work has noticed the cancellation
        }
        return 0;
    }

    private static void Update(IntPtr hwnd, Progress p)
    {
        var percent = p.Percent;
        if (percent != _shownPercent)
        {
            if (percent < 0)
            {
                SendMessageW(hwnd, TDM_SET_MARQUEE_PROGRESS_BAR, 1, IntPtr.Zero);
                SendMessageW(hwnd, TDM_SET_PROGRESS_BAR_MARQUEE, 1, IntPtr.Zero);
            }
            else
            {
                if (_shownPercent < 0) SendMessageW(hwnd, TDM_SET_MARQUEE_PROGRESS_BAR, 0, IntPtr.Zero);
                SendMessageW(hwnd, TDM_SET_PROGRESS_BAR_POS, Math.Clamp(percent, 0, 100), IntPtr.Zero);
            }
            _shownPercent = percent;
        }
        var text = p.Text;
        if (text is not null && !ReferenceEquals(text, _shownText))
        {
            fixed (char* t = text) SendMessageW(hwnd, TDM_SET_ELEMENT_TEXT, TDE_CONTENT, (IntPtr)t);
            _shownText = text;
        }
    }

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    // interop

    private const int TDF_ENABLE_HYPERLINKS = 0x0001;
    private const int TDF_ALLOW_DIALOG_CANCELLATION = 0x0008;
    private const int TDF_SHOW_PROGRESS_BAR = 0x0200;
    private const int TDF_CALLBACK_TIMER = 0x0800;
    private const int TDF_POSITION_RELATIVE_TO_WINDOW = 0x1000;

    private const int TDCBF_YES_BUTTON = 0x02;
    private const int TDCBF_NO_BUTTON = 0x04;
    private const int TDCBF_CANCEL_BUTTON = 0x08;
    private const int TDCBF_CLOSE_BUTTON = 0x20;

    private const int IDCANCEL = 2;
    private const int IDYES = 6;
    private const int IDNO = 7;
    private const int IDCLOSE = 8;

    private const uint TDN_CREATED = 0;
    private const uint TDN_BUTTON_CLICKED = 2;
    private const uint TDN_HYPERLINK_CLICKED = 3;
    private const uint TDN_TIMER = 4;

    private const uint WM_USER = 0x0400;
    private const uint TDM_CLICK_BUTTON = WM_USER + 102;
    private const uint TDM_SET_MARQUEE_PROGRESS_BAR = WM_USER + 103;
    private const uint TDM_SET_PROGRESS_BAR_POS = WM_USER + 106;
    private const uint TDM_SET_PROGRESS_BAR_MARQUEE = WM_USER + 107;
    private const uint TDM_SET_ELEMENT_TEXT = WM_USER + 108;
    private const uint TDM_ENABLE_BUTTON = WM_USER + 111;
    private const int TDE_CONTENT = 0;

    private const uint MB_OK = 0x0, MB_YESNO = 0x4, MB_ICONERROR = 0x10, MB_ICONWARNING = 0x30, MB_ICONINFORMATION = 0x40;

    [StructLayout(LayoutKind.Sequential, Pack = 1)] // commctrl.h packs the TaskDialog structs to 1 on every platform
    private struct TASKDIALOGCONFIG
    {
        public uint cbSize;
        public IntPtr hwndParent;
        public IntPtr hInstance;
        public int dwFlags;
        public int dwCommonButtons;
        public IntPtr pszWindowTitle;
        public IntPtr hMainIcon;
        public IntPtr pszMainInstruction;
        public IntPtr pszContent;
        public uint cButtons;
        public IntPtr pButtons;
        public int nDefaultButton;
        public uint cRadioButtons;
        public IntPtr pRadioButtons;
        public int nDefaultRadioButton;
        public IntPtr pszVerificationText;
        public IntPtr pszExpandedInformation;
        public IntPtr pszExpandedControlText;
        public IntPtr pszCollapsedControlText;
        public IntPtr hFooterIcon;
        public IntPtr pszFooter;
        public IntPtr pfCallback;
        public IntPtr lpCallbackData;
        public uint cxWidth;
    }

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern int TaskDialogIndirect(ref TASKDIALOGCONFIG config, out int button, out int radioButton, out int verificationChecked);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, nint wParam, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr ShellExecuteW(IntPtr hwnd, string verb, string file, string? args, string? dir, int show);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern ushort GetUserDefaultUILanguage();
}

/// <summary>Starts the work behind a progress dialog (outside the unsafe class: async code cannot live there).</summary>
internal static class Background
{
    public static Task<T> Start<T>(Dialogs.Progress p, Func<Dialogs.Progress, Task<T>> work) => Task.Run(async () =>
    {
        try
        {
            return await work(p);
        }
        finally
        {
            p.Done = true;
        }
    });
}
