using Solovix.Core.Control;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class FakeRunKey : IRunKeyStore
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Get(string name) => Values.GetValueOrDefault(name);
    public void Set(string name, string value) => Values[name] = value;
    public void Delete(string name) => Values.Remove(name);
}

public sealed class FakeScheduledTasks : IScheduledTaskStore
{
    public Dictionary<string, string> Tasks { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Deletes { get; private set; }
    public string? GetXml(string name) => Tasks.GetValueOrDefault(name);
    public void Create(string name, string xml) => Tasks[name] = xml;
    public void Delete(string name) { Tasks.Remove(name); Deletes++; }
}

public sealed class FakeUserPath(string? initial) : IUserPathStore
{
    public string? Value { get; private set; } = initial;
    public int Broadcasts { get; private set; }
    public string? Read() => Value;
    public void Write(string value) => Value = value;
    public void Broadcast() => Broadcasts++;
}

public sealed class RegistrationTests
{
    [Fact]
    public void Path_Add_IsIdempotent_AndKeepsOtherEntries()
    {
        var store = new FakeUserPath(@"C:\Tools;%USERPROFILE%\bin");
        var reg = new PathRegistration(store);

        Assert.False(reg.IsRegistered(@"C:\Solovix\bin"));
        Assert.True(reg.Add(@"C:\Solovix\bin"));
        Assert.False(reg.Add(@"c:\solovix\bin\"));
        Assert.Equal(@"C:\Tools;%USERPROFILE%\bin;C:\Solovix\bin", store.Value);
        Assert.True(reg.IsRegistered(@"C:\SOLOVIX\BIN"));
        Assert.Equal(1, store.Broadcasts);
    }

    [Fact]
    public void Path_Remove_RemovesOnlyThatEntry()
    {
        var store = new FakeUserPath(@"C:\Tools;C:\Solovix\bin\;D:\x");
        var reg = new PathRegistration(store);
        Assert.True(reg.Remove(@"C:\Solovix\bin"));
        Assert.Equal(@"C:\Tools;D:\x", store.Value);
        Assert.False(reg.Remove(@"C:\Solovix\bin"));
    }

    [Fact]
    public void Path_Add_ToEmptyPath()
    {
        var store = new FakeUserPath(null);
        Assert.True(new PathRegistration(store).Add(@"C:\S\bin"));
        Assert.Equal(@"C:\S\bin", store.Value);
    }

    [Fact]
    public void Autostart_OnOffStatus()
    {
        var run = new FakeRunKey();
        var a = new AutostartRegistration(run);
        Assert.Null(a.Command);
        a.Enable(AutostartRegistration.DaemonCommand(@"C:\S\bin\solovix-daemon.exe"));
        Assert.Equal("\"C:\\S\\bin\\solovix-daemon.exe\"", run.Values["Solovix"]);
        Assert.True(a.IsEnabled);
        a.Disable();
        Assert.False(a.IsEnabled);
        a.Disable(); // no throw when missing
    }

    [Fact]
    public void Autostart_GuiCommand_StartsMinimized()
    {
        Assert.Equal("\"C:\\S\\Solovix.App.exe\" --minimized", AutostartRegistration.GuiCommand(@"C:\S\Solovix.App.exe"));
    }

    [Fact]
    public void BootStart_IsABootTaskForThisUser_WithoutAStoredPassword()
    {
        var tasks = new FakeScheduledTasks();
        var boot = new BootStartRegistration(tasks);
        Assert.False(boot.IsEnabled);

        const string daemon = @"C:\Program Files\R&D Solovix\bin\solovix-daemon.exe";
        boot.Enable(daemon);

        var xml = System.Xml.Linq.XDocument.Parse(tasks.Tasks[BootStartRegistration.TaskName]);
        System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.NotNull(xml.Descendants(ns + "BootTrigger").SingleOrDefault());
        Assert.Equal("S4U", xml.Descendants(ns + "LogonType").Single().Value);
        Assert.Equal("LeastPrivilege", xml.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal(System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value, xml.Descendants(ns + "UserId").Single().Value);
        Assert.Equal("PT0S", xml.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal($"\"{daemon}\"", xml.Descendants(ns + "Command").Single().Value);
        Assert.Equal(daemon, boot.DaemonPath);
    }

    [Fact]
    public void BootStart_Uninstall_RemovesOnlyItsOwnTask()
    {
        var tasks = new FakeScheduledTasks();
        var boot = new BootStartRegistration(tasks);
        boot.Enable(@"D:\Other\bin\solovix-daemon.exe");

        Assert.False(boot.Disable(onlyUnder: @"C:\Program Files\Solovix"));
        Assert.True(boot.IsEnabled);
        Assert.True(boot.Disable(onlyUnder: @"D:\Other\"));
        Assert.False(boot.IsEnabled);
        Assert.False(boot.Disable());
        Assert.Equal(1, tasks.Deletes);
    }

    [Fact]
    public void DaemonLock_IsMachineWide_NotPerSession()
    {
        var name = ControlPipe.MutexNameFor("solovix-locktest-" + Guid.NewGuid().ToString("N"));
        Assert.StartsWith(@"Global\", name);
        Assert.StartsWith(@"Global\", ControlPipe.DefaultMutexName);
        Assert.Contains(ControlPipe.DefaultName, ControlPipe.DefaultMutexName);
    }
}
