using Solovix.Core.Control;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class InstallPlanTests
{
    private static readonly string[] Payload =
    [
        "Solovix.App.exe", "Solovix.App.dll", "Solovix.Core.dll", "Solovix.Uninstall.exe", "Assets/icon.ico",
        "bin/solovix.exe", "bin/solovix-daemon.exe", "bin/add-to-path.ps1", "bin\\remove-from-path.cmd", "bin/"
    ];

    [Fact]
    public void InstallPlan_TerminalOnly_ExcludesGuiFiles()
    {
        var kept = Payload.Where(p => InstallPlan.IncludeFile(InstallType.TerminalOnly, p)).ToList();
        Assert.Equal(["Solovix.Uninstall.exe", "bin/solovix.exe", "bin/solovix-daemon.exe", "bin/add-to-path.ps1", "bin\\remove-from-path.cmd"], kept);
    }

    [Theory]
    [InlineData(InstallType.GuiAndTerminal)]
    [InlineData(InstallType.GuiOnly)]
    public void InstallPlan_GuiTypes_KeepEverything_TheGuiNeedsTheDaemonInBin(InstallType type)
    {
        Assert.All(Payload.Where(p => !p.EndsWith('/')), p => Assert.True(InstallPlan.IncludeFile(type, p), p));
    }

    [Fact]
    public void AutostartCommand_DependsOnType()
    {
        Assert.Equal("\"C:\\S\\Solovix.App.exe\" --minimized", InstallPlan.AutostartCommand(InstallType.GuiOnly, @"C:\S"));
        Assert.Equal("\"C:\\S\\bin\\solovix-daemon.exe\"", InstallPlan.AutostartCommand(InstallType.TerminalOnly, @"C:\S"));
    }

    [Fact]
    public void Detect_ReadsTheInstallFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "solovix_detect_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "bin"));
            Assert.Null(InstallPlan.Detect(dir));
            File.WriteAllText(Path.Combine(dir, "bin", "solovix.exe"), "");
            Assert.Equal(InstallType.TerminalOnly, InstallPlan.Detect(dir));
            File.WriteAllText(Path.Combine(dir, "Solovix.App.exe"), "");
            Assert.Equal(InstallType.GuiAndTerminal, InstallPlan.Detect(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
