using System.Windows;

namespace Solovix.App.Helpers;

/// <summary>
/// Outside events (daemon polls, language, theme) reach a view only while it is on screen, so a view
/// that is not shown neither refreshes nor is kept alive by the event source after its window closed.
/// </summary>
internal static class ViewEvents
{
    public static void WhileLoaded(FrameworkElement view, Action subscribe, Action unsubscribe)
    {
        var subscribed = false;
        view.Loaded += (_, _) =>
        {
            if (subscribed) return;
            subscribe();
            subscribed = true;
        };
        view.Unloaded += (_, _) =>
        {
            if (!subscribed) return;
            unsubscribe();
            subscribed = false;
        };
    }
}
