using System.Text;
using System.Windows;
using System.Windows.Controls;
using Brush = System.Windows.Media.Brush;
using Solovix.App.Helpers;
using Solovix.App.Localization;
using Solovix.App.Services;
using Solovix.Core.Config;
using Solovix.Core.Connections;
using Solovix.Core.Control;
using Solovix.Core.Takeover;

namespace Solovix.App.Views;

/// <summary>
/// Points coding tools at the gateway (Core's <see cref="ClientConnections"/>, the same code as `solovix connect`)
/// and shows the steps for tools that are connected by hand.
/// </summary>
public partial class ConnectionsView : System.Windows.Controls.UserControl
{
    public sealed record ToolRowVm(ClientStatus Status, string StateText, string? StateTip, Brush StateFg)
    {
        public string Name => Status.Tool.Name;
        public string File => Status.State == ClientState.NotInstalled ? "" : Status.File;
        private bool Usable => Status.State != ClientState.NotInstalled && Status.Error is null;
        public Visibility ConnectVisibility => Usable ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DisconnectVisibility => Usable && Status.State == ClientState.Connected ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ResetVisibility => Usable && Status.Tool.CanReset ? Visibility.Visible : Visibility.Collapsed;
    }

    public sealed record GuideVm(string Name, string Steps, string? Note)
    {
        public Visibility NoteVisibility => string.IsNullOrEmpty(Note) ? Visibility.Collapsed : Visibility.Visible;
    }

    private readonly DaemonConnection _daemon;
    private readonly ClientConnections _connections = new(ClientPaths.FromEnvironment(), DataPaths());

