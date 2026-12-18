using System.Diagnostics;
using System.Reflection;
using Solovix.Core.Control;
using static Solovix.Bootstrapper.Dialogs;

namespace Solovix.Bootstrapper;

/// <summary>Gets the .NET Desktop Runtime installed: asks, downloads from Microsoft (or unpacks the bundled copy), checks the signature, installs.</summary>
internal static class RuntimeSetup
{
    private const long FallbackSizeBytes = 62L * 1024 * 1024;

    public static int Ensure(RuntimeStep step, SetupArguments args, Assembly assembly, string resource, out bool reboot)
    {
        reboot = false;
        var showUi = args.Ui != SetupUiLevel.Quiet;
        var interactive = !args.Unattended;

        if (step == RuntimeStep.FailMissing)
        {
            Log.Write($"Missing .NET {DesktopRuntime.Major} Desktop Runtime; unattended without /installruntime. winget installs it as a dependency.");
            return SetupExitCodes.RuntimeMissing;
        }

        var temp = Directory.CreateTempSubdirectory("Solovix-Runtime-");
        try
        {
            var installer = Path.Combine(temp.FullName, $"windowsdesktop-runtime-{DesktopRuntime.Major}-win-x64.exe");
            bool online;

            if (step == RuntimeStep.InstallBundled)
            {
                online = false;
                using var source = assembly.GetManifestResourceStream(resource)!;
                using var file = File.Create(installer);
                source.CopyTo(file);
            }
            else
            {
                online = true;
                if (step == RuntimeStep.AskToDownload)
                {
                    var mb = Math.Round((TryGetSize() ?? FallbackSizeBytes) / 1048576.0);
                    var yes = Ask(
                        L($"Solovix için Microsoft .NET {DesktopRuntime.Major} Desktop Runtime gerekiyor (~{mb} MB).",
                          $"Solovix needs the Microsoft .NET {DesktopRuntime.Major} Desktop Runtime (~{mb} MB)."),
                        L("Microsoft'un resmi sitesinden indirilip kurulsun mu?",
                          "Download it from Microsoft's official site and install it?"));
                    if (!yes)
                    {
                        Log.Write("runtime download declined");
                        ShowManual(L("Kurulum iptal edildi.", "Setup was cancelled."));
                        return SetupExitCodes.Cancelled;
                    }
                }

                var downloaded = Download(installer, showUi);
                if (downloaded != SetupExitCodes.Ok)
                {
                    if (interactive && downloaded != SetupExitCodes.Cancelled)
                    {
                        ShowManual(L(".NET Desktop Runtime indirilemedi.", "Could not download the .NET Desktop Runtime."));
                    }
                    return downloaded;
                }
            }

            var sig = Authenticode.VerifyMicrosoft(installer, checkRevocation: online);
            Log.Write($"signature: {sig.Valid} {sig.Signer} {sig.Reason}");
            if (!sig.Valid)
            {
                if (interactive)
                {
                    Message(L("İndirilen dosyanın imzası doğrulanamadı; çalıştırılmadı.", "The downloaded file's signature could not be verified; it was not run."),
                        sig.Reason, Icon.Error, DesktopRuntime.DownloadPage);
                }
                return SetupExitCodes.SignatureInvalid;
            }

            if (Environment.GetEnvironmentVariable(DesktopRuntime.DryRunEnvVar) == "1")
            {
                // Test hook: everything up to here ran for real (download or unpack, signature check); nothing is installed.
                Log.Write($"dry run: would run {installer} /install /quiet /norestart");
                return SetupExitCodes.Cancelled;
            }

            var code = Install(installer, showUi);
            Log.Write($"runtime installer exit code {code}");
            switch (code)
            {
                case 0:
                    break;
                case 3010 or 1641:
                    reboot = true;
                    break;
                case 1602:
                    return SetupExitCodes.Cancelled;
                default:
                    if (interactive)
                    {
                        Message(L(".NET Desktop Runtime kurulamadı.", "The .NET Desktop Runtime could not be installed."),
                            L($"Kurulum programı {code} koduyla bitti.", $"The installer ended with code {code}."), Icon.Error, DesktopRuntime.DownloadPage);
                    }
                    return SetupExitCodes.Error;
            }

            if (!DesktopRuntime.Satisfies(DesktopRuntime.InstalledVersions()))
            {
                Log.Write("runtime still not found after install");
                if (interactive) ShowManual(L(".NET Desktop Runtime kurulumdan sonra bulunamadı.", "The .NET Desktop Runtime was not found after installing it."));
                return SetupExitCodes.Error;
            }
            return SetupExitCodes.Ok;
        }
        finally
        {
            try
            {
                temp.Delete(recursive: true);
            }
            catch
            {
            }
        }
    }

