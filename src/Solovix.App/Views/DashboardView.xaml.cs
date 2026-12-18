using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Solovix.App.Helpers;
using Solovix.App.Localization;
using Solovix.App.Services;
using Solovix.Core.Control;
using Solovix.Core.Models;

namespace Solovix.App.Views;

public partial class DashboardView : System.Windows.Controls.UserControl
{
    public sealed record QueueRowVm(string Summary, string Meta);

    public sealed record PinnedChipVm(
        string Mapping,
        string StatusText,
        System.Windows.Media.Brush StatusFg,
        System.Windows.Media.Brush DotFill,
        string Tip);

    public sealed record LoadedModelRowVm(
        LoadedModelDto Model,
        string ModelName,
        string Subtitle,
        string ResidencyLabel,
        System.Windows.Media.Brush ResidencyFg,
        System.Windows.Media.Brush ResidencyBg,
        Visibility CanPark,
        Visibility CanLoad,
        string UnloadLabel,
        Visibility CanUnload);

    private readonly DaemonConnection _daemon;
    private bool _suppressGamingEvent;

    public DashboardView(DaemonConnection daemon)
    {
        _daemon = daemon;
        InitializeComponent();

        // Every daemon poll raises StatusChanged, so no timer of its own is needed.
        Loaded += async (_, _) => await RefreshAsync();
        Action refresh = () => Dispatcher.InvokeAsync(RefreshAsync);
        System.ComponentModel.PropertyChangedEventHandler languageChanged = (_, _) => refresh();
        ViewEvents.WhileLoaded(this,
            () => { _daemon.StatusChanged += refresh; Loc.Instance.PropertyChanged += languageChanged; },
            () => { _daemon.StatusChanged -= refresh; Loc.Instance.PropertyChanged -= languageChanged; });
    }

