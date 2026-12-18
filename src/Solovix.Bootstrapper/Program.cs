using System.Diagnostics;
using System.Reflection;
using Solovix.Core.Control;
using static Solovix.Bootstrapper.Dialogs;

namespace Solovix.Bootstrapper;

/// <summary>
/// Solovix-Setup.exe / Solovix-Setup-Offline.exe. Makes sure the .NET 11 Desktop Runtime is installed, then runs
/// the WPF wizard it carries with the same arguments and returns its exit code (see <see cref="SetupExitCodes"/>).
/// </summary>
internal static class Program
{
    private const string WizardResource = "wizard.exe";
    private const string RuntimeResource = "runtime.exe";

    [STAThread]
    private static int Main(string[] argv)
    {
        var args = SetupArguments.Parse(argv);
        Log.Enabled = args.Unattended || args.Errors.Count > 0;
        Log.Write($"Solovix Setup launcher {InstallPlan.ProductVersion(typeof(Program).Assembly)}: {string.Join(' ', argv)}");
        try
        {
            return Run(args, argv);
        }
        catch (Exception ex)
        {
            Log.Write("failed: " + ex);
            if (!args.Unattended) Message(L("Kurulum başarısız oldu.", "Setup failed."), ex.Message, Icon.Error);
            return SetupExitCodes.Error;
        }
    }

    private static int Run(SetupArguments args, string[] argv)
    {
        if (args.Errors.Count > 0)
        {
            foreach (var e in args.Errors) Log.Write("error: " + e);
            if (!args.Unattended)
            {
                Message(L("Geçersiz argüman.", "Invalid argument."),
                    string.Join("\n", args.Errors) + "\n\n" + SetupArguments.Usage, Icon.Error);
            }
            return SetupExitCodes.InvalidArguments;
        }

        var assembly = typeof(Program).Assembly;
        var bundled = assembly.GetManifestResourceInfo(RuntimeResource) is not null;
        var present = DesktopRuntime.IsInstalled();
        var step = RuntimePlan.Decide(args, present, bundled);
        Log.Write($".NET Desktop Runtime {DesktopRuntime.Major}: {(present ? "present" : "missing")} -> {step}");

        var reboot = false;
        if (step != RuntimeStep.RunWizard)
        {
            var code = RuntimeSetup.Ensure(step, args, assembly, RuntimeResource, out reboot);
            if (code != SetupExitCodes.Ok) return code;
        }

        var result = RunWizard(args, argv, assembly);
        return result == SetupExitCodes.Ok && reboot ? SetupExitCodes.RebootRequired : result;
    }

    private static int RunWizard(SetupArguments args, string[] argv, Assembly assembly)
    {
        using var stream = assembly.GetManifestResourceStream(WizardResource);
        if (stream is null)
        {
            Log.Write("wizard missing from the launcher");
            if (!args.Unattended) Message(L("Kurulum paketi eksik.", "The setup package is incomplete."), L("build.bat ile derleyin.", "Build it with build.bat."), Icon.Error);
            return SetupExitCodes.Error;
        }

        var temp = Directory.CreateTempSubdirectory("Solovix-Setup-");
        try
        {
            var wizard = Path.Combine(temp.FullName, "Solovix-Setup-Wizard.exe");
            using (var file = File.Create(wizard)) stream.CopyTo(file);

            var psi = new ProcessStartInfo(wizard) { UseShellExecute = false, WorkingDirectory = temp.FullName };
            foreach (var a in argv) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("The wizard did not start.");
            p.WaitForExit();
            Log.Write($"wizard exit code {p.ExitCode}");
            return p.ExitCode;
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
}

/// <summary>Unattended runs log to %TEMP%\Solovix-Setup.log (the wizard appends to the same file).</summary>
internal static class Log
{
    public static bool Enabled;

    public static void Write(string line)
    {
        if (!Enabled) return;
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "Solovix-Setup.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [launcher] {line}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
