using Solovix.Core.Control;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class SetupArgumentsTests
{
    [Fact]
    public void NoArguments_AreTheWizardDefaults()
    {
        var a = SetupArguments.Parse([]);
        Assert.Equal(SetupUiLevel.Normal, a.Ui);
        Assert.Equal(InstallType.GuiAndTerminal, a.Type);
        Assert.True(a.Autostart && a.AddToPath && a.DesktopShortcut && a.StartMenu);
        Assert.True(a.LaunchAfterInstall);
        Assert.False(a.InstallRuntime);
        Assert.Empty(a.Errors);
        Assert.EndsWith(@"\Solovix", a.InstallDirectory);
    }

    [Fact]
    public void Quiet_WithOptions()
    {
        var a = SetupArguments.Parse(["/quiet", "/type=terminal", @"/dir=C:\Tools\Solovix", "/noautostart", "/nopath", "/nodesktop"]);
        Assert.Equal(SetupUiLevel.Quiet, a.Ui);
        Assert.True(a.Unattended);
        Assert.Equal(InstallType.TerminalOnly, a.Type);
        Assert.Equal(@"C:\Tools\Solovix", a.InstallDirectory);
        Assert.False(a.Autostart);
        Assert.False(a.AddToPath);
        Assert.False(a.DesktopShortcut);
        Assert.True(a.StartMenu);
        Assert.False(a.LaunchAfterInstall); // unattended installs do not open the app unless /launch
        Assert.Empty(a.Errors);
    }

    [Theory]
    [InlineData("/silent", SetupUiLevel.Silent)]
    [InlineData("/passive", SetupUiLevel.Silent)]
    [InlineData("--quiet", SetupUiLevel.Quiet)]
    [InlineData("-Q", SetupUiLevel.Quiet)]
    [InlineData("/VERYSILENT", SetupUiLevel.Quiet)]
    public void UiLevels(string arg, SetupUiLevel level) => Assert.Equal(level, SetupArguments.Parse([arg]).Ui);

    [Fact]
    public void Quiet_WinsOverSilent_InAnyOrder()
    {
        Assert.Equal(SetupUiLevel.Quiet, SetupArguments.Parse(["/quiet", "/silent"]).Ui);
        Assert.Equal(SetupUiLevel.Quiet, SetupArguments.Parse(["/silent", "/quiet"]).Ui);
    }

    [Theory]
    [InlineData("/type=full", InstallType.GuiAndTerminal)]
    [InlineData("/type:GUI", InstallType.GuiOnly)]
    [InlineData("--type=terminal", InstallType.TerminalOnly)]
    public void Types(string arg, InstallType type) => Assert.Equal(type, SetupArguments.Parse([arg]).Type);

    [Fact]
    public void QuotedDir_AndLaunchSwitches()
    {
        var a = SetupArguments.Parse(["/silent", "/dir=\"D:\\Apps\\Solovix\"", "/launch", "/installruntime"]);
        Assert.Equal(@"D:\Apps\Solovix", a.InstallDirectory);
        Assert.True(a.LaunchAfterInstall);
        Assert.True(a.InstallRuntime);
        Assert.False(SetupArguments.Parse(["/nolaunch"]).LaunchAfterInstall);
    }

    [Theory]
    [InlineData("/type=everything")]
    [InlineData("/dir=relative\\path")]
    [InlineData("/dir=")]
    [InlineData("/bogus")]
    [InlineData("plainword")]
    public void BadArguments_AreReported(string arg) => Assert.Single(SetupArguments.Parse([arg]).Errors);

    [Theory]
    [InlineData(true, false, false, false, RuntimeStep.RunWizard)]
    [InlineData(true, true, true, true, RuntimeStep.RunWizard)]
    [InlineData(false, true, false, false, RuntimeStep.InstallBundled)]
    [InlineData(false, true, true, false, RuntimeStep.InstallBundled)]
    [InlineData(false, false, false, false, RuntimeStep.AskToDownload)]
    [InlineData(false, false, true, false, RuntimeStep.FailMissing)]
    [InlineData(false, false, true, true, RuntimeStep.Download)]
    public void RuntimePlan_Decides(bool present, bool bundled, bool quiet, bool allowInstall, RuntimeStep expected)
    {
        var args = new List<string>();
        if (quiet) args.Add("/quiet");
        if (allowInstall) args.Add("/installruntime");
        Assert.Equal(expected, RuntimePlan.Decide(SetupArguments.Parse(args), present, bundled));
    }

    [Theory]
    [InlineData(new[] { "8.0.34", "10.0.16" }, false)]
    [InlineData(new[] { "8.0.34", "11.0.1" }, true)]
    [InlineData(new[] { "11.0.0-rc.2.26512.1" }, false)]
    [InlineData(new[] { "11.2.5" }, true)]
    [InlineData(new[] { "12.0.0" }, false)]
    [InlineData(new string[0], false)]
    public void DesktopRuntime_Satisfies(string[] versions, bool ok) => Assert.Equal(ok, DesktopRuntime.Satisfies(versions));

    [Fact]
    public void DesktopRuntime_FakeOverride_AndRealDetection()
    {
        Assert.False(DesktopRuntime.IsInstalled(n => n == DesktopRuntime.FakeEnvVar ? "missing" : null));
        Assert.True(DesktopRuntime.IsInstalled(n => n == DesktopRuntime.FakeEnvVar ? "present" : null));
        // Real detection: whatever 11.x is in the standard dotnet folder is found (CI images may have none).
        var shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", DesktopRuntime.FrameworkName);
        var onDisk = Directory.Exists(shared) ? Directory.GetDirectories(shared).Select(Path.GetFileName).OfType<string>().ToList() : [];
        var found = DesktopRuntime.InstalledVersions();
        Assert.All(onDisk, v => Assert.Contains(v, found, StringComparer.OrdinalIgnoreCase));
    }
}

public sealed class ArpEntryTests
{
    [Fact]
    public void ProductVersion_IsThreePartVersion_WithoutCommitSuffix()
    {
        // build.bat passes -p:Version=<tag>; the ARP DisplayVersion must equal it (winget PackageVersion).
        var v = InstallPlan.ProductVersion(typeof(InstallPlan).Assembly);
        Assert.Matches(@"^\d+\.\d+\.\d+$", v);
        Assert.Equal("Solovix", InstallPlan.ProductName);
        Assert.Equal("rusenorcun", InstallPlan.Publisher);
        Assert.EndsWith(@"\Uninstall\Solovix", InstallPlan.UninstallKey);
    }
}