    private static void ShowManual(string instruction)
        => Message(instruction,
            L($"Solovix'i kurmak için önce .NET {DesktopRuntime.Major} Desktop Runtime'ı (x64) Microsoft'un sayfasından kurun, sonra kurulumu yeniden çalıştırın:",
              $"To install Solovix, first install the .NET {DesktopRuntime.Major} Desktop Runtime (x64) from Microsoft's page, then run setup again:"),
            Icon.Warning, DesktopRuntime.DownloadPage);

    private static HttpClient NewClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Solovix-Setup");
        return http;
    }

    private static long? TryGetSize()
    {
        try
        {
            using var http = NewClient(TimeSpan.FromSeconds(8));
            using var req = new HttpRequestMessage(HttpMethod.Head, DesktopRuntime.DownloadUrl);
            using var resp = http.Send(req);
            return resp.IsSuccessStatusCode ? resp.Content.Headers.ContentLength : null;
        }
        catch
        {
            return null;
        }
    }

    private static int Download(string target, bool showUi)
    {
        async Task<int> Work(Progress p)
        {
            try
            {
                using var http = NewClient(TimeSpan.FromMinutes(30));
                using var resp = await http.GetAsync(DesktopRuntime.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, p.Cancel.Token);
                resp.EnsureSuccessStatusCode();
                // aka.ms must end at Microsoft's own download host.
                var host = resp.RequestMessage?.RequestUri?.Host ?? "";
                if (!(host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase) || host.Equals("microsoft.com", StringComparison.OrdinalIgnoreCase)))
                {
                    Log.Write("unexpected download host: " + host);
                    return SetupExitCodes.DownloadFailed;
                }
                Log.Write("downloading " + resp.RequestMessage?.RequestUri);
                var total = resp.Content.Headers.ContentLength;
                await using var src = await resp.Content.ReadAsStreamAsync(p.Cancel.Token);
                await using var dst = File.Create(target);
                var buffer = new byte[1 << 16];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buffer, p.Cancel.Token)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, n), p.Cancel.Token);
                    done += n;
                    if (total is > 0)
                    {
                        p.Percent = (int)(done * 100 / total.Value);
                        p.Text = L($"{done / 1048576} / {total.Value / 1048576} MB indirildi",
                            $"{done / 1048576} of {total.Value / 1048576} MB downloaded");
                    }
                }
                Log.Write($"downloaded {done} bytes");
                return SetupExitCodes.Ok;
            }
            catch (OperationCanceledException) when (p.Cancel.IsCancellationRequested)
            {
                Log.Write("download cancelled");
                return SetupExitCodes.Cancelled;
            }
            catch (Exception ex)
            {
                Log.Write("download failed: " + ex.Message);
                return SetupExitCodes.DownloadFailed;
            }
        }

        var title = L($".NET {DesktopRuntime.Major} Desktop Runtime indiriliyor…", $"Downloading the .NET {DesktopRuntime.Major} Desktop Runtime…");
        var text = L("Microsoft'tan indiriliyor.", "Downloading from Microsoft.");
        return showUi ? RunWithProgress(title, text, canCancel: true, Work) : Work(new Progress()).GetAwaiter().GetResult();
    }

    private static int Install(string installer, bool showUi)
    {
        Task<int> Work(Progress _) => Task.Run(() =>
        {
            var psi = new ProcessStartInfo(installer) { UseShellExecute = false };
            foreach (var a in new[] { "/install", "/quiet", "/norestart" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("The runtime installer did not start.");
            p.WaitForExit();
            return p.ExitCode;
        });

        var title = L($".NET {DesktopRuntime.Major} Desktop Runtime kuruluyor…", $"Installing the .NET {DesktopRuntime.Major} Desktop Runtime…");
        var text = L("Bu bir iki dakika sürebilir.", "This can take a minute or two.");
        return showUi ? RunWithProgress(title, text, canCancel: false, Work) : Work(new Progress()).GetAwaiter().GetResult();
    }
}