    public Task RefreshAsync()
    {
        var loc = Loc.Instance;
        var s = _daemon.Settings;
        var st = _daemon.Status;
        var connected = _daemon.Connected;
        var running = _daemon.GatewayRunning;

        GatewayStatusText.Text = !connected ? loc["DaemonNotRunning"] : running ? loc["GatewayRunning"] : loc["GatewayStopped"];
        GatewayStatusText.Foreground = (System.Windows.Media.Brush)FindResource(running ? "SuccessBrush" : "DangerBrush");
        GatewayStatusPill.Background = (System.Windows.Media.Brush)FindResource(running ? "SuccessBgBrush" : "DangerBgBrush");
        GatewayUrlText.Text = _daemon.GatewayUrl;
        GatewayUrlText.ToolTip = connected && !running ? st?.Gateway.Error : null;
        ToggleGatewayBtn.Content = running ? loc["GatewayStop"] : loc["GatewayStart"];

        // Pinned ports under the URL, plus the summary tile
        var pins = s.PinnedListeners.OrderBy(p => p.Port).ToList();
        var chips = pins.Select(p =>
        {
            var ps = PinnedPorts.GetStatus(_daemon, p);
            var fg = (System.Windows.Media.Brush)FindResource(ps.FgKey);
            var name = string.IsNullOrWhiteSpace(p.Name) ? "" : $"{p.Name}\n";
            return new PinnedChipVm(
                Mapping: PinnedPorts.Mapping(p),
                StatusText: ps.Text,
                StatusFg: fg,
                DotFill: fg,
                Tip: string.IsNullOrWhiteSpace(ps.Tip) ? $"{name}{ps.Text}" : $"{name}{ps.Text}: {ps.Tip}");
        }).ToList();
        PinnedChips.ItemsSource = chips;
        PinnedChips.Visibility = chips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var enabledPins = pins.Count(p => p.Enabled);
        var listeningPins = pins.Count(p => PinnedPorts.GetStatus(_daemon, p).State == PinnedPorts.State.Listening);
        SummaryPinnedText.Text = pins.Count == 0
            ? loc["SummaryPinnedNone"]
            : string.Format(loc["SummaryPinnedListening"], listeningPins, enabledPins);
        SummaryPinnedText.FontSize = pins.Count == 0 ? 15 : 22;

        _suppressGamingEvent = true;
        var gm = _daemon.GamingMode;
        GamingToggle.IsChecked = gm;
        GamingToggle.IsEnabled = connected;
        GamingActivePill.Visibility = gm ? Visibility.Visible : Visibility.Collapsed;
        _suppressGamingEvent = false;

        // Memory
        var mem = st?.Memory;
        if (mem is { HasGpu: true, TotalVramMb: > 0 })
        {
            var usedGb = mem.UsedVramMb / 1024.0;
            var totalGb = mem.TotalVramMb / 1024.0;
            VramProgress.Value = Math.Clamp(usedGb / totalGb * 100.0, 0, 100);
            VramValueText.Text = $"{usedGb:F1} / {totalGb:F1} GB";
            GpuNameText.Text = mem.Gpu;
        }
        else
        {
            VramProgress.Value = 0;
            VramValueText.Text = "N/A";
            GpuNameText.Text = mem is null ? "" : loc["NoGpuDetected"];
        }

        if (mem is { TotalRamMb: > 0 })
        {
            var usedGb = Math.Max(0, mem.TotalRamMb - mem.AvailableRamMb) / 1024.0;
            var totalGb = mem.TotalRamMb / 1024.0;
            RamProgress.Value = Math.Clamp(usedGb / totalGb * 100.0, 0, 100);
            RamValueText.Text = $"{usedGb:F1} / {totalGb:F1} GB";
        }

        SafeParkStatusText.Text = s.SafeParkingEnabled
            ? $"{loc["SafeParkingActive"]} (±{s.MemorySafetyMarginMb} MB)"
            : loc["SafeParkingInactive"];

        // Queue & active request
        var policyText = s.QueuePolicy switch
        {
            QueuePolicy.StrictFifo => loc["QueuePolicyFifo"],
            QueuePolicy.LoadedModelPriority => loc["QueuePolicyLoaded"],
            QueuePolicy.EngineAffinity => loc["QueuePolicyAffinity"],
            QueuePolicy.SmallestModelFirst => loc["QueuePolicySmallest"],
            _ => s.QueuePolicy.ToString()
        };
        QueuePolicyBadge.Text = $"{loc["PolicyLabel"]}: {policyText}";

        if (st?.Active is { } active)
        {
            var prio = active.Prioritized ? $" · [{loc["PrioritizedBadge"]}]" : "";
            ActiveRequestText.Text = $"#{active.ReqId} · {active.Model} ({DisplayText.EngineName(active.Engine)}) · {active.Client}{prio}";
            ActiveRequestText.Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush");
        }
        else
        {
            ActiveRequestText.Text = loc["NoActiveRequest"];
            ActiveRequestText.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        }

        var queueRows = (st?.Queue ?? []).Select(q =>
            new QueueRowVm($"#{q.ReqId} · {q.Model} ({DisplayText.EngineName(q.Engine)})", $"{q.Client} · {q.SkipCount} {loc["QueueSkips"]}")).ToList();
        QueueListControl.ItemsSource = queueRows;
        EmptyQueueText.Text = queueRows.Count == 0 ? loc["NoQueuedRequests"] : string.Empty;
        EmptyQueueText.Visibility = queueRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Engines, models, loaded / parked models
        var backends = st?.Backends ?? [];
        var online = backends.Where(b => b.Online).ToList();
        SummaryEnginesText.Text = $"{online.Count} / {backends.Count}";
        SummaryModelsText.Text = online.Sum(b => b.Models.Count).ToString();

        var vramFg = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var vramBg = (System.Windows.Media.Brush)FindResource("SubtleFillBrush");
        var ramFg = (System.Windows.Media.Brush)FindResource("WarningBrush");
        var ramBg = (System.Windows.Media.Brush)FindResource("WarningBgBrush");

        var rows = (st?.Loaded ?? []).Select(m =>
        {
            var sizeGb = (m.SizeMb ?? m.VramMb) is double mb ? $" · {mb / 1024.0:F2} GB" : "";
            var isRam = m.Residency == "ram_parked";
            return new LoadedModelRowVm(
                Model: m,
                ModelName: m.Model,
                Subtitle: $"{DisplayText.EngineName(m.Engine)} :{m.Port}{sizeGb}",
                ResidencyLabel: isRam ? loc["ResidencyRamParked"] : loc["ResidencyVram"],
                ResidencyFg: isRam ? ramFg : vramFg,
                ResidencyBg: isRam ? ramBg : vramBg,
                CanPark: (!isRam && m.Engine.Equals("ollama", StringComparison.OrdinalIgnoreCase))
                    ? Visibility.Visible
                    : Visibility.Collapsed,
                CanLoad: isRam ? Visibility.Visible : Visibility.Collapsed,
                UnloadLabel: isRam ? loc["UnloadFromRamBtn"] : loc["UnloadBtn"],
                CanUnload: Visibility.Visible);
        }).ToList();

        // Engines like Ollama list a model only once it has finished loading; until then show the
        // model of the request in progress here, so the card does not look empty during the load.
        if (st?.Active is { } loading
            && !rows.Any(r => string.Equals(r.Model.TargetKey, loading.Target, StringComparison.OrdinalIgnoreCase)))
        {
            rows.Insert(0, new LoadedModelRowVm(
                Model: new LoadedModelDto(loading.Model, loading.Model, loading.Engine, 0, "loading", null, null, loading.Target),
                ModelName: loading.Model,
                Subtitle: DisplayText.EngineName(loading.Engine),
                ResidencyLabel: loc["ResidencyLoading"],
                ResidencyFg: vramFg,
                ResidencyBg: vramBg,
                CanPark: Visibility.Collapsed,
                CanLoad: Visibility.Collapsed,
                UnloadLabel: loc["UnloadBtn"],
                CanUnload: Visibility.Collapsed));
        }

        LoadedModelsControl.ItemsSource = rows;
        EmptyLoadedText.Text = rows.Count == 0 ? loc["NoLoadedModels"] : string.Empty;
        EmptyLoadedText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        return Task.CompletedTask;
    }

