using System.Windows;
using Solovix.App.Localization;
using Solovix.Core.Control;

namespace Solovix.App.Helpers;

/// <summary>Runs a daemon call from a click handler; a failure becomes a message box instead of a crash.</summary>
public static class UiActions
{
    public static async Task<bool> RunAsync(DependencyObject? owner, Func<Task> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (Exception ex)
        {
            Show(owner, Describe(ex));
            return false;
        }
    }

    public static Task<bool> RunAsync<T>(DependencyObject? owner, Func<Task<T>> action)
        => RunAsync(owner, async () => { await action(); });

    public static string Describe(Exception ex) => ex switch
    {
        DaemonNotRunningException => Loc.Instance["DaemonNotRunningBody"],
        ControlException c => c.Message,
        _ => ex.Message
    };

    public static void Show(DependencyObject? owner, string message)
    {
        var window = owner is null ? null : Window.GetWindow(owner);
        if (window is { IsVisible: true })
            System.Windows.MessageBox.Show(window, message, "Solovix", MessageBoxButton.OK, MessageBoxImage.Warning);
        else
            System.Windows.MessageBox.Show(message, "Solovix", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
