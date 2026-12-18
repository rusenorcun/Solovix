using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Solovix.App.Localization;
using Solovix.App.Themes;
using Solovix.App.Services;
using Solovix.Core.Logging;
using Solovix.Core.Models;

namespace Solovix.App.Views;

public partial class LifecycleLogsView : System.Windows.Controls.UserControl
{
    public sealed record LifecycleRowVm(
        LifecycleLogEntry Raw,
        string TimeText,
        string Category,
        string EventType,
        string EventTip,
        System.Windows.Media.Brush EventFg,
        string EngineText,
        string ModelText,
        string ResidencyText,
        string MemoryText,
        string Details);

    private readonly DaemonConnection _daemon;
    private List<LifecycleLogEntry> _filtered = [];

    public LifecycleLogsView(DaemonConnection daemon)
    {
        _daemon = daemon;
        InitializeComponent();

        Loaded += (_, _) => Reload();
        Action reload = () => Dispatcher.InvokeAsync(Reload);
        System.ComponentModel.PropertyChangedEventHandler languageChanged = (_, _) => reload();
        Helpers.ViewEvents.WhileLoaded(this,
            () => { _daemon.LifecycleLogged += reload; Loc.Instance.PropertyChanged += languageChanged; ThemeManager.ThemeChanged += reload; },
            () => { _daemon.LifecycleLogged -= reload; Loc.Instance.PropertyChanged -= languageChanged; ThemeManager.ThemeChanged -= reload; });
    }

    public void Reload()
    {
        if (LogsGrid is null) return;

        var query = (SearchBox?.Text ?? string.Empty).Trim();
        var cat = (CategoryFilter?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        var all = _daemon.RecentLifecycle;

        IEnumerable<LifecycleLogEntry> q = all;
        if (cat != "all")
        {
            q = q.Where(x => string.Equals(x.Category, cat, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(query))
        {
            q = q.Where(x =>
                x.EventType.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                DisplayText.Event(x.EventType).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (x.Engine?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (x.Model?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                x.Details.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var okFg = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        var warnFg = (System.Windows.Media.Brush)FindResource("WarningBrush");
        var errFg = (System.Windows.Media.Brush)FindResource("DangerBrush");
        var selected = (LogsGrid.SelectedItem as LifecycleRowVm)?.Raw;

        _filtered = q.ToList();
        var rows = _filtered.Select(l =>
        {
            var memText = l.VramUsedMb.HasValue || l.RamAvailableMb.HasValue
                ? $"VRAM {l.VramUsedMb?.ToString("F0") ?? "-"} MB · {Loc.Instance["MemFreeRam"]} {l.RamAvailableMb?.ToString("F0") ?? "-"} MB"
                : "-";
            var fg = l.EventType is "model_unload_failed" or "pinned_listener_failed"
                ? errFg
                : l.EventType is "safe_park_blocked" or "park_fallback_unload" or "gaming_mode_on" ? warnFg : okFg;
            return new LifecycleRowVm(
                Raw: l,
                TimeText: l.TimestampUtc.LocalDateTime.ToString("MM-dd HH:mm:ss"),
                Category: DisplayText.Category(l.Category),
                EventType: DisplayText.Event(l.EventType),
                EventTip: l.EventType,
                EventFg: fg,
                EngineText: DisplayText.EngineName(l.Engine),
                ModelText: l.Model ?? "-",
                ResidencyText: DisplayText.Residency(l.Residency),
                MemoryText: memText,
                Details: l.Details);
        }).ToList();
        LogsGrid.ItemsSource = rows;

        var reselect = selected is null ? null : rows.FirstOrDefault(x => ReferenceEquals(x.Raw, selected) || x.Raw == selected);
        if (reselect is not null) LogsGrid.SelectedItem = reselect;
        ShowDetail(reselect);
    }

    private void LogsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ShowDetail(LogsGrid.SelectedItem as LifecycleRowVm);

    private void ShowDetail(LifecycleRowVm? row)
    {
        if (row is null)
        {
            DetailText.Text = string.Empty;
            return;
        }
        DetailText.Text =
            $"{row.TimeText} | {row.Category} | {row.EventType} ({row.Raw.EventType}) | {row.EngineText} | {row.ModelText} | {row.ResidencyText} | {row.MemoryText}\n" +
            row.Details;
    }

    private void Filter_Changed(object sender, EventArgs e)
    {
        if (SearchPlaceholder is not null && SearchBox is not null)
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        Reload();
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"solovix-lifecycle-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            Filter = "CSV (*.csv)|*.csv"
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, LogStore.ToLifecycleCsv(_filtered));
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", _daemon.LogDirectory) { UseShellExecute = true });
    }
}
