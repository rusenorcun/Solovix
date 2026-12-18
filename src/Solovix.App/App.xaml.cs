using System.IO;
using System.IO.Pipes;
using System.Windows;
using Microsoft.Win32;
using Solovix.App.Helpers;
using Solovix.App.Localization;
using Solovix.App.Themes;
using Solovix.App.Tray;
using Solovix.App.Services;
using Solovix.Core.Config;
using Solovix.Core.Control;

namespace Solovix.App;

public partial class App : System.Windows.Application
{
    // One app per daemon pipe: an app pointed at another daemon with SOLOVIX_PIPE (tests, portable use)
    // does not hand over to the installed app.
    private static readonly string InstanceSuffix = Environment.GetEnvironmentVariable("SOLOVIX_PIPE") is { Length: > 0 } p ? "_" + p : "";
    private static readonly string MutexName = @"Local\Solovix_SingleInstance_Mutex" + InstanceSuffix;
    private static readonly string PipeName = "Solovix_SingleInstance_Activate" + InstanceSuffix;

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _pipeCts;
    private DaemonConnection? _daemon;
    private ConfigPaths _paths = ConfigPaths.Default;
    private TrayIconManager? _tray;
    private MainWindow? _mainWindow;
    private bool _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Drawn by the CPU: the GPU driver is not loaded into this process (about 30 MB less private memory)
        // and the GUI of a VRAM coordinator holds no VRAM itself. The pages are plain enough to draw fast.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        _instanceMutex = new Mutex(true, MutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            TrySignalExistingInstance();
            Shutdown(0);
            return;
        }

        // SOLOVIX_DATA_DIR / SOLOVIX_RUN_DIR / SOLOVIX_PIPE point the app at another daemon (same as the CLI).
        var dataDir = Environment.GetEnvironmentVariable("SOLOVIX_DATA_DIR");
        var runDir = Environment.GetEnvironmentVariable("SOLOVIX_RUN_DIR");
        if (!string.IsNullOrWhiteSpace(dataDir) || !string.IsNullOrWhiteSpace(runDir))
        {
            _paths = new ConfigPaths(string.IsNullOrWhiteSpace(dataDir) ? ConfigPaths.DefaultDataDirectory : dataDir, string.IsNullOrWhiteSpace(runDir) ? null : runDir);
        }
        var pipe = Environment.GetEnvironmentVariable("SOLOVIX_PIPE");
        _daemon = new DaemonConnection(string.IsNullOrWhiteSpace(pipe) ? ControlPipe.DefaultName : pipe);

        // Language and theme from the files until the daemon answers (read only, nothing is written).
        var s = ReadSettingsQuietly();
        Loc.Instance.Language = s.Language;
        ThemeManager.Apply(s.Theme);

        _tray = new TrayIconManager(_daemon);
        _tray.OpenRequested += ShowMainWindow;
        _tray.ExitRequested += async () => await ExitApplicationAsync(stopDaemon: true);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _daemon.SettingsChanged += next => Dispatcher.InvokeAsync(() => ApplyUiSettings(next));

        StartActivationPipeListener();

        await EnsureDaemonAsync(showErrors: true);
        _daemon.Start();
        if (_daemon.Connected) ApplyUiSettings(_daemon.Settings);
        s = _daemon.Connected ? _daemon.Settings : s;

        var startMin = s.StartMinimized || e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (startMin) EnterTrayMode();
        else ShowMainWindow();
    }

    private MainWindow CreateMainWindow()
    {
        var window = new MainWindow(_daemon!);
        window.TrayMinimized += () =>
        {
            if (ReferenceEquals(_mainWindow, window)) _mainWindow = null;
            _tray?.ShowMinimizedBalloonIfFirstTime();
            EnterTrayMode();
        };
        window.CloseRequested += async () => await ExitApplicationAsync(stopDaemon: false);
        return window;
    }

    /// <summary>
    /// Only the tray is left: the daemon is polled rarely and the memory the window used is given back
    /// (a full GC, then the working set is trimmed once the window's resources are gone).
    /// </summary>
    private async void EnterTrayMode()
    {
        _daemon?.SetWindowVisible(false);
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (_mainWindow is null && !_exiting) MemoryTrim.Run();
    }

    private Solovix.Core.Models.AppSettings ReadSettingsQuietly()
    {
        try
        {
            return File.Exists(_paths.ConfigFile) ? new ConfigFileStore(_paths).Load().Settings : new Solovix.Core.Models.AppSettings();
        }
        catch
        {
            return new Solovix.Core.Models.AppSettings();
        }
    }

    private string? _appliedLanguage;
    private Solovix.Core.Models.AppThemeMode? _appliedTheme;

    /// <summary>Language and theme follow the settings, also when they are changed from the CLI.</summary>
    private void ApplyUiSettings(Solovix.Core.Models.AppSettings s)
    {
        if (_appliedLanguage != s.Language)
        {
            _appliedLanguage = s.Language;
            Loc.Instance.Language = s.Language;
        }
        if (_appliedTheme != s.Theme)
        {
            _appliedTheme = s.Theme;
            ThemeManager.Apply(s.Theme, _mainWindow);
        }
    }

    /// <summary>Starts solovix-daemon.exe when the pipe does not answer, then connects.</summary>
    public async Task<bool> EnsureDaemonAsync(bool showErrors)
    {
        if (_daemon is null) return false;
        var exe = SolovixLayout.Find(SolovixLayout.DaemonExeName, AppContext.BaseDirectory);
        string? error = null;
        if (exe is null)
        {
            if (!await _daemon.Client.PingAsync())
                error = string.Format(Loc.Instance["DaemonExeMissing"], SolovixLayout.DaemonExeName, AppContext.BaseDirectory);
        }
        else
        {
            var args = _paths.DataDirectory.Equals(ConfigPaths.DefaultDataDirectory, StringComparison.OrdinalIgnoreCase) && _daemon.PipeName == ControlPipe.DefaultName
                ? null
                : $"--data-dir \"{_paths.DataDirectory}\" --run-dir \"{_paths.RunDirectory}\" --pipe {_daemon.PipeName}";
            var r = await DaemonLauncher.EnsureRunningAsync(exe, _daemon.PipeName, TimeSpan.FromSeconds(15), args);
            if (!r.Ok) error = r.Error;
        }

        await _daemon.RefreshAsync(full: true);
        if (_daemon.Connected)
        {
            if (showErrors && _daemon.Status?.Gateway is { Running: false, Error: { Length: > 0 } gwErr })
            {
                System.Windows.MessageBox.Show(string.Format(Loc.Instance["GatewayStartFailed"], gwErr), "Solovix", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return true;
        }

        if (showErrors)
        {
            var detail = error ?? Loc.Instance["DaemonNoAnswer"];
            var errFile = Path.Combine(_paths.RunDirectory, "daemon-error.txt");
            if (File.Exists(errFile))
            {
                try { detail += "\n\n" + File.ReadAllText(errFile).Trim(); } catch { }
            }
            System.Windows.MessageBox.Show(string.Format(Loc.Instance["DaemonStartFailed"], detail), "Solovix", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        return false;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && _daemon is not null)
        {
            Dispatcher.Invoke(() => ThemeManager.Apply(_daemon.Settings.Theme, _mainWindow));
        }
    }

    public void ShowMainWindow()
    {
        if (_daemon is null || _exiting) return;
        _mainWindow ??= CreateMainWindow();
        _daemon.SetWindowVisible(true);
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
        if (_daemon is not null)
        {
            ThemeManager.Apply(_daemon.Settings.Theme, _mainWindow);
        }
    }

    /// <summary>
    /// Closes the GUI. With <paramref name="stopDaemon"/> (tray "Exit Solovix") the daemon is asked to shut
    /// down first (it restores engines it started); otherwise it keeps routing in the background.
    /// </summary>
    public async Task ExitApplicationAsync(bool stopDaemon)
    {
        if (_exiting) return;
        _exiting = true;

        if (stopDaemon && _daemon is not null)
        {
            try
            {
                if (await _daemon.Client.PingAsync())
                {
                    await _daemon.Client.ShutdownAsync();
                    var deadline = DateTime.UtcNow.AddSeconds(20);
                    while (DateTime.UtcNow < deadline && await _daemon.Client.PingAsync()) await Task.Delay(200);
                }
            }
            catch
            {
                // Exit anyway; `solovix stop --force` remains for a hung daemon.
            }
        }

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _pipeCts?.Cancel();

        if (_mainWindow is not null)
        {
            _mainWindow.AllowClose();
            _mainWindow.Close();
        }

        _tray?.Dispose();

        _daemon?.Dispose();

        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        Shutdown(0);
    }

    private void StartActivationPipeListener()
    {
        _pipeCts = new CancellationTokenSource();
        var ct = _pipeCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    Dispatcher.Invoke(ShowMainWindow);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(250, ct);
                }
            }
        }, ct);
    }

    private static void TrySignalExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1000);
            client.WriteByte(1);
        }
        catch
        {
            // Ignore if existing instance is closing
        }
    }
}
