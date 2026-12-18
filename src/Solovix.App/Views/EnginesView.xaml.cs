using Solovix.Core.Engines;
using Solovix.Core.Takeover;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Solovix.App.Helpers;
using Solovix.App.Localization;
using Solovix.App.Services;
using Solovix.Core.Control;
using Solovix.Core.Models;

namespace Solovix.App.Views;

public partial class EnginesView : System.Windows.Controls.UserControl
{
    public sealed record ModelRowVm(
        string Name,
        string SizeText,
        string StateText,
        System.Windows.Media.Brush StateFg,
        System.Windows.Media.Brush StateBg);

    /// <summary>A running engine as the daemon reports it, with model sizes from the model list.</summary>
    public sealed record BackendRow(
        string Engine,
        string Host,
        int Port,
        bool IsOnline,
        bool IsManual,
        string? ManualConfigId,
        string? Key,
        IReadOnlyList<(string Id, double? SizeMb)> Models)
    {
        public string BaseUrl => $"http://{Host}:{Port}";
    }

    /// <summary>One server (port) of a provider.</summary>
    public sealed record EngineRowVm(
        string GroupKey,
        string Title,
        string PortText,
        string Subtitle,
        string Endpoint,
        IReadOnlyList<ModelRowVm> Models,
        string EmptyModelsText,
        Visibility EmptyModelsVisibility,
        bool IsOnline,
        string StatusText,
        System.Windows.Media.Brush StatusFg,
        System.Windows.Media.Brush StatusBg,
        string SourceBadge,
        Visibility AutoStartVisibility,
        Visibility IsManualVisibility,
        Visibility CanStartVisibility,
        Visibility CanStopVisibility,
        BackendRow? Backend,
        ManualEngineConfig? ManualConfig);

    public sealed record PinnedRowVm(
        PinnedListenerConfig Config,
        string Mapping,
        string Name,
        Visibility NameVisibility,
        string StatusText,
        System.Windows.Media.Brush StatusFg,
        System.Windows.Media.Brush StatusBg,
        string? StatusTip,
        Visibility TipVisibility,
        bool Enabled);

    /// <summary>One card per provider type (Ollama, Strata, ...).</summary>
    public sealed class ProviderGroupVm : INotifyPropertyChanged
    {
        private bool _expanded = true;

        public required string Key { get; init; }
        public required string Name { get; init; }
        public required string Summary { get; init; }
        public required string StatusText { get; init; }
        public required System.Windows.Media.Brush StatusFg { get; init; }
        public required System.Windows.Media.Brush StatusBg { get; init; }
        public required IReadOnlyList<EngineRowVm> Servers { get; init; }

        public string TakeoverText { get; init; } = string.Empty;
        public System.Windows.Media.Brush TakeoverFg { get; init; } = System.Windows.Media.Brushes.Transparent;
        public System.Windows.Media.Brush TakeoverBg { get; init; } = System.Windows.Media.Brushes.Transparent;
        public string? TakeoverTip { get; init; }
        public Visibility TakeoverBadgeVisibility { get; init; } = Visibility.Collapsed;
        public Visibility ToggleVisibility { get; init; } = Visibility.Collapsed;
        public bool IsTakeoverOn { get; init; }
        public bool CanToggle { get; init; }
        public bool IsManualTakeover { get; init; }
        public Visibility RetryVisibility { get; init; } = Visibility.Collapsed;
        public Visibility GuideVisibility { get; init; } = Visibility.Collapsed;
        public IReadOnlyList<string> GuideSteps { get; init; } = [];
        public string? GuideReason { get; init; }
        public string? ConflictMessage { get; init; }
        public Visibility ConflictVisibility => string.IsNullOrWhiteSpace(ConflictMessage) ? Visibility.Collapsed : Visibility.Visible;

