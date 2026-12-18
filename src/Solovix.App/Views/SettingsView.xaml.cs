using System.Windows;
using System.Windows.Controls;
using Solovix.App.Helpers;
using Solovix.App.Localization;
using Solovix.App.Themes;
using Solovix.App.Services;
using Solovix.Core.Models;

namespace Solovix.App.Views;

public partial class SettingsView : System.Windows.Controls.UserControl
{
    private readonly DaemonConnection _daemon;

    public SettingsView(DaemonConnection daemon)
    {
        _daemon = daemon;
        InitializeComponent();
        Loaded += (_, _) => LoadFromSettings();

        // Any edit on the page shows the save bar.
        RootScroll.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new RoutedEventHandler(Field_Changed));
        RootScroll.AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler(Field_Changed));
        RootScroll.AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler(Field_Changed));
        RootScroll.AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new RoutedEventHandler(Field_Changed));
    }

    /// <summary>True while the page fills its fields, so that does not count as an edit.</summary>
    private bool _filling;

    private void Field_Changed(object sender, RoutedEventArgs e)
    {
        if (_filling || !IsLoaded) return;
        SetDirty(true);
    }

    private void SetDirty(bool dirty)
    {
        SaveBar.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        if (dirty) SavedBadge.Visibility = Visibility.Collapsed;
    }

    private void Discard_Click(object sender, RoutedEventArgs e) => LoadFromSettings();

    public void LoadFromSettings()
    {
        _filling = true;
        try { Fill(); }
        finally { _filling = false; }
        SetDirty(false);
    }

    private void Fill()
    {
        ClearErrors();
        var s = _daemon.Settings;
        SelectByTag(QueuePolicyBox, s.QueuePolicy.ToString());
        MaxSkipBox.Text = s.MaxSkipCount.ToString();

        SelectByTag(EvictionBox, s.EvictionPolicy.ToString());
        SafeParkingCheck.IsChecked = s.SafeParkingEnabled;
        SafetyMarginBox.Text = s.MemorySafetyMarginMb.ToString();
        DefaultEstBox.Text = s.DefaultModelSizeEstimateMb.ToString();
        SelectByTag(UnknownSizeBox, s.UnknownSizePolicy.ToString());
        KeepAliveBox.Text = s.OllamaParkKeepAlive;

        HostBox.Text = s.Host;
        PortBox.Text = s.Port.ToString();
        RefreshBox.Text = FieldValidation.FormatNumber(s.AutoRefreshSec);
        UnloadTimeoutBox.Text = FieldValidation.FormatNumber(s.UnloadTimeoutSec);
        UpstreamTimeoutBox.Text = FieldValidation.FormatNumber(s.UpstreamTimeoutSec);
        IgnorePortsBox.Text = string.Join(", ", s.IgnorePorts);
        AllowedOriginsBox.Text = string.Join(", ", s.AllowedOrigins);
        TagModelsCheck.IsChecked = s.TagModels;
        AutoSyncStrataCheck.IsChecked = s.AutoSyncStrataPresets;

        SelectByTag(LanguageBox, s.Language);
        SelectByTag(ThemeBox, s.Theme.ToString());
        MinimizeTrayCheck.IsChecked = s.MinimizeToTrayOnClose;
        StartMinimizedCheck.IsChecked = s.StartMinimized;
        StartWithWinCheck.IsChecked = StartupManager.IsEnabled();
        _ = LoadBeforeSignInAsync();
        var cliDir = StartupManager.CliDirectory;
        PathCheck.IsEnabled = cliDir is not null;
        PathCheck.IsChecked = StartupManager.IsOnPath();
        PathHint.Text = cliDir is null ? Loc.Instance["PathUnavailable"] : $"{Loc.Instance["PathHint"]} ({cliDir})";
        LogPreviewCheck.IsChecked = s.LogPromptPreview;
        LogRetentionBox.Text = s.LogRetentionDays.ToString();
    }

    private (System.Windows.Controls.TextBox Box, TextBlock Err)[] ValidatedFields =>
    [
        (MaxSkipBox, MaxSkipErr),
        (SafetyMarginBox, SafetyMarginErr),
        (DefaultEstBox, DefaultEstErr),
        (PortBox, PortErr),
        (RefreshBox, RefreshErr),
        (UnloadTimeoutBox, UnloadTimeoutErr),
        (UpstreamTimeoutBox, UpstreamTimeoutErr),
        (IgnorePortsBox, IgnorePortsErr),
        (AllowedOriginsBox, AllowedOriginsErr),
        (LogRetentionBox, LogRetentionErr)
    ];

    private void ClearErrors()
    {
        foreach (var (box, err) in ValidatedFields) FieldValidation.Clear(box, err);
        ShowInvalid(false);
    }

    private void ShowInvalid(bool invalid)
    {
        InvalidBadge.Visibility = invalid ? Visibility.Visible : Visibility.Collapsed;
        UnsavedText.Visibility = invalid ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>What the boot task was when the page loaded; null until known (schtasks runs off the UI thread).</summary>
    private bool? _beforeSignIn;

    private async Task LoadBeforeSignInAsync()
    {
        _beforeSignIn = await Task.Run(StartupManager.IsStartBeforeSignIn);
        var wasFilling = _filling;
        _filling = true;
        BeforeSignInCheck.IsChecked = _beforeSignIn;
        _filling = wasFilling;
    }

    /// <summary>Adds or removes the boot task when the choice changed: one administrator prompt.</summary>
    private async Task ApplyBeforeSignInAsync()
    {
        if (_beforeSignIn is not { } was) return;
        var want = StartWithWinCheck.IsChecked == true && BeforeSignInCheck.IsChecked == true;
        if (want == was) return;
        var error = await Task.Run(() => StartupManager.SetStartBeforeSignIn(want));
        if (error is null)
        {
            _beforeSignIn = want;
            return;
        }
        BeforeSignInCheck.IsChecked = was;
        UiActions.Show(this, string.Format(Loc.Instance["BeforeSignInFailed"], error));
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var loc = Loc.Instance;
        ClearErrors();
        SavedBadge.Visibility = Visibility.Collapsed;

        var prev = _daemon.Settings;
        var next = prev.Clone();
        System.Windows.Controls.TextBox? firstBad = null;

        void Bad(System.Windows.Controls.TextBox box, TextBlock err, string msg)
        {
            FieldValidation.MarkInvalid(box, err, msg);
            firstBad ??= box;
        }

        if (Enum.TryParse<QueuePolicy>(GetSelectedTag(QueuePolicyBox), out var qp)) next.QueuePolicy = qp;
        if (FieldValidation.TryParseInt(MaxSkipBox.Text, 0, out var maxSkip)) next.MaxSkipCount = maxSkip;
        else Bad(MaxSkipBox, MaxSkipErr, string.Format(loc["ErrInt"], 0));

        if (Enum.TryParse<MemoryEvictionPolicy>(GetSelectedTag(EvictionBox), out var ep)) next.EvictionPolicy = ep;
        next.SafeParkingEnabled = SafeParkingCheck.IsChecked == true;
        if (FieldValidation.TryParseLong(SafetyMarginBox.Text, 0, out var margin)) next.MemorySafetyMarginMb = margin;
        else Bad(SafetyMarginBox, SafetyMarginErr, string.Format(loc["ErrInt"], 0));
        if (FieldValidation.TryParseLong(DefaultEstBox.Text, 128, out var est)) next.DefaultModelSizeEstimateMb = est;
        else Bad(DefaultEstBox, DefaultEstErr, string.Format(loc["ErrInt"], 128));
        if (Enum.TryParse<UnknownModelSizePolicy>(GetSelectedTag(UnknownSizeBox), out var usp)) next.UnknownSizePolicy = usp;
        next.OllamaParkKeepAlive = string.IsNullOrWhiteSpace(KeepAliveBox.Text) ? "30m" : KeepAliveBox.Text.Trim();

        next.Host = string.IsNullOrWhiteSpace(HostBox.Text) ? "127.0.0.1" : HostBox.Text.Trim();
        if (!FieldValidation.TryParsePort(PortBox.Text, out var port))
            Bad(PortBox, PortErr, loc["ErrPortRange"]);
        else if (next.PinnedListeners.Any(p => p.Port == port))
            Bad(PortBox, PortErr, loc["ErrGatewayPortPinned"]);
        else
            next.Port = port;

        if (FieldValidation.TryParseDouble(RefreshBox.Text, 1, out var refSec)) next.AutoRefreshSec = refSec;
        else Bad(RefreshBox, RefreshErr, string.Format(loc["ErrNumber"], 1));
        if (FieldValidation.TryParseDouble(UnloadTimeoutBox.Text, 1, out var ut)) next.UnloadTimeoutSec = ut;
        else Bad(UnloadTimeoutBox, UnloadTimeoutErr, string.Format(loc["ErrNumber"], 1));
        if (FieldValidation.TryParseDouble(UpstreamTimeoutBox.Text, 1, out var upt)) next.UpstreamTimeoutSec = upt;
        else Bad(UpstreamTimeoutBox, UpstreamTimeoutErr, string.Format(loc["ErrNumber"], 1));

        var portTokens = SplitList(IgnorePortsBox.Text);
        var badPorts = portTokens.Where(t => !FieldValidation.TryParsePort(t, out _)).ToList();
        if (badPorts.Count > 0)
            Bad(IgnorePortsBox, IgnorePortsErr, string.Format(loc["ErrPortList"], string.Join(", ", badPorts)));
        else
            next.IgnorePorts = portTokens.Select(t => int.Parse(t, System.Globalization.CultureInfo.InvariantCulture)).Distinct().ToList();

        var originTokens = SplitList(AllowedOriginsBox.Text);
        var badOrigins = originTokens.Where(o => !IsValidOrigin(o)).ToList();
        if (badOrigins.Count > 0)
            Bad(AllowedOriginsBox, AllowedOriginsErr, string.Format(loc["ErrOrigins"], string.Join(", ", badOrigins)));
        else
            next.AllowedOrigins = originTokens.Select(o => o.TrimEnd('/')).ToList();

        next.TagModels = TagModelsCheck.IsChecked == true;
        next.AutoSyncStrataPresets = AutoSyncStrataCheck.IsChecked == true;

        next.Language = GetSelectedTag(LanguageBox) == "en" ? "en" : "tr";
        if (Enum.TryParse<AppThemeMode>(GetSelectedTag(ThemeBox), out var tm)) next.Theme = tm;
        next.MinimizeToTrayOnClose = MinimizeTrayCheck.IsChecked == true;
        next.StartMinimized = StartMinimizedCheck.IsChecked == true;
        next.LogPromptPreview = LogPreviewCheck.IsChecked == true;
        if (FieldValidation.TryParseInt(LogRetentionBox.Text, 0, out var keepDays)) next.LogRetentionDays = keepDays;
        else Bad(LogRetentionBox, LogRetentionErr, string.Format(loc["ErrInt"], 0));

        if (firstBad is not null)
        {
            ShowInvalid(true);
            firstBad.BringIntoView();
            firstBad.Focus();
            return;
        }

        var listenersChanged = prev.Host != next.Host || prev.Port != next.Port;
        SaveBtn.IsEnabled = false;
        try
        {
            if (!await UiActions.RunAsync(this, () => _daemon.UpdateSettingsAsync(next))) return;
            Loc.Instance.Language = next.Language;
            ThemeManager.Apply(next.Theme, Window.GetWindow(this));
            StartupManager.SetStartWithWindows(StartWithWinCheck.IsChecked == true);
            await ApplyBeforeSignInAsync();
            if (PathCheck.IsEnabled) StartupManager.SetOnPath(PathCheck.IsChecked == true);

            // The daemon restarts the gateway itself when host or port change; report a failure.
            if (listenersChanged)
            {
                await Task.Delay(1000);
                await _daemon.RefreshAsync(full: true);
                if (!_daemon.GatewayRunning && _daemon.Status?.Gateway.Error is { Length: > 0 } err)
                    UiActions.Show(this, string.Format(Loc.Instance["GatewayRestartFailed"], err));
            }
        }
        finally
        {
            SaveBtn.IsEnabled = true;
        }

        LoadFromSettings();
        SavedBadge.Visibility = Visibility.Visible;
        await Task.Delay(2000);
        SavedBadge.Visibility = Visibility.Collapsed;
    }

    private static List<string> SplitList(string text)
        => text.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static bool IsValidOrigin(string origin)
    {
        if (origin == "*") return true;
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(uri.Host) &&
               uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
    }

    private static void SelectByTag(System.Windows.Controls.ComboBox box, string tag)
    {
        foreach (ComboBoxItem item in box.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private static string GetSelectedTag(System.Windows.Controls.ComboBox box)
        => (box.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
}
