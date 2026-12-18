using System.ComponentModel;
using System.Windows;
using Solovix.App.Helpers;
using Solovix.App.Themes;
using Solovix.App.Views;
using Solovix.App.Services;

namespace Solovix.App;

/// <summary>
/// The main window. Pages are made when first opened. Closing it to the tray closes it for good (the app
/// makes a new one when it is opened again), so a GUI living in the tray holds no pages in memory.
/// </summary>
public partial class MainWindow : Window
{
    private readonly DaemonConnection _daemon;
    private DashboardView? _dashboard;
    private EnginesView? _engines;
    private ConnectionsView? _connections;
    private RequestLogsView? _reqLogs;
    private LifecycleLogsView? _lifeLogs;
    private SettingsView? _settings;
    private bool _allowClose;

    /// <summary>Raised after the window closed to the tray.</summary>
    public event Action? TrayMinimized;

    /// <summary>Raised when the window closes for good while the tray is not wanted (the daemon keeps running).</summary>
    public event Action? CloseRequested;

    public MainWindow(DaemonConnection daemon)
    {
        _daemon = daemon;
        InitializeComponent();

        Icon = IconFactory.CreateWindowIcon();
        SourceInitialized += (_, _) => Win11WindowHelper.ApplyMicaBackdrop(this, ThemeManager.IsCurrentlyDark, "AppWindowBgBrush");

        ContentHost.Content = _dashboard = new DashboardView(_daemon);
    }

    public void AllowClose() => _allowClose = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        // X never stops routing: the daemon keeps running. With "minimize to tray" (default) the window
        // closes and the app stays in the tray; without it the whole GUI closes.
        if (!_allowClose && !_daemon.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            CloseRequested?.Invoke();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (!_allowClose) TrayMinimized?.Invoke();
    }

    /// <summary>Each page refreshes itself when it is shown (its Loaded event).</summary>
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (ContentHost is null) return;

        if (ReferenceEquals(sender, NavDashboard)) ContentHost.Content = _dashboard ??= new DashboardView(_daemon);
        else if (ReferenceEquals(sender, NavEngines)) ContentHost.Content = _engines ??= new EnginesView(_daemon);
        else if (ReferenceEquals(sender, NavConnections)) ContentHost.Content = _connections ??= new ConnectionsView(_daemon);
        else if (ReferenceEquals(sender, NavReqLogs)) ContentHost.Content = _reqLogs ??= new RequestLogsView(_daemon);
        else if (ReferenceEquals(sender, NavLifeLogs)) ContentHost.Content = _lifeLogs ??= new LifecycleLogsView(_daemon);
        else if (ReferenceEquals(sender, NavSettings)) ContentHost.Content = _settings ??= new SettingsView(_daemon);
    }
}
