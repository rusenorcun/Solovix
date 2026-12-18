using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Solovix.App.Localization;
using Solovix.App.Themes;
using Solovix.App.Services;
using Solovix.Core.Logging;
using Solovix.Core.Models;

namespace Solovix.App.Views;

public partial class RequestLogsView : System.Windows.Controls.UserControl
{
    public sealed record RequestRowVm(
        RequestLogEntry Raw,
        string TimeText,
        string ClientText,
        string ModelText,
        string EngineText,
        string QueueText,
        string QueueTip,
        string DurationText,
        string StatusText,
        string StatusTip,
        System.Windows.Media.Brush StatusFg,
        string Summary);

    private readonly DaemonConnection _daemon;
    private List<RequestLogEntry> _filtered = [];

    public RequestLogsView(DaemonConnection daemon)
    {
        _daemon = daemon;
        InitializeComponent();

        Loaded += (_, _) => Reload();
        Action reload = () => Dispatcher.InvokeAsync(Reload);
        System.ComponentModel.PropertyChangedEventHandler languageChanged = (_, _) => reload();
        Helpers.ViewEvents.WhileLoaded(this,
            () => { _daemon.RequestsLogged += reload; Loc.Instance.PropertyChanged += languageChanged; ThemeManager.ThemeChanged += reload; },
            () => { _daemon.RequestsLogged -= reload; Loc.Instance.PropertyChanged -= languageChanged; ThemeManager.ThemeChanged -= reload; });
    }

    public void Reload()
    {
        if (LogsGrid is null) return;

        var query = (SearchBox?.Text ?? string.Empty).Trim();
        var tag = (OutcomeFilter?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        var all = _daemon.RecentRequests;

        IEnumerable<RequestLogEntry> q = all;
        if (tag == "success")
            q = q.Where(r => r.Outcome == "success");
        else if (tag == "rejected_gaming_mode")
            q = q.Where(r => r.Outcome == "rejected_gaming_mode");
        else if (tag == "blocked_memory")
            q = q.Where(r => r.Outcome == "blocked_memory");
        else if (tag == "error")
            q = q.Where(r => r.HttpStatus >= 400 && r.Outcome is not "rejected_gaming_mode" and not "blocked_memory");

        if (!string.IsNullOrEmpty(query))
        {
            q = q.Where(r =>
                r.RequestedModel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (r.ResolvedModel?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                r.ClientIp.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.ClientApp.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.RequestSummary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.Outcome.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                DisplayText.Outcome(r.Outcome).Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var loc = Loc.Instance;
        var okFg = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        var warnFg = (System.Windows.Media.Brush)FindResource("WarningBrush");
        var errFg = (System.Windows.Media.Brush)FindResource("DangerBrush");

        var selectedReq = (LogsGrid.SelectedItem as RequestRowVm)?.Raw.ReqId;
        _filtered = q.ToList();
        var rows = _filtered.Select(r =>
        {
            var outcome = DisplayText.Outcome(r.Outcome);
            var fg = r.Outcome is "rejected_gaming_mode" or "blocked_memory" or "client_cancelled"
                ? warnFg
                : r.HttpStatus >= 400 ? errFg : okFg;
            var tip = string.IsNullOrEmpty(r.ErrorMessage)
                ? $"{r.HttpStatus} · {outcome} ({r.Outcome})"
                : $"{r.HttpStatus} · {outcome} ({r.Outcome})\n{r.ErrorMessage}";
            var queueLong = DisplayText.QueueLong(r.QueuePolicy);
            return new RequestRowVm(
                Raw: r,
                TimeText: r.TimestampUtc.LocalDateTime.ToString("MM-dd HH:mm:ss"),
                ClientText: $"{r.ClientIp} ({r.ClientApp})",
                ModelText: r.ResolvedModel ?? r.RequestedModel,
                EngineText: DisplayText.EngineName(r.Engine),
                QueueText: r.WasPrioritized ? $"{DisplayText.QueueShort(r.QueuePolicy)} ↑" : DisplayText.QueueShort(r.QueuePolicy),
                QueueTip: r.WasPrioritized ? $"{queueLong} · {loc["PrioritizedBadge"]}" : queueLong,
                DurationText: $"{r.DurationMs} ms",
                StatusText: $"{r.HttpStatus} · {outcome}",
                StatusTip: tip,
                StatusFg: fg,
                Summary: r.RequestSummary);
        }).ToList();
        LogsGrid.ItemsSource = rows;

        var reselect = selectedReq is null ? null : rows.FirstOrDefault(x => x.Raw.ReqId == selectedReq);
        if (reselect is not null) LogsGrid.SelectedItem = reselect;
        ShowDetail(reselect);
    }

    private void Filter_Changed(object sender, EventArgs e)
    {
        if (SearchPlaceholder is not null && SearchBox is not null)
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        Reload();
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

    private void LogsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ShowDetail(LogsGrid.SelectedItem as RequestRowVm);

    private void ShowDetail(RequestRowVm? row)
    {
        var loc = Loc.Instance;
        if (row is null)
        {
            DetailText.Text = string.Empty;
            return;
        }

        var r = row.Raw;
        DetailText.Text =
            $"#{r.ReqId} | {r.Method} {r.Path} | {r.HttpStatus} · {DisplayText.Outcome(r.Outcome)} ({r.Outcome})\n" +
            $"{loc["DetailWait"]}: {r.QueueWaitMs} ms | {loc["DetailDuration"]}: {r.DurationMs} ms | " +
            $"{loc["ColQueue"]}: {DisplayText.QueueLong(r.QueuePolicy)} | {loc["DetailPrioritized"]}: {(r.WasPrioritized ? loc["Yes"] : loc["No"])}\n" +
            $"{loc["ColClient"]}: {r.ClientIp} ({r.ClientApp}) | {loc["ColModel"]}: {r.RequestedModel}" +
            (r.ResolvedModel is not null && r.ResolvedModel != r.RequestedModel ? $" → {r.ResolvedModel}" : "") + "\n" +
            $"{loc["DetailSummary"]}: {r.RequestSummary}" +
            (string.IsNullOrEmpty(r.ErrorMessage) ? "" : $"\n{loc["DetailError"]}: {r.ErrorMessage}");
    }

    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"solovix-requests-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            Filter = "CSV (*.csv)|*.csv"
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, LogStore.ToRequestsCsv(_filtered));
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", _daemon.LogDirectory) { UseShellExecute = true });
    }
}
