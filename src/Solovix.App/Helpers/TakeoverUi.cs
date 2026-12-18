using System.Text;
using System.Windows;
using Solovix.App.Localization;
using Solovix.App.Services;
using Solovix.Core.Control;
using Solovix.Core.Takeover;

namespace Solovix.App.Helpers;

/// <summary>Shared preview -> confirm -> apply workflow for engine takeover/release in EnginesView and ConnectionsView.</summary>
public static class TakeoverUi
{
    public static async Task<string?> ExecuteAsync(
        DependencyObject owner,
        DaemonConnection daemon,
        string? engineKey,
        bool all,
        bool release)
    {
        var loc = Loc.Instance;
        var tr = loc.Language == "tr";

        TakeoverPreviewResponse preview;
        try
        {
            preview = await daemon.Client.PreviewTakeoverAsync(new TakeoverRequest(Engine: engineKey, All: all, Release: release));
        }
        catch (Exception ex)
        {
            UiActions.Show(owner, UiActions.Describe(ex));
            return null;
        }

        if (!all && preview.Skipped.Count > 0)
        {
            var skip = preview.Skipped[0];
            await daemon.RefreshEnginesAsync();
            ShowOutcomeDialog(owner, skip, tr);
            return skip.Message(tr);
        }

        var pending = preview.Previews.Where(p => !p.AlreadySatisfied).ToList();
        if (pending.Count == 0)
        {
            await daemon.RefreshEnginesAsync();
            if (preview.Skipped.FirstOrDefault(s => s.ErrorCode == "port_in_use") is { } conflict)
            {
                UiActions.Show(owner, conflict.Message(tr));
                return conflict.Message(tr);
            }
            return loc["TakeoverNothingToChange"];
        }

        var text = new StringBuilder();
        foreach (var p in pending)
        {
            text.AppendLine(p.Name);
            foreach (var line in p.Changes(tr)) text.AppendLine("  " + line);
            text.AppendLine();
        }
        foreach (var s in preview.Skipped.Where(s => s.ErrorCode == "port_in_use"))
        {
            text.AppendLine($"{s.Name}: {s.Message(tr)}");
            text.AppendLine();
        }
        text.Append(loc["TakeoverConfirmApply"]);

        var window = Window.GetWindow(owner);
        var answer = window is { IsVisible: true }
            ? System.Windows.MessageBox.Show(window, text.ToString(), "Solovix", MessageBoxButton.YesNo, MessageBoxImage.Question)
            : System.Windows.MessageBox.Show(text.ToString(), "Solovix", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return null;

        TakeoverApplyResponse applied;
        try
        {
            applied = await daemon.Client.ApplyTakeoverAsync(new TakeoverRequest(Engine: engineKey, All: all, Release: release));
        }
        catch (Exception ex)
        {
            UiActions.Show(owner, UiActions.Describe(ex));
            await daemon.RefreshAsync(full: true);
            return null;
        }

        await daemon.RefreshAsync(full: true);

        var errors = applied.Results.Where(r => !r.Ok && !r.Skipped)
            .Concat(preview.Skipped.Where(s => s.ErrorCode == "port_in_use"))
            .ToList();
        // A failure that can be done by hand opens its steps; the rest are shown together.
        foreach (var e in errors.Where(e => e.Guide(tr).Count > 0)) ShowOutcomeDialog(owner, e, tr);
        var plain = errors.Where(e => e.Guide(tr).Count == 0).ToList();
        if (plain.Count > 0)
        {
            UiActions.Show(owner, string.Join("\n\n", plain.Select(e => $"{e.Name}: {e.Message(tr)}")));
        }

        var messages = applied.Results.Where(r => r.Changed || !r.Ok).Select(r => $"{r.Name}: {r.Message(tr)}").ToList();
        return messages.Count > 0 ? string.Join(" · ", messages) : loc["TakeoverNothingToChange"];
    }

    public static void ShowGuide(DependencyObject owner, string title, IReadOnlyList<string> steps, string? reason = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(title);
        if (!string.IsNullOrWhiteSpace(reason)) sb.AppendLine(reason);
        if (steps.Count > 0)
        {
            sb.AppendLine();
            for (var i = 0; i < steps.Count; i++) sb.AppendLine($"{i + 1}. {steps[i]}");
        }
        var window = Window.GetWindow(owner);
        if (window is { IsVisible: true })
            System.Windows.MessageBox.Show(window, sb.ToString().TrimEnd(), "Solovix", MessageBoxButton.OK, MessageBoxImage.Information);
        else
            System.Windows.MessageBox.Show(sb.ToString().TrimEnd(), "Solovix", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static void ShowOutcomeDialog(DependencyObject owner, TakeoverStepOutcome item, bool tr)
    {
        var guide = item.Guide(tr);
        if (guide.Count > 0) ShowGuide(owner, item.Name, guide, item.Message(tr));
        else UiActions.Show(owner, item.Message(tr));
    }
}
