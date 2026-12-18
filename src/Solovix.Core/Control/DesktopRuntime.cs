using System.IO;
using Microsoft.Win32;

namespace Solovix.Core.Control;

/// <summary>
/// Is the .NET Desktop Runtime the Solovix GUI and wizard need (Microsoft.WindowsDesktop.App 11.x, x64) installed?
/// BCL-only: linked into the NativeAOT launcher.
/// </summary>
public static class DesktopRuntime
{
    public const int Major = 11;
    public const string FrameworkName = "Microsoft.WindowsDesktop.App";

    /// <summary>Official Microsoft link: always the latest 11.0 Desktop Runtime for x64 (redirects to builds.dotnet.microsoft.com).</summary>
    public const string DownloadUrl = "https://aka.ms/dotnet/11.0/windowsdesktop-runtime-win-x64.exe";

    /// <summary>Microsoft's download page, shown when the launcher cannot install the runtime itself.</summary>
    public const string DownloadPage = "https://dotnet.microsoft.com/download/dotnet/11.0";

    /// <summary>Test hook: SOLOVIX_SETUP_FAKE_RUNTIME=missing|present overrides detection (the launcher only reads it).</summary>
    public const string FakeEnvVar = "SOLOVIX_SETUP_FAKE_RUNTIME";

    /// <summary>Test hook: SOLOVIX_SETUP_DRYRUN=1 makes the launcher stop right before running the runtime installer (exit 1602).</summary>
    public const string DryRunEnvVar = "SOLOVIX_SETUP_DRYRUN";

    /// <summary>A release (no preview) 11.x version is present.</summary>
    public static bool Satisfies(IEnumerable<string> versions, int major = Major)
        => versions.Any(v => IsUsable(v, major));

    public static bool IsUsable(string version, int major = Major)
    {
        var v = version.Trim();
        if (v.Contains('-')) return false; // previews / RCs are not what a release build targets
        return Version.TryParse(v, out var parsed) && parsed.Major == major;
    }

    /// <summary>Installed versions: the setup registry (the runtime installer writes the 32-bit view) plus the shared folder.</summary>
    public static IReadOnlyList<string> InstalledVersions()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = hklm.OpenSubKey($@"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\{FrameworkName}");
                if (key is not null) found.UnionWith(key.GetValueNames());
            }
            catch
            {
            }
        }
        foreach (var root in DotnetRoots())
        {
            try
            {
                var dir = Path.Combine(root, "shared", FrameworkName);
                if (Directory.Exists(dir)) found.UnionWith(Directory.GetDirectories(dir).Select(Path.GetFileName).OfType<string>());
            }
            catch
            {
            }
        }
        return found.ToList();
    }

    public static bool IsInstalled(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        switch (env(FakeEnvVar)?.Trim().ToLowerInvariant())
        {
            case "missing": return false;
            case "present": return true;
        }
        return Satisfies(InstalledVersions());
    }

    private static IEnumerable<string> DotnetRoots()
    {
        string? location = null;
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var key = hklm.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64");
            location = key?.GetValue("InstallLocation") as string;
        }
        catch
        {
        }
        if (!string.IsNullOrWhiteSpace(location)) yield return location!;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
    }
}
