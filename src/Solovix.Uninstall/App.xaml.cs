using System.Windows;

namespace Solovix.Uninstall;

public partial class App : System.Windows.Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Unattended uninstall (ARP QuietUninstallString, winget): no window, exit 0 or 1603.
        if (e.Args.Any(a => a.TrimStart('/', '-').ToLowerInvariant() is "quiet" or "q" or "silent" or "s" or "passive" or "verysilent"))
        {
            var deleteData = e.Args.Any(a => a.TrimStart('/', '-').Equals("purge-data", StringComparison.OrdinalIgnoreCase));
            try
            {
                await UninstallerEngine.RunAsync(deleteData, _ => { });
                Shutdown(0);
            }
            catch
            {
                Shutdown(1603);
            }
            return;
        }

        var win = new MainWindow();
        win.Show();
    }
}
