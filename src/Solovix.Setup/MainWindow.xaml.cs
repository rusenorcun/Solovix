using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using Solovix.Core.Control;

namespace Solovix.Setup;

public partial class MainWindow : Window
{
    private bool _isTr;
    private bool _done;
    private int _page = 1;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

    private readonly SetupArguments _args;
    private int? _exitCode;

    public MainWindow() : this(SetupArguments.Parse([]))
    {
    }

    /// <summary>The wizard, pre-filled from the command line. With /silent it installs at once and shows only progress.</summary>
    public MainWindow(SetupArguments args)
    {
        _args = args;
        InitializeComponent();
        _isTr = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("tr", StringComparison.OrdinalIgnoreCase);

        SourceInitialized += (_, _) => ApplyWin11Chrome();

        DirBox.Text = args.InstallDirectory;
        TypeBoth.IsChecked = args.Type == InstallType.GuiAndTerminal;
        TypeGui.IsChecked = args.Type == InstallType.GuiOnly;
        TypeTerminal.IsChecked = args.Type == InstallType.TerminalOnly;
        StartMenuCheck.IsChecked = args.StartMenu;
        DesktopCheck.IsChecked = args.DesktopShortcut;
        StartupCheck.IsChecked = args.Autostart;
        PathCheck.IsChecked = args.AddToPath;
        LaunchCheck.IsChecked = args.LaunchAfterInstall;

        ApplyTexts();

        if (args.Ui == SetupUiLevel.Silent)
        {
            Loaded += (_, _) =>
            {
                ShowPage(2);
                Install_Click(this, new RoutedEventArgs());
            };
        }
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

    private void ApplyTexts()
    {
        Title = _isTr ? "Solovix Kurulum Sihirbazı" : "Solovix Setup";
        TitleText.Text = _isTr ? "Solovix Kurulumu" : "Install Solovix";
        SubtitleText.Text = _isTr
            ? "Yerel LLM yönlendiricisi ve VRAM koordinatörü"
            : "Local LLM router and VRAM coordinator";
        LangBtn.Content = _isTr ? "EN" : "TR";
        DirLabel.Text = _isTr ? "Kurulum klasörü" : "Install location";
        BrowseBtn.Content = _isTr ? "Gözat..." : "Browse...";
        StartMenuCheck.Content = _isTr ? "Başlat menüsü kısayolu ve kaldırıcı" : "Start menu shortcut and uninstaller";
        DesktopCheck.Content = _isTr ? "Masaüstü kısayolu" : "Desktop shortcut";
        TypeLabel.Text = _isTr ? "Kurulum türü" : "Install type";
        TypeBoth.Content = _isTr ? "Arayüz + Terminal (önerilen)" : "GUI + Terminal (recommended)";
        TypeBothHint.Text = _isTr
            ? "Masaüstü uygulaması, tepsi simgesi ve `solovix` komut satırı aracı."
            : "Desktop app, tray icon and the `solovix` command-line tool.";
        TypeGui.Content = _isTr ? "Yalnızca arayüz" : "GUI only";
        TypeGuiHint.Text = _isTr
            ? "Masaüstü uygulaması. Arka plan servisi yine kurulur."
            : "Desktop app. The background service is still installed.";
        TypeTerminal.Content = _isTr ? "Yalnızca terminal" : "Terminal only";
        TypeTerminalHint.Text = _isTr
            ? "`solovix` komutu, terminal arayüzü ve arka plan servisi. Kısayol oluşturulmaz."
            : "The `solovix` command, terminal UI and background service. No shortcuts.";
        StartupCheck.Content = _isTr ? "Windows açılınca Solovix'i başlat" : "Start Solovix with Windows";
        PathCheck.Content = _isTr ? "`solovix`'i PATH'e ekle" : "Add `solovix` to PATH";
        PathNote.Text = _isTr
            ? $"`solovix` terminalden doğrudan çağrılamaz. {Path.Combine(DirBox.Text.Trim(), "bin", "solovix.exe")} yolundan çalıştırın ya da sonra ekleyin: Ayarlar, `solovix path add` veya bin\\add-to-path.cmd."
            : $"`solovix` won't be callable from a terminal directly. Run {Path.Combine(DirBox.Text.Trim(), "bin", "solovix.exe")}, or add it later: Settings, `solovix path add` or bin\\add-to-path.cmd.";
        LaunchCheck.Content = _isTr ? "Kurulumdan sonra Solovix'i aç" : "Open Solovix when done";
        CancelBtn.Content = _isTr ? "İptal" : "Cancel";
        BackBtn.Content = _isTr ? "Geri" : "Back";
        if (!_done)
        {
            InstallBtn.Content = _page == 1 ? (_isTr ? "İleri" : "Next") : (_isTr ? "Kur" : "Install");
        }
        UpdateTypeDependent();
    }

    private void ToggleLang_Click(object sender, RoutedEventArgs e)
    {
        _isTr = !_isTr;
        ApplyTexts();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = _isTr ? "Kurulum Klasörünü Seçin" : "Select Install Folder",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };
        if (dlg.ShowDialog() == true)
        {
            DirBox.Text = dlg.FolderName.EndsWith("Solovix", StringComparison.OrdinalIgnoreCase)
                ? dlg.FolderName
                : Path.Combine(dlg.FolderName, "Solovix");
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        // Closed before the install finished: the launcher (and winget) see "cancelled by the user".
        // (App uses ShutdownMode.OnExplicitShutdown, otherwise WPF would end with 0 here.)
        System.Windows.Application.Current.Shutdown(_exitCode ?? (_done ? SetupExitCodes.Ok : SetupExitCodes.Cancelled));
    }

    private InstallType SelectedType => TypeTerminal.IsChecked == true ? InstallType.TerminalOnly
        : TypeGui.IsChecked == true ? InstallType.GuiOnly
        : InstallType.GuiAndTerminal;

    private void ShowPage(int page)
    {
        _page = page;
        Page1.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        Page2.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
        BackBtn.Visibility = page == 2 && !_done ? Visibility.Visible : Visibility.Collapsed;
        ApplyTexts();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => ShowPage(1);

    private void InstallType_Changed(object sender, RoutedEventArgs e) => UpdateTypeDependent();

    private void Path_Changed(object sender, RoutedEventArgs e) => UpdateTypeDependent();

    private void UpdateTypeDependent()
    {
        if (PathNote is null || DesktopCheck is null) return;
        PathNote.Visibility = PathCheck.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        // Terminal only creates no GUI shortcuts; the Start-menu entry then only holds the uninstaller.
        DesktopCheck.IsEnabled = InstallPlan.HasGui(SelectedType);
        LaunchCheck.Content = InstallPlan.HasGui(SelectedType)
            ? (_isTr ? "Kurulumdan sonra Solovix'i aç" : "Open Solovix when done")
            : (_isTr ? "Kurulumdan sonra servisi başlat" : "Start the service when done");
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_done)
        {
            Close();
            return;
        }
        if (_page == 1)
        {
            ShowPage(2);
            return;
        }

        InstallBtn.IsEnabled = false;
        BackBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        BrowseBtn.IsEnabled = false;
        DirBox.IsEnabled = false;

        try
        {
            var opts = new InstallOptions(
                InstallDirectory: DirBox.Text.Trim(),
                CreateStartMenuShortcuts: StartMenuCheck.IsChecked == true,
                CreateDesktopShortcut: DesktopCheck.IsChecked == true,
                StartWithWindows: StartupCheck.IsChecked == true,
                LaunchAfterInstall: LaunchCheck.IsChecked == true,
                InstallType: SelectedType,
                AddToPath: PathCheck.IsChecked == true);

            await InstallerEngine.InstallAsync(opts, (msg, pct) => Dispatcher.Invoke(() =>
            {
                StatusText.Text = msg;
                Progress.Value = pct;
            }));

            _done = true;
            if (_args.Ui == SetupUiLevel.Silent)
            {
                SetupLog.Write("done");
                _exitCode = SetupExitCodes.Ok;
                Close();
                return;
            }
            StatusText.Text = _isTr ? "Kurulum tamamlandı." : "Installation complete.";
            InstallBtn.IsEnabled = true;
            InstallBtn.Content = _isTr ? "Bitir" : "Finish";
            BackBtn.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            if (_args.Ui == SetupUiLevel.Silent)
            {
                SetupLog.Write("failed: " + ex);
                _exitCode = SetupExitCodes.Error;
                Close();
                return;
            }
            System.Windows.MessageBox.Show(ex.Message, "Solovix Setup", MessageBoxButton.OK, MessageBoxImage.Error);
            InstallBtn.IsEnabled = true;
            CancelBtn.IsEnabled = true;
            BackBtn.IsEnabled = true;
            BrowseBtn.IsEnabled = true;
            DirBox.IsEnabled = true;
        }
    }
}