    public ConnectionsView(DaemonConnection daemon)
    {
        _daemon = daemon;
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            await _daemon.RefreshEnginesAsync();
            Reload();
        };
        Action enginesChanged = () => Dispatcher.InvokeAsync(ReloadTakeoverSummary);
        System.ComponentModel.PropertyChangedEventHandler languageChanged = (_, _) => Dispatcher.InvokeAsync(Reload);
        Helpers.ViewEvents.WhileLoaded(this,
            () =>
            {
                _daemon.EnginesChanged += enginesChanged;
                Loc.Instance.PropertyChanged += languageChanged;
            },
            () =>
            {
                _daemon.EnginesChanged -= enginesChanged;
                Loc.Instance.PropertyChanged -= languageChanged;
            });
    }

    /// <summary>The same data folder the CLI uses (SOLOVIX_DATA_DIR for tests and portable use).</summary>
    private static ConfigPaths DataPaths()
    {
        var data = Environment.GetEnvironmentVariable("SOLOVIX_DATA_DIR");
        return string.IsNullOrWhiteSpace(data) ? ConfigPaths.Default : new ConfigPaths(data);
    }

    private int Port => _daemon.Status?.Gateway.Port is > 0 and var port ? port : _daemon.Settings.Port;
    private IReadOnlyList<ModelName> Models => _daemon.Models.Select(m => new ModelName(m.Id, m.RawId, m.Engine)).ToList();

    private void Reload()
    {
        var loc = Loc.Instance;
        var selected = ModelBox.SelectedItem as string;
        var names = GatewayModels.ConfigNames(Models);
        ModelBox.ItemsSource = names;
        ModelBox.SelectedItem = names.Contains(selected) ? selected : names.FirstOrDefault();

        ToolsList.ItemsSource = _connections.StatusAll(Port).Select(Row).ToList();

        UrlBox.Text = $"http://127.0.0.1:{Port}/v1";
        KeyBox.Text = ClientGuides.ApiKey;
        var tr = loc.Language == "tr";
        UpdateGuideModel(tr);
        GuidesList.ItemsSource = ClientGuides.All.Select(g =>
        {
            var steps = tr ? g.StepsTr : g.StepsEn;
            return new GuideVm(g.Name, string.Join("\n", steps.Select((s, i) => $"{i + 1}. {s}")), tr ? g.NoteTr : g.NoteEn);
        }).ToList();

        ReloadTakeoverSummary();
    }

    private void ReloadTakeoverSummary()
    {
        var loc = Loc.Instance;
        var tr = loc.Language == "tr";
        var present = (_daemon.Takeover?.Engines ?? []).Where(e => e.State != TakeoverStatusKind.NotInstalled).ToList();
        var conflict = present.FirstOrDefault(e => e.State == TakeoverStatusKind.PortInUse);
        if (conflict is not null)
        {
            TakeoverSummaryText.Text = $"{conflict.Name}: {conflict.Reason(tr)}";
            TakeoverSummaryText.Foreground = (Brush)FindResource("DangerBrush");
            TakeoverRetryBtn.Visibility = Visibility.Visible;
            return;
        }

        TakeoverRetryBtn.Visibility = Visibility.Collapsed;
        TakeoverSummaryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        if (present.Count == 0)
        {
            TakeoverSummaryText.Text = loc["TakeoverSummaryNone"];
            return;
        }
        var active = present.Count(e => e.State == TakeoverStatusKind.ThroughSolovix);
        TakeoverSummaryText.Text = string.Format(loc["TakeoverSummaryCount"], active, present.Count);
    }

    private async void TakeoverAll_Click(object sender, RoutedEventArgs e) => await RunTakeoverBulkAsync(release: false);

    private async void ReleaseAll_Click(object sender, RoutedEventArgs e) => await RunTakeoverBulkAsync(release: true);

    private async Task RunTakeoverBulkAsync(bool release)
    {
        IsEnabled = false;
        try
        {
            var msg = await TakeoverUi.ExecuteAsync(this, _daemon, engineKey: null, all: true, release: release);
            if (!string.IsNullOrEmpty(msg)) StatusText.Text = msg;
            ReloadTakeoverSummary();
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private ToolRowVm Row(ClientStatus s)
    {
        var loc = Loc.Instance;
        Brush Res(string key) => (Brush)FindResource(key);
        if (s.State != ClientState.NotInstalled && s.Error is not null) return new ToolRowVm(s, loc["ConnUnreadable"], s.Error, Res("DangerBrush"));
        return s.State switch
        {
            ClientState.NotInstalled => new ToolRowVm(s, loc["ConnStateNotInstalled"], null, Res("TextSecondaryBrush")),
            ClientState.Connected => new ToolRowVm(s, loc["ConnStateConnected"], null, Res("SuccessBrush")),
            ClientState.OtherAddress => new ToolRowVm(s, loc["ConnStateOther"], null, Res("WarningBrush")),
            _ => new ToolRowVm(s, loc["ConnStateNotConnected"], null, Res("TextPrimaryBrush"))
        };
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

    private void Connect_Click(object sender, RoutedEventArgs e) => Run(sender, ClientAction.Connect);
    private void Disconnect_Click(object sender, RoutedEventArgs e) => Run(sender, ClientAction.Disconnect);
    private void Reset_Click(object sender, RoutedEventArgs e) => Run(sender, ClientAction.Reset);

    /// <summary>Plan → preview in a Yes/No box → apply; a file that cannot be edited is reported and left alone.</summary>
    private void Run(object sender, ClientAction action)
    {
        if ((sender as FrameworkElement)?.Tag is not ToolRowVm row) return;
        var loc = Loc.Instance;
        var tool = row.Status.Tool;
        var models = GatewayModels.ConfigNames(Models);
        var model = action == ClientAction.Connect && tool.NeedsModel ? ModelBox.SelectedItem as string : null;
        if (action == ClientAction.Connect && models.Count == 0)
        {
            Helpers.UiActions.Show(this, loc["ConnNoModels"]);
            return;
        }

        ClientPlan plan;
        try
        {
            plan = _connections.Plan(tool, action, new GatewayTarget(Port, models, model, GatewayModels.Engines(Models)));
        }
        catch (ClientConfigException ex)
        {
            Helpers.UiActions.Show(this, $"{tool.Name}: {ex.Message}");
            return;
        }
        if (!plan.HasChanges)
        {
            StatusText.Text = $"{tool.Name}: {loc["ConnNoChange"]}";
            return;
        }

        var text = new StringBuilder();
        text.AppendLine(tool.Name).AppendLine(plan.File).AppendLine();
        foreach (var c in plan.Edit.Changes) text.AppendLine($"{c.Key}: {c.Old ?? loc["ConnNone"]} → {c.New ?? loc["ConnRemoved"]}");
        text.AppendLine();
        text.Append(action == ClientAction.Reset ? string.Format(loc["ConnResetQuestion"], tool.Name) : loc["ConnApply"]);
        var owner = Window.GetWindow(this);
        var answer = owner is { IsVisible: true }
            ? System.Windows.MessageBox.Show(owner, text.ToString(), "Solovix", MessageBoxButton.YesNo, MessageBoxImage.Question)
            : System.Windows.MessageBox.Show(text.ToString(), "Solovix", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            var backup = _connections.Apply(plan);
            var done = action switch { ClientAction.Connect => "ConnDone", ClientAction.Disconnect => "ConnDisconnected", _ => "ConnResetDone" };
            var status = string.Format(loc[done], tool.Name);
            if (backup is not null) status += " · " + string.Format(loc["ConnBackup"], backup);
            if (plan.Running) status += "\n" + string.Format(loc["ConnRunning"], tool.Name);
            StatusText.Text = status;
        }
        catch (Exception ex) when (ex is ClientConfigException or System.IO.IOException or UnauthorizedAccessException)
        {
            Helpers.UiActions.Show(this, $"{tool.Name}: {ex.Message}");
        }
        Reload();
    }

    private void ModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateGuideModel(Loc.Instance.Language == "tr");

    private void UpdateGuideModel(bool tr)
        => GuideModelBox.Text = ModelBox.SelectedItem as string ?? (tr ? ClientGuides.ModelFormatTr : ClientGuides.ModelFormatEn);

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var value = ((sender as FrameworkElement)?.Tag as string) switch
        {
            "key" => KeyBox.Text,
            "model" => GuideModelBox.Text,
            _ => UrlBox.Text
        };
        try
        {
            System.Windows.Clipboard.SetText(value);
            StatusText.Text = Loc.Instance["Copied"];
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // The clipboard is busy (another app holds it); the value is still selectable in the box.
        }
    }
}
