using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Solovix.Uninstall;

public partial class MainWindow : Window
{
    private readonly bool _isTr;
    private bool _finished;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

    public MainWindow()
    {
        InitializeComponent();
        _isTr = DetectTurkish();

        SourceInitialized += (_, _) => ApplyWin11Chrome();

        Title = _isTr ? "Solovix Kaldır" : "Uninstall Solovix";
        TitleText.Text = Title;
        SubtitleText.Text = _isTr
            ? "Solovix uygulamasını, kısayollarını ve sistem kayıtlarını bilgisayarınızdan kaldırır."
            : "Removes Solovix, its shortcuts, and system registration from your computer.";
        InstallPathText.Text = (_isTr ? "Kurulum konumu: " : "Install location: ") + UninstallerEngine.ResolveInstallDirectory();
        DeleteDataCheck.Content = _isTr
            ? "Kullanıcı ayarlarını ve log dosyalarını da sil (%APPDATA%\\Solovix)"
            : "Also delete user settings and logs (%APPDATA%\\Solovix)";
        CancelBtn.Content = _isTr ? "İptal" : "Cancel";
        UninstallBtn.Content = _isTr ? "Kaldır" : "Uninstall";
    }

    private void ApplyWin11Chrome()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var dark = (key?.GetValue("AppsUseLightTheme") is int v && v == 0) ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            var mica = 2;
            _ = DwmSetWindowAttribute(hwnd, 38, ref mica, sizeof(int));
        }
        catch { }
    }

    private static bool DetectTurkish()
    {
        try
        {
            var settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Solovix",
                "settings.json");
            if (File.Exists(settingsPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (doc.RootElement.TryGetProperty("language", out var lp))
                {
                    return lp.GetString() == "tr";
                }
            }
        }
        catch { }
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("tr", StringComparison.OrdinalIgnoreCase);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            Close();
            return;
        }

        UninstallBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        DeleteDataCheck.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;

        var purge = DeleteDataCheck.IsChecked == true;
        await UninstallerEngine.RunAsync(purge, msg => Dispatcher.Invoke(() => StatusText.Text = msg));

        Progress.IsIndeterminate = false;
        Progress.Value = 100;
        StatusText.Text = _isTr ? "Solovix başarıyla kaldırıldı." : "Solovix was uninstalled successfully.";
        _finished = true;
        UninstallBtn.IsEnabled = true;
        UninstallBtn.Content = _isTr ? "Kapat" : "Close";
    }
}