    private async void GamingToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressGamingEvent) return;
        await UiActions.RunAsync(this, () => _daemon.SetGamingAsync(GamingToggle.IsChecked == true));
    }

    private async void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(_daemon.GatewayUrl);
        CopyUrlBtn.Content = Loc.Instance["Copied"];
        await Task.Delay(1200);
        CopyUrlBtn.Content = Loc.Instance["CopyUrl"];
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        RescanBtn.IsEnabled = false;
        try
        {
            await UiActions.RunAsync(this, _daemon.RescanAsync);
        }
        finally
        {
            RescanBtn.IsEnabled = true;
        }
    }

    private async void ToggleGateway_Click(object sender, RoutedEventArgs e)
    {
        ToggleGatewayBtn.IsEnabled = false;
        try
        {
            if (!_daemon.Connected)
            {
                await ((App)System.Windows.Application.Current).EnsureDaemonAsync(showErrors: true);
            }
            else
            {
                await UiActions.RunAsync(this, async () =>
                {
                    var r = _daemon.GatewayRunning ? await _daemon.Client.StopGatewayAsync() : await _daemon.Client.StartGatewayAsync();
                    if (!r.Ok && !string.IsNullOrWhiteSpace(r.Message)) throw new InvalidOperationException(r.Message);
                });
            }
            await _daemon.RefreshAsync(full: true);
        }
        finally
        {
            ToggleGatewayBtn.IsEnabled = true;
        }
    }

    private async void ParkModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: LoadedModelRowVm vm })
        {
            await UiActions.RunAsync(this, () => _daemon.Client.ParkAsync(vm.Model.TargetKey));
            await _daemon.RefreshAsync(full: true);
        }
    }

    private async void LoadModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: LoadedModelRowVm vm } btn)
        {
            // Goes through the queue and the VRAM rules like a request; a big model takes a while.
            btn.IsEnabled = false;
            try
            {
                await UiActions.RunAsync(this, () => _daemon.Client.LoadAsync(vm.Model.Id));
                await _daemon.RefreshAsync(full: true);
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }
    }

    private async void UnloadModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: LoadedModelRowVm vm })
        {
            await UiActions.RunAsync(this, () => _daemon.Client.UnloadAsync(vm.Model.TargetKey));
            await _daemon.RefreshAsync(full: true);
        }
    }
}