        public EngineRowVm? Single => Servers.Count == 1 ? Servers[0] : null;
        public Visibility SingleVisibility => Servers.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility MultiVisibility => Servers.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        public bool IsExpanded
        {
            get => _expanded;
            set
            {
                if (_expanded == value) return;
                _expanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BodyVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Chevron)));
            }
        }

        public Visibility BodyVisibility => _expanded && Servers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string Chevron => _expanded ? "\uE70D" : "\uE76C";

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly DaemonConnection _daemon;
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.OrdinalIgnoreCase);
    private bool _pinnedBusy;
    private string _lastSignature = string.Empty;

    public EnginesView(DaemonConnection daemon)
    {
        _daemon = daemon;
        InitializeComponent();

        Loaded += async (_, _) =>
        {
            await _daemon.RefreshEnginesAsync();
            await RefreshAsync();
        };
        Action changed = () => Dispatcher.InvokeAsync(RefreshIfChanged);
        Action rebuild = () => Dispatcher.InvokeAsync(RefreshAsync);
        PropertyChangedEventHandler languageChanged = (_, _) => rebuild();
        ViewEvents.WhileLoaded(this,
            () =>
            {
                _daemon.EnginesChanged += changed;
                _daemon.StatusChanged += changed;
                Loc.Instance.PropertyChanged += languageChanged;
                Solovix.App.Themes.ThemeManager.ThemeChanged += rebuild;
            },
            () =>
            {
                _daemon.EnginesChanged -= changed;
                _daemon.StatusChanged -= changed;
                Loc.Instance.PropertyChanged -= languageChanged;
                Solovix.App.Themes.ThemeManager.ThemeChanged -= rebuild;
            });
    }

    /// <summary>Rebuilds the cards only when something shown changed (keeps scroll position and focus otherwise).</summary>
    private async Task RefreshIfChanged()
    {
        if (!IsVisible) return;
        if (Signature() == _lastSignature) return;
        await RefreshAsync();
    }

    /// <summary>Everything the cards show, as text.</summary>
    private string Signature()
    {
        var st = _daemon.Status;
        var s = _daemon.Settings;
        var tk = _daemon.Takeover;
        return string.Join("|",
            Json(st?.Backends), Json(st?.Pins), Json(_daemon.Engines), _daemon.GatewayRunning,
            tk?.HasUnfinishedRecovery == true,
            string.Join(",", (tk?.Engines ?? []).Select(t => $"{t.Id}:{t.State}:{t.Enabled}:{t.ManagedBySolovix}:{t.ManualSetup}:{t.Conflict?.Pid}")),
            string.Join(",", (st?.Loaded ?? []).Select(l => $"{l.TargetKey}={l.Residency}")),
            string.Join(",", _daemon.Models.Select(m => $"{m.Id}={m.SizeMb}")),
            string.Join(",", s.ManualEngines.Select(m => $"{m.Id}/{m.Name}/{m.Port}/{m.Enabled}/{m.AutoStartEnabled}")),
            string.Join(",", s.PinnedListeners.Select(p => $"{p.Port}/{p.TargetHost}/{p.TargetPort}/{p.Enabled}/{p.Name}")));

        static string Json<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value);
    }

    private IReadOnlyList<BackendRow> Backends()
    {
        var models = _daemon.Models;
        return (_daemon.Status?.Backends ?? []).Select(b => new BackendRow(
            b.Engine, b.Host, b.Port, b.Online, b.Manual, b.ManualId, b.Key,
            b.Models.Select(id => (id, models.FirstOrDefault(m => m.Port == b.Port &&
                string.Equals(m.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(m.RawId, id, StringComparison.OrdinalIgnoreCase))?.SizeMb)).ToList())).ToList();
    }

    private bool IsManagedRunning(BackendRow b, ManualEngineConfig? cfg)
    {
        var id = cfg?.Id ?? b.Key;
        return id is not null && _daemon.Engines.Any(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase) && e.ManagedRunning);
    }

    public Task RefreshAsync()
    {
        _lastSignature = Signature();
        var loc = Loc.Instance;
        var s = _daemon.Settings;
        var backends = Backends();
        var loaded = _daemon.Status?.Loaded ?? [];

        System.Windows.Media.Brush B(string key) => (System.Windows.Media.Brush)FindResource(key);
        var onlineFg = B("SuccessBrush");
        var onlineBg = B("SuccessBgBrush");
        var offlineFg = B("DangerBrush");
        var offlineBg = B("DangerBgBrush");

        var rows = new List<EngineRowVm>();
        var shownManualIds = new HashSet<string>();

        foreach (var b in backends)
        {
            var cfg = b.ManualConfigId is not null
                ? s.ManualEngines.FirstOrDefault(m => m.Id == b.ManualConfigId)
                : null;
            if (cfg is not null) shownManualIds.Add(cfg.Id);

            var groupKey = GroupKeyOf(cfg?.EngineType ?? b.Engine);
            var modelIds = b.Models.Select(m => m.Id).ToList();
            var managedRunning = IsManagedRunning(b, cfg);
            var title = modelIds.Count > 0 ? string.Join(", ", modelIds) : cfg?.Name ?? DisplayText.EngineName(b.Engine);
            var subtitle = cfg is not null && cfg.Name != title ? $"{cfg.Name} · {b.BaseUrl}" : b.BaseUrl;

            rows.Add(new EngineRowVm(
                GroupKey: groupKey,
                Title: title,
                PortText: $":{b.Port}",
                Subtitle: subtitle,
                Endpoint: cfg is not null ? $"{cfg.Name} · {b.BaseUrl}" : b.BaseUrl,
                Models: b.Models.Select(m => BuildModelRow(m, b, loaded, loc)).ToList(),
                EmptyModelsText: loc["NoModelsReported"],
                EmptyModelsVisibility: b.Models.Count == 0 ? Visibility.Visible : Visibility.Collapsed,
                IsOnline: b.IsOnline,
                StatusText: b.IsOnline ? loc["Online"] : loc["Offline"],
                StatusFg: b.IsOnline ? onlineFg : offlineFg,
                StatusBg: b.IsOnline ? onlineBg : offlineBg,
                SourceBadge: b.IsManual ? loc["ManualBadge"] : loc["AutoBadge"],
                AutoStartVisibility: cfg?.AutoStartEnabled == true ? Visibility.Visible : Visibility.Collapsed,
                IsManualVisibility: cfg is not null ? Visibility.Visible : Visibility.Collapsed,
                CanStartVisibility: (!b.IsOnline && cfg?.AutoStartEnabled == true) ? Visibility.Visible : Visibility.Collapsed,
                CanStopVisibility: managedRunning ? Visibility.Visible : Visibility.Collapsed,
                Backend: b,
                ManualConfig: cfg));
        }

        // Disabled manual engines still editable in the list
        foreach (var cfg in s.ManualEngines.Where(m => !shownManualIds.Contains(m.Id)))
        {
            var url = $"http://{cfg.Host}:{cfg.Port}";
            rows.Add(new EngineRowVm(
                GroupKey: GroupKeyOf(cfg.EngineType),
                Title: cfg.ManualModels.Count > 0 ? string.Join(", ", cfg.ManualModels) : cfg.Name,
                PortText: $":{cfg.Port}",
                Subtitle: $"{cfg.Name} · {url}",
                Endpoint: $"{cfg.Name} · {url}",
                Models: cfg.ManualModels.Select(m => new ModelRowVm(m, "", loc["ModelIdle"], B("TextSecondaryBrush"), B("SubtleFillBrush"))).ToList(),
                EmptyModelsText: loc["EngineDisabledModels"],
                EmptyModelsVisibility: cfg.ManualModels.Count == 0 ? Visibility.Visible : Visibility.Collapsed,
                IsOnline: false,
                StatusText: loc["Offline"],
                StatusFg: offlineFg,
                StatusBg: offlineBg,
                SourceBadge: loc["ManualBadge"],
                AutoStartVisibility: cfg.AutoStartEnabled ? Visibility.Visible : Visibility.Collapsed,
                IsManualVisibility: Visibility.Visible,
                CanStartVisibility: Visibility.Collapsed,
                CanStopVisibility: Visibility.Collapsed,
                Backend: null,
                ManualConfig: cfg));
        }

        var takeoverOverview = _daemon.Takeover;
        RecoveryBanner.Visibility = takeoverOverview?.HasUnfinishedRecovery == true ? Visibility.Visible : Visibility.Collapsed;
        var takeoverByGroup = (takeoverOverview?.Engines ?? [])
            .GroupBy(t => GroupKeyOf(t.Group), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var allGroupKeys = rows.Select(r => r.GroupKey)
            .Concat(takeoverByGroup.Where(kv => kv.Value.Any(t => t.State != TakeoverStatusKind.NotInstalled)).Select(kv => kv.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(GroupOrder)
            .ThenBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var tr = loc.Language == "tr";
        var groups = allGroupKeys
            .Select(key =>
            {
                var servers = rows
                    .Where(r => string.Equals(r.GroupKey, key, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(r => r.Backend?.Port ?? r.ManualConfig?.Port ?? 0)
                    .ToList();
                var online = servers.Count(r => r.IsOnline);
                var modelCount = servers.Sum(r => r.Models.Count);
                var (statusText, fgKey, bgKey) = servers.Count > 0 && online == servers.Count
                    ? (loc["Online"], "SuccessBrush", "SuccessBgBrush")
                    : online == 0
                        ? (loc["GroupOffline"], "DangerBrush", "DangerBgBrush")
                        : (loc["GroupPartial"], "WarningBrush", "WarningBgBrush");
                var summary = servers.Count == 0
                    ? string.Empty
                    : $"{string.Format(loc[servers.Count == 1 ? "ServerCountOne" : "ServerCountMany"], servers.Count)} · " +
                      string.Format(loc[modelCount == 1 ? "ModelCountOne" : "ModelCountMany"], modelCount);

                takeoverByGroup.TryGetValue(key, out var tkItems);
                var tk = BuildTakeoverGroupInfo(tkItems, loc, tr, B);

                return new ProviderGroupVm
                {
                    Key = key,
                    Name = GroupName(key),
                    Summary = summary,
                    StatusText = statusText,
                    StatusFg = B(fgKey),
                    StatusBg = B(bgKey),
                    Servers = servers,
                    IsExpanded = !_collapsedGroups.Contains(key),
                    TakeoverText = tk.Text,
                    TakeoverFg = tk.Fg,
                    TakeoverBg = tk.Bg,
                    TakeoverTip = tk.Tip,
                    TakeoverBadgeVisibility = tk.BadgeVisibility,
                    ToggleVisibility = tk.ToggleVisibility,
                    IsTakeoverOn = tk.IsOn,
                    CanToggle = tk.CanToggle,
                    IsManualTakeover = tk.IsManual,
                    RetryVisibility = tk.RetryVisibility,
                    GuideVisibility = tk.GuideSteps.Count > 0 ? Visibility.Visible : Visibility.Collapsed,
                    GuideSteps = tk.GuideSteps,
                    GuideReason = tk.GuideReason,
                    ConflictMessage = tk.ConflictMessage
                };
            })
            .ToList();

        EnginesList.ItemsSource = groups;
        RefreshPinned();
        return Task.CompletedTask;
    }

    private sealed record TakeoverGroupInfo(
        string Text,
        System.Windows.Media.Brush Fg,
        System.Windows.Media.Brush Bg,
        string? Tip,
        Visibility BadgeVisibility,
        Visibility ToggleVisibility,
        bool IsOn,
        bool CanToggle,
        bool IsManual,
        Visibility RetryVisibility,
        IReadOnlyList<string> GuideSteps,
        string? GuideReason,
        string? ConflictMessage);

    private static TakeoverGroupInfo BuildTakeoverGroupInfo(
        IReadOnlyList<TakeoverEngineStatus>? items,
        Loc loc,
        bool tr,
        Func<string, System.Windows.Media.Brush> B)
    {
        if (items is null || items.Count == 0 || items.All(i => i.State == TakeoverStatusKind.NotInstalled))
        {
            return new TakeoverGroupInfo("", System.Windows.Media.Brushes.Transparent, System.Windows.Media.Brushes.Transparent,
                null, Visibility.Collapsed, Visibility.Collapsed, false, false, false, Visibility.Collapsed, [], null, null);
        }

        var present = items.Where(i => i.State != TakeoverStatusKind.NotInstalled).ToList();
        if (present.All(i => i.State == TakeoverStatusKind.ThroughSolovix))
        {
            var isManual = present.All(i => i.ManualSetup && !i.ManagedBySolovix);
            var portSummary = string.Join(", ", present.SelectMany(i => i.Ports).Select(p => $"{p.PublicPort} → {p.HiddenPort}"));
            return new TakeoverGroupInfo(
                loc["TakeoverThrough"], B("AccentBrush"), B("SubtleFillBrush"),
                string.IsNullOrEmpty(portSummary) ? null : portSummary,
                Visibility.Visible, Visibility.Visible,
                IsOn: true, CanToggle: true, IsManual: isManual,
                RetryVisibility: Visibility.Collapsed, GuideSteps: [], GuideReason: null, ConflictMessage: null);
        }

        if (present.FirstOrDefault(i => i.State == TakeoverStatusKind.PortInUse) is { } portInUse)
        {
            var msg = portInUse.Reason(tr);
            return new TakeoverGroupInfo(
                loc["TakeoverPortInUse"], B("DangerBrush"), B("DangerBgBrush"), msg,
                Visibility.Visible, Visibility.Visible,
                IsOn: false, CanToggle: true, IsManual: false,
                RetryVisibility: Visibility.Visible, GuideSteps: [], GuideReason: null, ConflictMessage: msg);
        }

        if (present.Any(i => i.State == TakeoverStatusKind.Direct))
        {
            return new TakeoverGroupInfo(
                loc["TakeoverDirect"], B("TextSecondaryBrush"), B("SubtleFillBrush"), null,
                Visibility.Visible, Visibility.Visible,
                IsOn: false, CanToggle: true, IsManual: false,
                RetryVisibility: Visibility.Collapsed, GuideSteps: [], GuideReason: null, ConflictMessage: null);
        }

        var inc = present.First(i => i.State == TakeoverStatusKind.Incompatible);
        var reason = inc.Reason(tr);
        var badge = string.IsNullOrWhiteSpace(reason)
            ? loc["TakeoverIncompatible"]
            : string.Format(loc["TakeoverIncompatibleReason"], reason);
        return new TakeoverGroupInfo(
            badge, B("WarningBrush"), B("WarningBgBrush"), reason,
            Visibility.Visible, Visibility.Visible,
            IsOn: false, CanToggle: false, IsManual: false,
            RetryVisibility: Visibility.Collapsed, GuideSteps: inc.Guide(tr), GuideReason: reason, ConflictMessage: null);
    }

    private ModelRowVm BuildModelRow((string Id, double? SizeMb) m, BackendRow b, IReadOnlyList<LoadedModelDto> loaded, Loc loc)
    {
        System.Windows.Media.Brush B(string key) => (System.Windows.Media.Brush)FindResource(key);
        var hit = loaded.FirstOrDefault(l =>
            l.Port == b.Port &&
            string.Equals(l.Engine, b.Engine, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(l.Model, m.Id, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(l.Model, m.Id + ":latest", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(l.Model + ":latest", m.Id, StringComparison.OrdinalIgnoreCase)));

        var mb = m.SizeMb ?? hit?.SizeMb ?? hit?.VramMb;
        var sizeText = mb is double sz && sz > 0 ? $"{sz / 1024.0:F1} GB" : string.Empty;

        if (hit is null)
            return new ModelRowVm(m.Id, sizeText, loc["ModelIdle"], B("TextSecondaryBrush"), B("SubtleFillBrush"));
        return hit.Residency == "ram_parked"
            ? new ModelRowVm(m.Id, sizeText, loc["ResidencyRamParked"], B("WarningBrush"), B("WarningBgBrush"))
            : new ModelRowVm(m.Id, sizeText, loc["ModelInVram"], B("AccentBrush"), B("SubtleFillBrush"));
    }

    // Grouping and order are shared with the TUI and `solovix list` (Core ProviderGroups).
    private static string GroupKeyOf(string? engine) => ProviderGroups.Key(engine);

    private static int GroupOrder(string key) => ProviderGroups.Order(key);

    private static string GroupName(string key)
        => key == "openai" ? Loc.Instance["ProviderOpenAiCompatible"] : DisplayText.EngineName(key);

    private void GroupHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ProviderGroupVm g }) return;
        if (e.OriginalSource is DependencyObject src && IsInteractiveChild(src, (DependencyObject)sender)) return;
        g.IsExpanded = !g.IsExpanded;
        if (g.IsExpanded) _collapsedGroups.Remove(g.Key);
        else _collapsedGroups.Add(g.Key);
    }

    private static bool IsInteractiveChild(DependencyObject? node, DependencyObject root)
    {
        while (node is not null && !ReferenceEquals(node, root))
        {
            if (node is System.Windows.Controls.Primitives.ButtonBase) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private async void TakeoverToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox { Tag: ProviderGroupVm g } box) return;
        // Keep the toggle bound to the actual daemon state until the user confirms and Apply completes.
        box.IsChecked = g.IsTakeoverOn;

        if (g.IsTakeoverOn && g.IsManualTakeover)
        {
            UiActions.Show(this, Loc.Instance["TakeoverManualKept"]);
            return;
        }

        IsEnabled = false;
        try
        {
            await TakeoverUi.ExecuteAsync(this, _daemon, engineKey: g.Key, all: false, release: g.IsTakeoverOn);
            await RefreshAsync();
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void RetryTakeover_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ProviderGroupVm g }) return;
        IsEnabled = false;
        try
        {
            await TakeoverUi.ExecuteAsync(this, _daemon, engineKey: g.Key, all: false, release: false);
            await RefreshAsync();
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private void ShowGuide_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ProviderGroupVm g }) return;
        TakeoverUi.ShowGuide(this, g.Name, g.GuideSteps, g.GuideReason);
    }

    private async void KeepRecovered_Click(object sender, RoutedEventArgs e)
    {
        await UiActions.RunAsync(this, () => _daemon.Client.ApplyTakeoverAsync(new TakeoverRequest(DismissRecovery: true)));
        await _daemon.RefreshEnginesAsync();
        await RefreshAsync();
    }

    private async void ReleaseRecovered_Click(object sender, RoutedEventArgs e)
    {
        IsEnabled = false;
        try
        {
            await TakeoverUi.ExecuteAsync(this, _daemon, engineKey: null, all: true, release: true);
            await RefreshAsync();
        }
        finally
        {
            IsEnabled = true;
        }
    }

    public void RefreshPinned()
    {
        var pins = _daemon.Settings.PinnedListeners;
        var rows = pins
            .OrderBy(p => p.Port)
            .Select(p =>
            {
                var st = PinnedPorts.GetStatus(_daemon, p);
                return new PinnedRowVm(
                    Config: p,
                    Mapping: PinnedPorts.Mapping(p),
                    Name: p.Name,
                    NameVisibility: string.IsNullOrWhiteSpace(p.Name) ? Visibility.Collapsed : Visibility.Visible,
                    StatusText: st.Text,
                    StatusFg: (System.Windows.Media.Brush)FindResource(st.FgKey),
                    StatusBg: (System.Windows.Media.Brush)FindResource(st.BgKey),
                    StatusTip: st.Tip,
                    TipVisibility: string.IsNullOrWhiteSpace(st.Tip) ? Visibility.Collapsed : Visibility.Visible,
                    Enabled: p.Enabled);
            })
            .ToList();
        PinnedList.ItemsSource = rows;
        PinnedEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ApplyPinnedChangeAsync(Action<AppSettings> mutate)
    {
        if (_pinnedBusy) return;
        _pinnedBusy = true;
        IsEnabled = false;
        try
        {
            if (await UiActions.RunAsync(this, () => _daemon.PatchSettingsAsync(mutate)))
            {
                // The daemon restarts its listeners ~0.3 s after a pin change.
                await Task.Delay(800);
                await _daemon.RefreshAsync(full: true);
                if (_daemon.Status?.Gateway.Error is { Length: > 0 } err && !_daemon.GatewayRunning)
                    UiActions.Show(this, string.Format(Loc.Instance["GatewayRestartFailed"], err));
            }
        }
        finally
        {
            IsEnabled = true;
            _pinnedBusy = false;
            RefreshPinned();
        }
    }

    private async void AddPinned_Click(object sender, RoutedEventArgs e)
    {
        var s = _daemon.Settings;
        var dlg = new PinnedPortDialog(null, s.Port, s.PinnedListeners.Select(p => p.Port)) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.Result is { } added)
        {
            await ApplyPinnedChangeAsync(x => x.PinnedListeners.Add(added));
        }
    }

    private async void EditPinned_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: PinnedRowVm vm }) return;
        var s = _daemon.Settings;
        var originalPort = vm.Config.Port;
        var others = s.PinnedListeners.Where(p => p.Port != originalPort).Select(p => p.Port);
        var dlg = new PinnedPortDialog(vm.Config, s.Port, others) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.Result is { } edited)
        {
            await ApplyPinnedChangeAsync(x =>
            {
                var idx = x.PinnedListeners.FindIndex(p => p.Port == originalPort);
                if (idx >= 0) x.PinnedListeners[idx] = edited;
                else x.PinnedListeners.Add(edited);
            });
        }
    }

    private async void DeletePinned_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: PinnedRowVm vm }) return;
        var owner = Window.GetWindow(this);
        var question = string.Format(Loc.Instance["PinnedDeleteConfirm"], PinnedPorts.Mapping(vm.Config));
        var answer = owner is not null
            ? System.Windows.MessageBox.Show(owner, question, "Solovix", MessageBoxButton.YesNo, MessageBoxImage.Question)
            : System.Windows.MessageBox.Show(question, "Solovix", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var port = vm.Config.Port;
        await ApplyPinnedChangeAsync(x => x.PinnedListeners.RemoveAll(p => p.Port == port));
    }

    private async void PinnedToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox { Tag: PinnedRowVm vm } box) return;
        var enabled = box.IsChecked == true;
        var port = vm.Config.Port;
        await ApplyPinnedChangeAsync(x =>
        {
            var pin = x.PinnedListeners.FirstOrDefault(q => q.Port == port);
            if (pin is not null) pin.Enabled = enabled;
        });
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        RescanBtn.IsEnabled = false;
        try
        {
            await UiActions.RunAsync(this, _daemon.RescanAsync);
            await RefreshAsync();
        }
        finally
        {
            RescanBtn.IsEnabled = true;
        }
    }

    private async void AddEngine_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new EngineEditorDialog(null) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.Result is not null)
        {
            var added = dlg.Result;
            await ChangeEnginesAsync(s => s.ManualEngines.Add(added));
        }
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: EngineRowVm vm }) return;

        ManualEngineConfig seed;
        var isNewOverride = false;
        if (vm.ManualConfig is not null)
        {
            seed = vm.ManualConfig.Clone();
        }
        else if (vm.Backend is not null)
        {
            isNewOverride = true;
            seed = new ManualEngineConfig
            {
                Name = $"{DisplayText.EngineName(vm.Backend.Engine)} ({vm.Backend.Port})",
                EngineType = vm.Backend.Engine,
                Host = vm.Backend.Host,
                Port = vm.Backend.Port,
                ManualModels = vm.Backend.Models.Select(m => m.Id).ToList()
            };
        }
        else
        {
            return;
        }

        var dlg = new EngineEditorDialog(seed) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.Result is not null)
        {
            var edited = dlg.Result;
            await ChangeEnginesAsync(s =>
            {
                if (isNewOverride)
                {
                    s.ManualEngines.Add(edited);
                }
                else
                {
                    var idx = s.ManualEngines.FindIndex(x => x.Id == edited.Id);
                    if (idx >= 0) s.ManualEngines[idx] = edited;
                }
            });
        }
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: EngineRowVm vm }) return;
        var host = vm.Backend?.Host ?? vm.ManualConfig?.Host ?? "127.0.0.1";
        var port = vm.Backend?.Port ?? vm.ManualConfig?.Port ?? 11434;

        BackendDto? probed = null;
        if (!await UiActions.RunAsync(this, async () => probed = await _daemon.Client.ProbeAsync(host, port))) return;
        var msg = probed is not null
            ? string.Format(Loc.Instance["TestOk"], DisplayText.EngineName(probed.Engine), $"http://{probed.Host}:{probed.Port}", probed.Models.Count)
            : string.Format(Loc.Instance["TestNoResponse"], $"http://{host}:{port}");
        System.Windows.MessageBox.Show(msg, "Solovix", MessageBoxButton.OK,
            probed is not null ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: EngineRowVm vm } && vm.ManualConfig is not null)
        {
            await UiActions.RunAsync(this, () => _daemon.Client.EngineActionAsync(vm.ManualConfig.Id, "start"));
            await _daemon.RefreshAsync(full: true);
            await RefreshAsync();
        }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: EngineRowVm vm } && vm.ManualConfig is not null)
        {
            await UiActions.RunAsync(this, () => _daemon.Client.EngineActionAsync(vm.ManualConfig.Id, "stop"));
            await _daemon.RefreshAsync(full: true);
            await RefreshAsync();
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: EngineRowVm vm } && vm.ManualConfig is not null)
        {
            var id = vm.ManualConfig.Id;
            await ChangeEnginesAsync(s => s.ManualEngines.RemoveAll(x => x.Id == id));
        }
    }

    private async Task ChangeEnginesAsync(Action<AppSettings> mutate)
    {
        if (await UiActions.RunAsync(this, () => _daemon.PatchSettingsAsync(mutate)))
        {
            await UiActions.RunAsync(this, _daemon.RescanAsync);
        }
        await RefreshAsync();
    }
}
