using System.Text.Json.Nodes;
using Solovix.Cli;
using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Tests;

namespace Solovix.Cli.Tests;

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
    public string? GetXml(string name) => Tasks.GetValueOrDefault(name);
    public void Create(string name, string xml) => Tasks[name] = xml;
    public void Delete(string name) => Tasks.Remove(name);
}

public sealed class FakeUserPath(string? initial) : IUserPathStore
{
    public string? Value { get; private set; } = initial;
    public string? Read() => Value;
    public void Write(string value) => Value = value;
    public void Broadcast() { }
}

public sealed record CliRun(int ExitCode, string Out, string Err)
{
    public JsonNode Json => JsonNode.Parse(Out) ?? throw new InvalidOperationException("no JSON: " + Out + Err);
}

/// <summary>Runs CLI commands in-process against a temp config folder, a private pipe and fake registry stores.
/// `start` runs a real DaemonHost in this process (mock discovery, plenty of memory).</summary>
public sealed class CliHarness : IAsyncDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "solovix_cli_" + Guid.NewGuid().ToString("N"));
    public string Pipe { get; } = "solovix-clitest-" + Guid.NewGuid().ToString("N");
    public FakeRunKey RunKey { get; } = new();
    public FakeScheduledTasks Tasks { get; } = new();
    public FakeUserPath UserPath { get; } = new(@"C:\Windows\system32");
    public TestEngines Engines { get; } = new();
    public FakeTakeoverSystem Takeover { get; }
    public DaemonHost? Host { get; private set; }
    public int[] DiscoveryPorts { get; set; } = [];

    public ConfigPaths Paths => new(Path.Combine(Dir, "data"), Path.Combine(Dir, "run"));
    public string Bin => Path.Combine(Dir, "bin");
    public string Home => Path.Combine(Dir, "home");

    public CliHarness()
    {
        Directory.CreateDirectory(Bin);
        Directory.CreateDirectory(Home);
        Takeover = new FakeTakeoverSystem(Dir);
        Takeover.StrataRoot = Path.Combine(Dir, "strata");
        Directory.CreateDirectory(Path.Combine(Dir, "strata"));
    }

    public Task<CliRun> RunAsync(params string[] args) => RunInAsync("en", args);

    public async Task<CliRun> RunInAsync(string lang, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var ctx = CreateContext(output, error);
        var code = await CliApp.RunAsync(["--lang", lang, .. args], ctx);
        return new CliRun(code, output.ToString(), error.ToString());
    }

    public CliContext CreateContext(TextWriter output, TextWriter error)
    {
        return new CliContext
        {
            Out = output,
            Err = error,
            In = new StringReader(""),
            Paths = Paths,
            PipeName = Pipe,
            RunKey = RunKey,
            Tasks = Tasks,
            UserPath = UserPath,
            BinDirectory = Bin,
            HomeDirectory = Home,
            Clients = Solovix.Core.Connections.ClientPaths.ForHome(Home),
            StrataRoot = Path.Combine(Dir, "strata"),
            TakeoverSystem = Takeover,
            IsTty = false,
            IsInteractiveInput = false,
            StartTimeout = TimeSpan.FromSeconds(10),
            StartDaemonOverride = StartDaemonAsync
        };
    }

    private async Task<DaemonLauncher.LaunchResult> StartDaemonAsync(CliContext ctx, CancellationToken ct)
    {
        if (Host is { IsRunning: true }) return new DaemonLauncher.LaunchResult(true, true, Environment.ProcessId, null);
        var host = DaemonHost.TryAcquire(new DaemonHostOptions
        {
            Paths = Paths,
            PipeName = Pipe,
            MutexName = ControlPipe.MutexNameFor(Pipe),
            Memory = new TestEngines.PlentyMemory(),
            ServiceManager = new TestEngines.CountingServiceManager(),
            Discovery = new TestEngines.FixedDiscovery(DiscoveryPorts),
            StrataRoot = Path.Combine(Dir, "strata"),
            TakeoverSystem = Takeover,
            GatewayPortOverride = 0,
            ConfigDebounce = TimeSpan.FromMilliseconds(100)
        });
        if (host is null) return new DaemonLauncher.LaunchResult(false, false, null, "mutex busy");
        Host = host;
        await host.StartAsync(ct);
        return new DaemonLauncher.LaunchResult(true, false, Environment.ProcessId, null);
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();
        await Takeover.DisposeAsync();
        await Engines.DisposeAsync();
        try { Directory.Delete(Dir, true); } catch { }
    }
}
