using System.Windows;
using Solovix.App.Helpers;
using Solovix.Core.Models;

namespace Solovix.App.Themes;

public static class ThemeManager
{
    public static bool IsCurrentlyDark { get; private set; } = true;

    /// <summary>Raised after the palette was swapped, so views holding brush instances can rebuild.</summary>
    public static event Action? ThemeChanged;

    private static (AppThemeMode Mode, bool Dark)? _applied;

    /// <summary>
    /// Swaps the palette when the theme really changed (views rebuild on <see cref="ThemeChanged"/>),
    /// and always styles <paramref name="window"/>'s chrome, which a newly created window needs.
    /// </summary>
    public static void Apply(AppThemeMode mode, Window? window = null)
    {
        var isDark = mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => Win11WindowHelper.IsSystemDarkMode()
        };

        IsCurrentlyDark = isDark;

        if (_applied != (mode, isDark) && System.Windows.Application.Current is not null)
        {
            _applied = (mode, isDark);
            System.Windows.Application.Current.ThemeMode = mode switch
            {
                AppThemeMode.Dark => ThemeMode.Dark,
                AppThemeMode.Light => ThemeMode.Light,
                _ => ThemeMode.System
            };

            var merged = System.Windows.Application.Current.Resources.MergedDictionaries;
            var toRemove = merged.Where(d => d.Source is not null &&
                (d.Source.OriginalString.Contains("PaletteDark.xaml") || d.Source.OriginalString.Contains("PaletteLight.xaml"))).ToList();
            foreach (var d in toRemove) merged.Remove(d);

            var paletteUri = new Uri(isDark
                ? "pack://application:,,,/Themes/PaletteDark.xaml"
                : "pack://application:,,,/Themes/PaletteLight.xaml");
            merged.Insert(0, new ResourceDictionary { Source = paletteUri });
            ThemeChanged?.Invoke();
        }

        if (window is not null)
        {
            if (window is MainWindow)
                Win11WindowHelper.ApplyMicaBackdrop(window, isDark, "AppWindowBgBrush");
            else
                Win11WindowHelper.ApplyWin11Chrome(window, isDark);
        }
    }
}
