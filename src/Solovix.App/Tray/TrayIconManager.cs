using System.Drawing;
using System.Windows.Forms;
using Solovix.App.Helpers;
using Solovix.App.Localization;
using Solovix.App.Services;

namespace Solovix.App.Tray;

public sealed class TrayIconManager : IDisposable
{
    private readonly DaemonConnection _daemon;
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _gamingItem;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _rescanItem;
    private readonly ToolStripMenuItem _exitItem;
    private Icon _currentIcon;
    private bool _balloonShown;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    public TrayIconManager(DaemonConnection daemon)
    {
        _daemon = daemon;
        _currentIcon = IconFactory.CreateTrayIcon(_daemon.GamingMode, _daemon.GatewayRunning);

        _openItem = new ToolStripMenuItem();
        _openItem.Font = new Font(_openItem.Font, FontStyle.Bold);
        _openItem.Click += (_, _) => OpenRequested?.Invoke();

        _gamingItem = new ToolStripMenuItem { CheckOnClick = false };
        _gamingItem.Click += async (_, _) =>
        {
            try { await _daemon.SetGamingAsync(!_daemon.GamingMode); } catch { }
        };

        _statusItem = new ToolStripMenuItem { Enabled = false };

        _rescanItem = new ToolStripMenuItem();
        _rescanItem.Click += async (_, _) =>
        {
            try { await _daemon.RescanAsync(); } catch { }
        };

        _exitItem = new ToolStripMenuItem();
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();

        var menu = new ContextMenuStrip();
        menu.Items.Add(_openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_gamingItem);
        menu.Items.Add(_statusItem);
        menu.Items.Add(_rescanItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _currentIcon,
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();

        // Status polls arrive on a pool thread; the menu belongs to the UI thread.
        _daemon.StatusChanged += () => System.Windows.Application.Current?.Dispatcher.InvokeAsync(RefreshIfChanged);
        Loc.Instance.PropertyChanged += (_, _) => RefreshState();

        RefreshState();
    }

    public void ShowMinimizedBalloonIfFirstTime()
    {
        if (_balloonShown) return;
        _balloonShown = true;
        _notifyIcon.ShowBalloonTip(
            2500,
            Loc.Instance["TrayMinimizedTitle"],
            Loc.Instance["TrayMinimizedBody"],
            ToolTipIcon.Info);
    }

    private (bool Gaming, bool Running, bool Connected, string Url) _shown;

    private void RefreshIfChanged()
    {
        if (_shown != (_daemon.GamingMode, _daemon.GatewayRunning, _daemon.Connected, _daemon.GatewayUrl)) RefreshState();
    }

    public void RefreshState()
    {
        var gaming = _daemon.GamingMode;
        var running = _daemon.GatewayRunning;
        _shown = (gaming, running, _daemon.Connected, _daemon.GatewayUrl);
        var loc = Loc.Instance;

        _openItem.Text = loc["TrayOpen"];
        _gamingItem.Text = loc["TrayGamingMode"];
        _gamingItem.Checked = gaming;
        _rescanItem.Text = loc["TrayRescan"];
        _exitItem.Text = loc["TrayExit"];

        var stateText = !_daemon.Connected ? loc["DaemonNotRunning"] : running ? _daemon.GatewayUrl : loc["GatewayStopped"];
        var gmSuffix = gaming ? $" · {loc["GamingModeTitle"]}: {loc["GamingModeOn"]}" : string.Empty;
        _statusItem.Text = $"{stateText}{gmSuffix}";

        var tip = $"Solovix · {stateText}{gmSuffix}";
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;

        var nextIcon = IconFactory.CreateTrayIcon(gaming, running);
        _notifyIcon.Icon = nextIcon;
        _currentIcon.Dispose();
        _currentIcon = nextIcon;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon.Dispose();
    }
}
