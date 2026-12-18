using System.IO;
using System.Windows;
using Solovix.Core.Control;

namespace Solovix.Setup;

/// <summary>
/// The wizard. Started by Solovix-Setup.exe (the launcher) with the same arguments; see <see cref="SetupArguments"/>.
/// /quiet installs without any window, /silent shows only the progress, otherwise the wizard opens pre-filled.
/// </summary>
public partial class App : System.Windows.Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var args = SetupArguments.Parse(e.Args);
        SetupLog.Start(args);

        if (args.Errors.Count > 0)
        {
            foreach (var err in args.Errors) SetupLog.Write("error: " + err);
            if (!args.Unattended)
            {
                System.Windows.MessageBox.Show(string.Join(Environment.NewLine, args.Errors) + Environment.NewLine + Environment.NewLine + SetupArguments.Usage,
                    "Solovix Setup", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown(SetupExitCodes.InvalidArguments);
            return;
        }

        if (args.Ui == SetupUiLevel.Quiet)
        {
            Shutdown(await RunQuietAsync(args));
            return;
        }

        new MainWindow(args).Show();
    }

    private static async Task<int> RunQuietAsync(SetupArguments args)
    {
        try
        {
            await InstallerEngine.InstallAsync(InstallerEngine.OptionsFrom(args), (msg, pct) => SetupLog.Write($"{pct,3:0}% {msg}"));
            SetupLog.Write("done");
            return SetupExitCodes.Ok;
        }
        catch (Exception ex)
        {
            SetupLog.Write("failed: " + ex);
            return SetupExitCodes.Error;
        }
    }
}

/// <summary>Unattended installs write what they do to %TEMP%\Solovix-Setup.log (there is no window to show it).</summary>
public static class SetupLog
{
    public static string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Solovix-Setup.log");

    private static bool _on;

    public static void Start(SetupArguments args)
    {
        _on = args.Unattended || args.Errors.Count > 0;
        Write($"Solovix Setup {InstallerEngine.ProductVersion}: {Environment.CommandLine}");
    }

    public static void Write(string line)
    {
        if (!_on) return;
        try
        {
            File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
