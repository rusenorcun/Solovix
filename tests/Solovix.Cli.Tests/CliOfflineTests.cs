using System.Text.Json.Nodes;
using Solovix.Cli;
using Solovix.Core.Config;
using Xunit;

namespace Solovix.Cli.Tests;

/// <summary>Commands that work without the daemon: they read and write the config files.</summary>
public sealed class CliOfflineTests : IAsyncDisposable
{
    private readonly CliHarness _h = new();

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    [Fact]
    public async Task UnknownCommand_IsUsageError_WithJsonShape()
    {
        var r = await _h.RunAsync("frobnicate", "--json");
        Assert.Equal(ExitCodes.Usage, r.ExitCode);
        var e = r.Json;
        Assert.False(e["ok"]!.GetValue<bool>());
        Assert.Equal(2, e["exit_code"]!.GetValue<int>());
        Assert.Equal("usage", e["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ConfigSet_AcceptsAlias_WritesFile_AndGetReadsIt()
    {
        var set = await _h.RunAsync("config", "set", "queue.policy", "smallest", "--json");
        Assert.Equal(0, set.ExitCode);
        Assert.Equal("smallest_model_first", set.Json["value"]!.GetValue<string>());
        Assert.Equal("offline", set.Json["daemon"]!.GetValue<string>());
        Assert.True(set.Json["changed"]!.GetValue<bool>());

        Assert.Contains("\"policy\": \"smallest_model_first\"", File.ReadAllText(_h.Paths.ConfigFile));

        var get = await _h.RunAsync("config", "get", "queue.policy");
        Assert.Equal("smallest_model_first", get.Out.Trim());

        var again = await _h.RunAsync("config", "set", "queue.policy", "smallest_model_first", "--json");
        Assert.False(again.Json["changed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ConfigSet_InvalidValue_IsUsageError_UnknownKey_IsNotFound()
    {
        var bad = await _h.RunAsync("config", "set", "gateway.port", "0", "--json");
        Assert.Equal(ExitCodes.Usage, bad.ExitCode);
        Assert.Equal("invalid_value", bad.Json["error"]!["code"]!.GetValue<string>());

        var unknown = await _h.RunAsync("config", "get", "gateway.nope", "--json");
        Assert.Equal(ExitCodes.NotFound, unknown.ExitCode);
    }

    [Fact]
    public async Task ConfigGet_All_HasEveryKey()
    {
        var r = await _h.RunAsync("config", "get", "--json");
        Assert.Equal(0, r.ExitCode);
        var obj = r.Json.AsObject();
        foreach (var k in ConfigKeys.All) Assert.True(obj.ContainsKey(k.Name), k.Name);
    }

    [Fact]
    public async Task ConfigValidate_BrokenFile_Exit6_AndFileUntouched()
    {
        await _h.RunAsync("config", "set", "queue.max_skip", "5");
        const string broken = "{ \"gateway\": { \"port\": 0 } }";
        File.WriteAllText(_h.Paths.ConfigFile, broken);

        var r = await _h.RunAsync("config", "validate", "--json");
        Assert.Equal(ExitCodes.ConfigInvalid, r.ExitCode);
        Assert.False(r.Json["ok"]!.GetValue<bool>());
        Assert.Contains("gateway.port", r.Json["errors"]![0]!["message"]!.GetValue<string>());
        Assert.Equal(broken, File.ReadAllText(_h.Paths.ConfigFile));
    }

    [Fact]
    public async Task Engine_Add_Edit_Remove_ManagesItsFile()
    {
        var add = await _h.RunAsync("engine", "add", "llama", "--type", "llamacpp", "--port", "8080", "--models", "a,b", "--json");
        Assert.Equal(0, add.ExitCode);
        var file = _h.Paths.EngineFile("llama");
        Assert.True(File.Exists(file));

        var dup = await _h.RunAsync("engine", "add", "llama", "--port", "8080");
        Assert.Equal(ExitCodes.Usage, dup.ExitCode);

        var edit = await _h.RunAsync("engine", "edit", "llama", "--port", "8081", "--auto-start");
        Assert.Equal(0, edit.ExitCode);
        var show = await _h.RunAsync("engine", "show", "llama", "--json");
        Assert.Equal(8081, show.Json["engine"]!["port"]!.GetValue<int>());
        Assert.True(show.Json["engine"]!["auto_start"]!.GetValue<bool>());
        Assert.Equal("llamacpp", show.Json["engine"]!["type"]!.GetValue<string>());
        Assert.Equal(2, show.Json["engine"]!["models"]!.AsArray().Count);

        var list = await _h.RunAsync("engine", "list", "--json");
        Assert.Equal("llama", list.Json[0]!["id"]!.GetValue<string>());

        var rm = await _h.RunAsync("engine", "remove", "llama", "--yes");
        Assert.Equal(0, rm.ExitCode);
        Assert.False(File.Exists(file));

        var missing = await _h.RunAsync("engine", "show", "llama");
        Assert.Equal(ExitCodes.NotFound, missing.ExitCode);
    }

    [Fact]
    public async Task Pin_Add_List_Disable_Remove()
    {
        Assert.Equal(0, (await _h.RunAsync("pin", "add", "9100", "127.0.0.1:18082", "--name", "strata")).ExitCode);
        var list = await _h.RunAsync("pin", "list", "--json");
        var pin = list.Json[0]!;
        Assert.Equal(9100, pin["port"]!.GetValue<int>());
        Assert.Equal("127.0.0.1:18082", pin["target"]!.GetValue<string>());
        Assert.Equal("strata", pin["name"]!.GetValue<string>());
        Assert.True(pin["enabled"]!.GetValue<bool>());

        Assert.Equal(0, (await _h.RunAsync("pin", "disable", "9100")).ExitCode);
        Assert.False((await _h.RunAsync("pin", "list", "--json")).Json[0]!["enabled"]!.GetValue<bool>());

        Assert.Equal(0, (await _h.RunAsync("pin", "remove", "9100")).ExitCode);
        Assert.Empty((await _h.RunAsync("pin", "list", "--json")).Json.AsArray());
        Assert.Equal(ExitCodes.NotFound, (await _h.RunAsync("pin", "remove", "9100")).ExitCode);
    }

    [Fact]
    public async Task Shortcuts_ChangeTheSameKeys()
    {
        await _h.RunAsync("policy", "queue", "affinity");
        await _h.RunAsync("policy", "eviction", "park");
        await _h.RunAsync("safepark", "off");
        await _h.RunAsync("gaming", "on");
        await _h.RunAsync("origin", "add", "http://localhost:3000/");
        await _h.RunAsync("ignore-port", "add", "5000");

        var all = (await _h.RunAsync("config", "get", "--json")).Json;
        Assert.Equal("engine_affinity", all["queue.policy"]!.GetValue<string>());
        Assert.Equal("park_to_ram", all["memory.eviction"]!.GetValue<string>());
        Assert.False(all["memory.safe_parking"]!.GetValue<bool>());
        Assert.True(all["gaming.enabled"]!.GetValue<bool>());
        Assert.Contains("http://localhost:3000", all["gateway.allowed_origins"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains(5000, all["gateway.ignore_ports"]!.AsArray().Select(n => n!.GetValue<int>()));

        Assert.Equal("engine_affinity", (await _h.RunAsync("policy", "queue")).Out.Trim());
        Assert.Equal(ExitCodes.Usage, (await _h.RunAsync("ignore-port", "add", "99999")).ExitCode);
    }

    [Fact]
    public async Task DaemonCommands_WithoutDaemon_Exit3_WithHint()
    {
        var r = await _h.RunAsync("models", "list", "--json");
        Assert.Equal(ExitCodes.DaemonNotRunning, r.ExitCode);
        var e = r.Json;
        Assert.Equal("daemon_not_running", e["error"]!["code"]!.GetValue<string>());
        Assert.Contains("solovix start", e["error"]!["hint"]!.GetValue<string>());

        var status = await _h.RunAsync("status", "--json");
        Assert.Equal(ExitCodes.DaemonNotRunning, status.ExitCode);
        Assert.Equal("stopped", status.Json["daemon"]!.GetValue<string>());
    }

    [Fact]
    public async Task Autostart_And_Path_UseTheInjectedStores()
    {
        var on = await _h.RunAsync("autostart", "on", "--json");
        Assert.Equal(0, on.ExitCode);
        var value = _h.RunKey.Get("Solovix");
        Assert.NotNull(value);
        Assert.Contains("solovix-daemon.exe", value); // no GUI in the test bin folder
        var status = (await _h.RunAsync("autostart", "status", "--json")).Json;
        Assert.True(status["enabled"]!.GetValue<bool>());

        // Also before sign-in: a boot task that starts the same daemon.
        Assert.True(on.Json["before_sign_in"]!.GetValue<bool>());
        Assert.True(status["before_sign_in"]!.GetValue<bool>());
        Assert.EndsWith("solovix-daemon.exe", status["boot_daemon"]!.GetValue<string>());
        Assert.Contains("<LogonType>S4U</LogonType>", _h.Tasks.Tasks["Solovix"]);

        var signInOnly = await _h.RunAsync("autostart", "on", "--sign-in-only", "--json");
        Assert.False(signInOnly.Json["before_sign_in"]!.GetValue<bool>());
        Assert.Empty(_h.Tasks.Tasks);
        Assert.NotNull(_h.RunKey.Get("Solovix"));

        Assert.Equal(0, (await _h.RunAsync("autostart", "on")).ExitCode);
        Assert.Equal(0, (await _h.RunAsync("autostart", "off")).ExitCode);
        Assert.Null(_h.RunKey.Get("Solovix"));
        Assert.Empty(_h.Tasks.Tasks);

        Assert.Equal(0, (await _h.RunAsync("path", "add")).ExitCode);
        Assert.Contains(_h.Bin, _h.UserPath.Value);
        Assert.StartsWith(@"C:\Windows\system32", _h.UserPath.Value);
        Assert.True((await _h.RunAsync("path", "status", "--json")).Json["registered"]!.GetValue<bool>());
        Assert.Equal(0, (await _h.RunAsync("path", "remove")).ExitCode);
        Assert.Equal(@"C:\Windows\system32", _h.UserPath.Value);
    }

    [Fact]
    public async Task Skill_Install_WritesIntoTheAgentFolder()
    {
        var r = await _h.RunAsync("skill", "install", "--target", "claude", "--json");
        Assert.Equal(0, r.ExitCode);
        var path = Path.Combine(_h.Home, ".claude", "skills", "solovix", "SKILL.md");
        Assert.Equal(path, r.Json["path"]!.GetValue<string>());
        Assert.StartsWith("---", File.ReadAllText(path));
        Assert.Equal(ExitCodes.Usage, (await _h.RunAsync("skill", "install", "--target", "vim")).ExitCode);
    }

    [Fact]
    public async Task Version_And_ConfigPath()
    {
        var v = await _h.RunAsync("version", "--json");
        Assert.Matches(@"^\d+\.\d+\.\d+", v.Json["version"]!.GetValue<string>());
        var p = await _h.RunAsync("config", "path", "--json");
        Assert.Equal(_h.Paths.ConfigFile, p.Json["config"]!.GetValue<string>());
    }

    [Fact]
    public void Completions_CompleteCommandNames()
    {
        var root = CliApp.BuildTree(new CliContext { IsTty = false });
        Assert.Contains("unload", Solovix.Cli.Commands.OtherCommands.Completions(root, "solovix models un", null));
        Assert.Contains("config", Solovix.Cli.Commands.OtherCommands.Completions(root, "solovix con", null));
        Assert.DoesNotContain(Solovix.Cli.Commands.OtherCommands.Completions(root, "solovix ", null), c => c.StartsWith("__"));
    }
}
