using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Solovix.App.Helpers;

public static class IconFactory
{
    private const string AppIconUri = "pack://application:,,,/Assets/solovix.ico";
    private const string TrayNormalUri = "pack://application:,,,/Assets/solovix-tray-normal.ico";
    private const string TrayGamingUri = "pack://application:,,,/Assets/solovix-tray-gaming.ico";
    private const string TrayStoppedUri = "pack://application:,,,/Assets/solovix-tray-stopped.ico";

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon CreateTrayIcon(bool gamingMode, bool isRunning = true)
    {
        var uri = gamingMode
            ? TrayGamingUri
            : (isRunning ? TrayNormalUri : TrayStoppedUri);

        try
        {
            var resourceInfo = System.Windows.Application.GetResourceStream(new Uri(uri, UriKind.Absolute));
            if (resourceInfo is not null)
            {
                using var stream = resourceInfo.Stream;
                var targetSize = System.Windows.Forms.SystemInformation.SmallIconSize;
                return new Icon(stream, targetSize);
            }
        }
        catch
        {
            // Fall through to GDI+ fallback if WPF resource stream is unavailable
        }

        return CreateFallbackTrayIcon(gamingMode, isRunning);
    }

    public static ImageSource CreateWindowIcon()
    {
        try
        {
            var frame = BitmapFrame.Create(
                new Uri(AppIconUri, UriKind.Absolute),
                BitmapCreateOptions.None,
                BitmapCacheOption.OnLoad);
            if (frame.CanFreeze) frame.Freeze();
            return frame;
        }
        catch
        {
            using var icon = CreateFallbackTrayIcon(gamingMode: false, isRunning: true);
            return Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
        }
    }

    private static Icon CreateFallbackTrayIcon(bool gamingMode, bool isRunning)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);

            var bg = System.Drawing.Color.FromArgb(255, 19, 24, 35);
            using (var brush = new SolidBrush(bg))
            using (var path = CreateRoundedRect(2, 2, 28, 28, 7))
            {
                g.FillPath(brush, path);
            }

            if (gamingMode)
            {
                using var borderPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 245, 158, 11), 2f);
                using var borderPath = CreateRoundedRect(2, 2, 28, 28, 7);
                g.DrawPath(borderPen, borderPath);
            }

            var activeColor = isRunning ? System.Drawing.Color.White : System.Drawing.Color.FromArgb(255, 148, 163, 184);
            var waitColor = isRunning ? System.Drawing.Color.FromArgb(255, 255, 77, 79) : System.Drawing.Color.FromArgb(255, 100, 116, 139);

            using var whitePen = new System.Drawing.Pen(activeColor, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var redPen = new System.Drawing.Pen(waitColor, 2.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round, DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };

            g.DrawBezier(whitePen, 9f, 10f, 15f, 10f, 17f, 16f, 22f, 16f);
            g.DrawBezier(redPen, 11f, 22f, 15f, 22f, 17f, 17f, 20f, 16.5f);

            using var whiteBrush = new SolidBrush(activeColor);
            using var redBrush = new SolidBrush(waitColor);
            g.FillEllipse(whiteBrush, 6.5f, 7.5f, 5f, 5f);
            g.FillEllipse(redBrush, 6.5f, 19.5f, 5f, 5f);
            g.FillEllipse(whiteBrush, 20f, 13f, 6f, 6f);

            if (gamingMode)
            {
                using var dotBrush = new SolidBrush(System.Drawing.Color.FromArgb(255, 251, 191, 36));
                g.FillEllipse(dotBrush, 22, 2, 8, 8);
            }
            else if (!isRunning)
            {
                using var dotBrush = new SolidBrush(System.Drawing.Color.FromArgb(255, 239, 68, 68));
                g.FillEllipse(dotBrush, 22, 2, 8, 8);
            }
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(int x, int y, int width, int height, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
