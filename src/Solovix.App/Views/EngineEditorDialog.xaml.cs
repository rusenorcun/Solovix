using System.Windows;
using System.Windows.Controls;
using Solovix.App.Helpers;
using Solovix.App.Localization;
using Solovix.App.Themes;
using Solovix.Core.Models;

namespace Solovix.App.Views;

public partial class EngineEditorDialog : Window
{
    private readonly ManualEngineConfig _working;

    public ManualEngineConfig? Result { get; private set; }

    public EngineEditorDialog(ManualEngineConfig? existing)
    {
        InitializeComponent();
        Icon = IconFactory.CreateWindowIcon();
        SourceInitialized += (_, _) => Win11WindowHelper.ApplyWin11Chrome(this, ThemeManager.IsCurrentlyDark);

        _working = existing?.Clone() ?? new ManualEngineConfig();
        DialogHeader.Text = existing is null ? Loc.Instance["EngineDialogTitleAdd"] : Loc.Instance["EngineDialogTitleEdit"];
        Title = DialogHeader.Text;

        NameBox.Text = _working.Name;
        HostBox.Text = _working.Host;
        PortBox.Text = _working.Port.ToString();
        ModelsBox.Text = string.Join(", ", _working.ManualModels);
        EstSizeBox.Text = _working.EstimatedModelSizeMb?.ToString() ?? string.Empty;

        foreach (ComboBoxItem item in EngineTypeBox.Items)
        {
            if (string.Equals(item.Tag?.ToString(), _working.EngineType, StringComparison.OrdinalIgnoreCase))
            {
                EngineTypeBox.SelectedItem = item;
                break;
            }
        }
        if (EngineTypeBox.SelectedIndex < 0) EngineTypeBox.SelectedIndex = 0;

        AutoStartCheck.IsChecked = _working.AutoStartEnabled;
        StartModeBox.SelectedIndex = _working.StartMode == EngineStartMode.WindowsService ? 1 : 0;
        CmdBox.Text = _working.StartCommand;
        ArgsBox.Text = _working.StartArguments;
        WorkDirBox.Text = _working.WorkingDirectory;
        ServiceNameBox.Text = _working.WindowsServiceName;
        TimeoutBox.Text = _working.StartupTimeoutSec.ToString();
        IdleDelayBox.Text = _working.IdleStopDelaySec.ToString();
        RestoreCheck.IsChecked = _working.RestoreAfterRequest;

        UpdateVisibility();
    }

    private void AutoStartCheck_Changed(object sender, RoutedEventArgs e) => UpdateVisibility();
    private void StartModeBox_Changed(object sender, SelectionChangedEventArgs e) => UpdateVisibility();

    private void UpdateVisibility()
    {
        if (AutoStartPanel is null) return;
        AutoStartPanel.IsEnabled = AutoStartCheck.IsChecked == true;
        var isService = StartModeBox.SelectedIndex == 1;
        ProcessPanel.Visibility = isService ? Visibility.Collapsed : Visibility.Visible;
        ServicePanel.Visibility = isService ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        FieldValidation.Clear(PortBox, PortErr);
        if (!FieldValidation.TryParsePort(PortBox.Text, out var port))
        {
            FieldValidation.MarkInvalid(PortBox, PortErr, Loc.Instance["ErrPortRange"]);
            PortBox.Focus();
            return;
        }

        _working.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? $"Engine {port}" : NameBox.Text.Trim();
        _working.EngineType = (EngineTypeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "openai";
        _working.Host = string.IsNullOrWhiteSpace(HostBox.Text) ? "127.0.0.1" : HostBox.Text.Trim();
        _working.Port = port;
        _working.ManualModels = ModelsBox.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _working.EstimatedModelSizeMb = long.TryParse(EstSizeBox.Text.Trim(), out var mb) && mb > 0 ? mb : null;

        _working.AutoStartEnabled = AutoStartCheck.IsChecked == true;
        _working.StartMode = StartModeBox.SelectedIndex == 1 ? EngineStartMode.WindowsService : EngineStartMode.Process;
        _working.StartCommand = CmdBox.Text.Trim();
        _working.StartArguments = ArgsBox.Text.Trim();
        _working.WorkingDirectory = WorkDirBox.Text.Trim();
        _working.WindowsServiceName = ServiceNameBox.Text.Trim();
        _working.StartupTimeoutSec = int.TryParse(TimeoutBox.Text.Trim(), out var ts) && ts >= 5 ? ts : 60;
        _working.IdleStopDelaySec = int.TryParse(IdleDelayBox.Text.Trim(), out var idle) && idle >= 0 ? idle : 5;
        _working.RestoreAfterRequest = RestoreCheck.IsChecked == true;

        Result = _working;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
