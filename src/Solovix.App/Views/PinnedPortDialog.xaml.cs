using System.Windows;
using Solovix.App.Helpers;
using Solovix.App.Localization;
using Solovix.App.Themes;
using Solovix.Core.Models;

namespace Solovix.App.Views;

public partial class PinnedPortDialog : Window
{
    private readonly PinnedListenerConfig _working;
    private readonly int _gatewayPort;
    private readonly HashSet<int> _takenPorts;

    public PinnedListenerConfig? Result { get; private set; }

    /// <param name="existing">The entry to edit, or null to add one.</param>
    /// <param name="gatewayPort">The main gateway port, which a pinned port may not reuse.</param>
    /// <param name="otherPinnedPorts">Ports already used by the other pinned entries.</param>
    public PinnedPortDialog(PinnedListenerConfig? existing, int gatewayPort, IEnumerable<int> otherPinnedPorts)
    {
        InitializeComponent();
        Icon = IconFactory.CreateWindowIcon();
        SourceInitialized += (_, _) => Win11WindowHelper.ApplyWin11Chrome(this, ThemeManager.IsCurrentlyDark);

        _working = existing?.Clone() ?? new PinnedListenerConfig();
        _gatewayPort = gatewayPort;
        _takenPorts = [.. otherPinnedPorts];

        DialogHeader.Text = existing is null ? Loc.Instance["PinnedDialogTitleAdd"] : Loc.Instance["PinnedDialogTitleEdit"];
        Title = DialogHeader.Text;

        NameBox.Text = _working.Name;
        PortBox.Text = _working.Port > 0 ? _working.Port.ToString() : string.Empty;
        TargetHostBox.Text = _working.TargetHost;
        TargetPortBox.Text = _working.TargetPort > 0 ? _working.TargetPort.ToString() : string.Empty;
        EnabledCheck.IsChecked = _working.Enabled;

        Loaded += (_, _) => (_working.Port > 0 ? NameBox : PortBox).Focus();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var loc = Loc.Instance;
        FieldValidation.Clear(PortBox, null);
        FieldValidation.Clear(TargetHostBox, null);
        FieldValidation.Clear(TargetPortBox, null);
        FieldValidation.Clear(NameBox, ErrorText);

        var errors = new List<string>();
        var host = TargetHostBox.Text.Trim();

        if (!FieldValidation.TryParsePort(PortBox.Text, out var port))
        {
            FieldValidation.MarkInvalid(PortBox, null, loc["ErrPortRange"]);
            errors.Add($"{loc["PinnedPort"]}: {loc["ErrPortRange"]}");
        }
        else if (port == _gatewayPort)
        {
            var msg = string.Format(loc["ErrPinnedSameAsGateway"], _gatewayPort);
            FieldValidation.MarkInvalid(PortBox, null, msg);
            errors.Add(msg);
        }
        else if (_takenPorts.Contains(port))
        {
            FieldValidation.MarkInvalid(PortBox, null, loc["ErrPinnedDuplicate"]);
            errors.Add(loc["ErrPinnedDuplicate"]);
        }

        if (host.Length == 0)
        {
            FieldValidation.MarkInvalid(TargetHostBox, null, loc["ErrTargetHost"]);
            errors.Add(loc["ErrTargetHost"]);
        }

        if (!FieldValidation.TryParsePort(TargetPortBox.Text, out var targetPort))
        {
            FieldValidation.MarkInvalid(TargetPortBox, null, loc["ErrPortRange"]);
            errors.Add($"{loc["PinnedTargetPort"]}: {loc["ErrPortRange"]}");
        }
        else if (targetPort == port && IsLocalHost(host))
        {
            FieldValidation.MarkInvalid(TargetPortBox, null, loc["ErrPinnedLoop"]);
            errors.Add(loc["ErrPinnedLoop"]);
        }

        if (errors.Count > 0)
        {
            ErrorText.Text = string.Join("\n", errors);
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        _working.Name = NameBox.Text.Trim();
        _working.Port = port;
        _working.TargetHost = host;
        _working.TargetPort = targetPort;
        _working.Enabled = EnabledCheck.IsChecked == true;

        Result = _working;
        DialogResult = true;
    }

    private static bool IsLocalHost(string host)
        => host is "127.0.0.1" or "::1" or "[::1]" or "0.0.0.0" ||
           host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
