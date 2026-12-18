using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace Solovix.App.Helpers;

/// <summary>Red border + message for a field that failed validation, and the number parsing the forms share.</summary>
public static class FieldValidation
{
    public static void MarkInvalid(System.Windows.Controls.Control field, TextBlock? message, string text)
    {
        field.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "DangerBrush");
        field.BorderThickness = new Thickness(1.5);
        field.ToolTip = text;
        if (message is not null)
        {
            message.Text = text;
            message.Visibility = Visibility.Visible;
        }
    }

    public static void Clear(System.Windows.Controls.Control field, TextBlock? message)
    {
        field.ClearValue(System.Windows.Controls.Control.BorderBrushProperty);
        field.ClearValue(System.Windows.Controls.Control.BorderThicknessProperty);
        field.ClearValue(FrameworkElement.ToolTipProperty);
        if (message is not null)
        {
            message.Text = string.Empty;
            message.Visibility = Visibility.Collapsed;
        }
    }

    public static bool TryParsePort(string text, out int port)
        => int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    public static bool TryParseLong(string text, long min, out long value)
        => long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out value) && value >= min;

    public static bool TryParseInt(string text, int min, out int value)
        => int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out value) && value >= min;

    /// <summary>Accepts both "1.5" and "1,5" whatever the UI culture is.</summary>
    public static bool TryParseDouble(string text, double min, out double value)
    {
        var t = text.Trim();
        var ok = double.TryParse(t, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
                 double.TryParse(t.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        return ok && !double.IsNaN(value) && !double.IsInfinity(value) && value >= min;
    }

    public static string FormatNumber(double value) => value.ToString("0.##", CultureInfo.CurrentCulture);
}
