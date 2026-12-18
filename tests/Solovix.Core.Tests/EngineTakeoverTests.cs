using System.Net.Http.Json;
using System.Text;
using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Engines;
using Solovix.Core.Models;
using Solovix.Core.Takeover;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class EngineTakeoverTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "solovix_tk_" + Guid.NewGuid().ToString("N"));
    private readonly List<DaemonHost> _hosts = [];
    private readonly FakeTakeoverSystem _sys;

    public EngineTakeoverTests()
    {
        Directory.CreateDirectory(_dir);
        _sys = new FakeTakeoverSystem(_dir);
    }

    private ConfigPaths Paths => new(Path.Combine(_dir, "data"), Path.Combine(_dir, "run"));

    private sealed class MovableManualServiceManager(FakeTakeoverSystem sys) : IEngineServiceManager
    {
        private readonly HashSet<string> _managed = new(StringComparer.OrdinalIgnoreCase);
        public bool FailNextStart { get; set; }

        public bool IsManagedRunning(string host, int port) => _managed.Contains($"{host}:{port}");

        public Task<ServiceLease> EnsureEngineRunningAsync(BackendInfo backend, ManualEngineConfig? config, CancellationToken ct = default)
            => Task.FromResult(new ServiceLease($"{backend.Host}:{backend.Port}", false, config));

        public Task ReleaseEngineUsageAsync(ServiceLease lease) => Task.CompletedTask;

        public async Task<bool> StartManualEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default)
        {
            if (FailNextStart)
            {
                FailNextStart = false;
                return false;
            }
            await sys.StartFakeServerAsync(config.Port, config.EngineType, config.ManualModels.FirstOrDefault() ?? "llama-model");
            _managed.Add($"{config.Host}:{config.Port}");
            return true;
        }

        public async Task<bool> StopManagedEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default)
        {
            _managed.Remove($"{config.Host}:{config.Port}");
            await sys.StopServerOnPortAsync(config.Port);
            return true;
        }

        public async Task StopAllStartedBySolovixAsync()
        {
            foreach (var key in _managed.ToList())
            {
                var port = int.Parse(key.Split(':')[1]);
                await sys.StopServerOnPortAsync(port);
            }
            _managed.Clear();
        }
    }

    private async Task<DaemonHost> StartHostAsync(
        IEngineServiceManager? services = null,
        TimeSpan? healthTimeout = null,
        TimeSpan? shutdownTimeout = null)
    {
        var pipe = "solovix-tk-" + Guid.NewGuid().ToString("N");
        var host = DaemonHost.TryAcquire(new DaemonHostOptions
        {
            Paths = Paths,
            PipeName = pipe,
            MutexName = ControlPipe.MutexNameFor(pipe),
            Memory = new TestEngines.PlentyMemory(),
            ServiceManager = services ?? new TestEngines.CountingServiceManager(),
            Discovery = _sys.CreateIsolatedDiscovery(),
            StrataRoot = _sys.StrataRoot,
            TakeoverSystem = _sys,
            TakeoverHealthTimeout = healthTimeout ?? TimeSpan.FromSeconds(3),
            ShutdownReleaseTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(5),
            GatewayPortOverride = 0,
            ConfigDebounce = TimeSpan.FromMilliseconds(100)
        }) ?? throw new InvalidOperationException("mutex busy");
        _hosts.Add(host);
        await host.StartAsync();
        return host;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var h in _hosts) await h.DisposeAsync();
        await _sys.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // Ollama

    [Fact]
    public async Task Ollama_Takeover_And_Release_RestoresExactPreviousEnvAndPins()
    {
        _sys.OllamaTrayRunning = true;
        _sys.MemoryEnv.Write("OLLAMA_HOST", $"127.0.0.1:{_sys.OllamaDefaultPort}");
        await _sys.StartInitialOllamaAsync();
        var host = await StartHostAsync();
        var pubPort = _sys.OllamaDefaultPort;
        var expectedHidden = pubPort + _sys.HiddenPortOffset;

        var res = await host.Takeover.ApplyAsync(["ollama"], release: false);
        Assert.True(res.Ok);
        Assert.Equal($"127.0.0.1:{expectedHidden}", _sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.True(_sys.MemoryEnv.BroadcastCount >= 1);
        Assert.Equal(expectedHidden, _sys.ActiveOllamaPort);
        Assert.True(_sys.LastOllamaUsedTray);
        Assert.Contains(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == pubPort && p.TargetPort == expectedHidden);
        Assert.Contains(host.Runtime.Gateway.PinnedStatuses, p => p.Port == pubPort && p.Listening);

        var st = (await host.Takeover.GetOverviewAsync()).Engines.Single(e => e.Id == "ollama");
        Assert.Equal(TakeoverStatusKind.ThroughSolovix, st.State);
        Assert.True(st.ManagedBySolovix);

        var rel = await host.Takeover.ApplyAsync(["ollama"], release: true);
        Assert.True(rel.Ok);
        Assert.Equal($"127.0.0.1:{pubPort}", _sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.Equal(pubPort, _sys.ActiveOllamaPort);
        Assert.DoesNotContain(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == pubPort);
        Assert.False(File.Exists(Paths.TakeoverFile));
    }

    [Fact]
    public async Task Ollama_WhenEnvWasUnset_ReleaseDeletesEnv_AndBusyHiddenPortPicksNextFree()
    {
        await _sys.StartInitialOllamaAsync();
        var pubPort = _sys.OllamaDefaultPort;
        var busyHidden = pubPort + _sys.HiddenPortOffset;
        _sys.OccupyPort(busyHidden);

        var host = await StartHostAsync();
        var res = await host.Takeover.ApplyAsync(["ollama"], release: false);
        Assert.True(res.Ok);
        Assert.NotEqual(busyHidden, _sys.ActiveOllamaPort);
        Assert.True(_sys.ActiveOllamaPort > busyHidden);

        var rel = await host.Takeover.ApplyAsync(["ollama"], release: true);
        Assert.True(rel.Ok);
        Assert.Null(_sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.Equal(pubPort, _sys.ActiveOllamaPort);
    }

    [Fact]
    public async Task Ollama_PartialFailure_RollsBackEnvironmentAndEngine()
    {
        await _sys.StartInitialOllamaAsync();
        _sys.StartUnhealthyServer = true; // starts a broken server on hidden port that fails health check
        var host = await StartHostAsync(healthTimeout: TimeSpan.FromMilliseconds(700));

        var res = await host.Takeover.ApplyAsync(["ollama"], release: false);
        Assert.False(res.Ok);
        Assert.Equal("takeover_failed", res.Results[0].ErrorCode);
        Assert.Null(_sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.DoesNotContain(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == _sys.OllamaDefaultPort);
        Assert.False(File.Exists(Paths.TakeoverFile));
    }

    [Fact]
    public async Task Ollama_ManualSetup_IsRecognized_NotMovedAgain_AndPreservedOnRelease()
    {
        var pubPort = _sys.OllamaDefaultPort;
        var manualHidden = TestEngines.FreePort();
        _sys.MemoryEnv.Write("OLLAMA_HOST", $"127.0.0.1:{manualHidden}");
        await _sys.StartInitialOllamaAsync(manualHidden);

        var host = await StartHostAsync();
        host.Runtime.Settings.Patch(s => s.PinnedListeners.Add(new PinnedListenerConfig
        {
            Name = "Manual Ollama",
            Port = pubPort,
            TargetHost = "127.0.0.1",
            TargetPort = manualHidden,
            Enabled = true
        }));
        await host.RestartGatewayAsync("test");

        var st = (await host.Takeover.GetOverviewAsync()).Engines.Single(e => e.Id == "ollama");
        Assert.Equal(TakeoverStatusKind.ThroughSolovix, st.State);
        Assert.True(st.ManualSetup);
        Assert.False(st.ManagedBySolovix);

        var stopsBefore = _sys.StopOllamaCalls;
        var take = await host.Takeover.ApplyAsync(["ollama"], release: false);
        Assert.True(take.Ok);
        Assert.False(take.Results[0].Changed);
        Assert.Equal(stopsBefore, _sys.StopOllamaCalls);
        Assert.Equal(manualHidden, _sys.ActiveOllamaPort);

        var rel = await host.Takeover.ApplyAsync(["ollama"], release: true);
        Assert.True(rel.Ok);
        Assert.False(rel.Results[0].Changed);
        Assert.Equal($"127.0.0.1:{manualHidden}", _sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.Contains(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == pubPort && p.TargetPort == manualHidden);
    }

    [Fact]
    public async Task Ollama_PortInUseByExternalProxy_DoesNotTouchExternalProgram()
    {
        _sys.OllamaInstalled = true;
        var pubPort = _sys.OllamaDefaultPort;
        _sys.ForeignOwners[pubPort] = new PortOwner(pubPort, 4321, "python", @"C:\proxy\vram-proxy.py");
        _sys.AutostartOrigins[4321] = ("VRAM Proxy", null);

        var host = await StartHostAsync();
        var st = (await host.Takeover.GetOverviewAsync()).Engines.Single(e => e.Id == "ollama");
        Assert.Equal(TakeoverStatusKind.PortInUse, st.State);
        Assert.NotNull(st.Conflict);
        Assert.Equal(4321, st.Conflict!.Pid);
        Assert.Equal("python.exe", st.Conflict.Process);
        Assert.Equal("VRAM Proxy", st.Conflict.Task);
        Assert.Contains("Tekrar dene", st.ReasonTr);
        Assert.Contains("görevi/hizmeti devre dışı bırakın", st.ReasonTr);

        var res = await host.Takeover.ApplyAsync(["ollama"], release: false);
        Assert.False(res.Ok);
        Assert.Equal("port_in_use", res.Results[0].ErrorCode);
        Assert.Equal(0, _sys.ForeignProcessTouchedCount);
        Assert.Equal(0, _sys.StopOllamaCalls);
        Assert.Null(_sys.MemoryEnv.Read("OLLAMA_HOST"));
    }

    // Strata

    [Fact]
    public async Task Strata_Takeover_And_Release_RestoresPresetBytesIdentically()
    {
        var port1 = TestEngines.FreePort();
        var port2 = TestEngines.FreePort();
        var rawWithBomAndCustomFormatting =
            "{\r\n" +
            "  \"exe\": \"component:strata-q4-lite\",\r\n" +
            "  \"model_name\": \"qwen4-35b\",\r\n" +
            $"  \"port\": {port1},\r\n" +
            "  \"host\": \"127.0.0.1\",\r\n" +
            "  \"args\": [ \"--kv\", \"int8\" ]\r\n" +
            "}\r\n";

        var file1 = Path.Combine(_sys.StrataRoot!, "launch", "qwen4.json");
        File.WriteAllBytes(file1, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(rawWithBomAndCustomFormatting)]);
        await _sys.StartFakeServerAsync(port1, "strata", "qwen4-35b");
        _sys.ActiveStrataPorts["qwen4"] = port1;

        var file2 = _sys.WriteStrataPreset("qwen4-abl", port2, "qwen4-abl"); // offline preset
        var before1 = File.ReadAllBytes(file1);
        var before2 = File.ReadAllBytes(file2);

        var host = await StartHostAsync();
        var res = await host.Takeover.ApplyAsync(["strata"], release: false);
        Assert.True(res.Ok);
        Assert.NotEqual(before1, File.ReadAllBytes(file1));
        Assert.NotEqual(before2, File.ReadAllBytes(file2));
        Assert.Equal(port1 + _sys.HiddenPortOffset, _sys.ActiveStrataPorts["qwen4"]);
        Assert.False(_sys.ActiveStrataPorts.ContainsKey("qwen4-abl")); // offline preset stayed offline
        Assert.Contains(host.Runtime.Gateway.PinnedStatuses, p => p.Port == port1 && p.Listening);
        Assert.Contains(host.Runtime.Gateway.PinnedStatuses, p => p.Port == port2 && p.Listening);

        var rel = await host.Takeover.ApplyAsync(["strata"], release: true);
        Assert.True(rel.Ok);
        Assert.Equal(before1, File.ReadAllBytes(file1)); // byte-for-byte identical including BOM!
        Assert.Equal(before2, File.ReadAllBytes(file2));
        Assert.Equal(port1, _sys.ActiveStrataPorts["qwen4"]);
        Assert.DoesNotContain(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == port1 || p.Port == port2);
    }

    [Fact]
    public async Task Strata_BusyHiddenPort_And_RollbackOnFailure()
    {
        var port = TestEngines.FreePort();
        var file = _sys.WriteStrataPreset("qwen4", port);
        await _sys.StartFakeServerAsync(port, "strata", "qwen4-35b");
        _sys.ActiveStrataPorts["qwen4"] = port;
        var before = File.ReadAllBytes(file);

        var busyHidden = port + _sys.HiddenPortOffset;
        _sys.OccupyPort(busyHidden);

        var host = await StartHostAsync(healthTimeout: TimeSpan.FromMilliseconds(700));

        // 1) Inject start failure -> must roll back file bytes completely
        _sys.FailNextEngineStart = true;
        var failed = await host.Takeover.ApplyAsync(["strata"], release: false);
        Assert.False(failed.Ok);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.DoesNotContain(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == port);

        // 2) Succeeds on retry and skips busyHidden
        await _sys.StartFakeServerAsync(port, "strata", "qwen4-35b");
        _sys.ActiveStrataPorts["qwen4"] = port;
        var ok = await host.Takeover.ApplyAsync(["strata"], release: false);
        Assert.True(ok.Ok);
        Assert.True(_sys.ActiveStrataPorts["qwen4"] > busyHidden);

        await host.Takeover.ApplyAsync(["strata"], release: true);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Strata_ManualSetup_And_PortInUse()
    {
        var pubPort = TestEngines.FreePort();
        var shiftedPort = TestEngines.FreePort();
        var file = _sys.WriteStrataPreset("qwen4", shiftedPort);
        var before = File.ReadAllBytes(file);

        var host = await StartHostAsync();
        host.Runtime.Settings.Patch(s => s.PinnedListeners.Add(new PinnedListenerConfig
        {
            Name = "Strata Manual",
            Port = pubPort,
            TargetHost = "127.0.0.1",
            TargetPort = shiftedPort,
            Enabled = true
        }));
        await host.RestartGatewayAsync("test");

        var st = (await host.Takeover.GetOverviewAsync()).Engines.Single(e => e.Id == "strata");
        Assert.Equal(TakeoverStatusKind.ThroughSolovix, st.State);
        Assert.True(st.ManualSetup);

        Assert.False((await host.Takeover.ApplyAsync(["strata"], release: false)).Results[0].Changed);
        Assert.False((await host.Takeover.ApplyAsync(["strata"], release: true)).Results[0].Changed);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Contains(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == pubPort && p.TargetPort == shiftedPort);

        // Remove manual pin and simulate foreign process on shiftedPort -> PortInUse
        host.Runtime.Settings.Patch(s => s.PinnedListeners.Clear());
        await host.RestartGatewayAsync("test");
        _sys.ForeignOwners[shiftedPort] = new PortOwner(shiftedPort, 7777, "caddy", null);

        var blocked = await host.Takeover.ApplyAsync(["strata"], release: false);
        Assert.False(blocked.Ok);
        Assert.Equal("port_in_use", blocked.Results[0].ErrorCode);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Strata_OnlyPresetsNotPinnedByHand_AreMoved_AndUserPinsComeBack()
    {
        var manualPub = TestEngines.FreePort();
        var manualPort = TestEngines.FreePort();
        var directPort = TestEngines.FreePort();
        var manualFile = _sys.WriteStrataPreset("qwen4", manualPort);
        var directFile = _sys.WriteStrataPreset("qwen4-abl", directPort);
        await _sys.StartFakeServerAsync(manualPort, "strata", "qwen4-35b");
        _sys.ActiveStrataPorts["qwen4"] = manualPort;
        var manualBefore = File.ReadAllBytes(manualFile);
        var directBefore = File.ReadAllBytes(directFile);

        var host = await StartHostAsync();
        // The user's own setup: manualPub -> qwen4, plus a switched-off pin on the other preset's port.
        var userPin = new PinnedListenerConfig { Name = "Mine", Port = directPort, TargetHost = "127.0.0.1", TargetPort = 9, Enabled = false };
        host.Runtime.Settings.Patch(s =>
        {
            s.PinnedListeners.Add(new PinnedListenerConfig { Name = "Strata hand", Port = manualPub, TargetHost = "127.0.0.1", TargetPort = manualPort, Enabled = true });
            s.PinnedListeners.Add(userPin.Clone());
        });
        await host.RestartGatewayAsync("test");

        var st = (await host.Takeover.GetOverviewAsync()).Engines.Single(e => e.Id == "strata");
        Assert.Equal(TakeoverStatusKind.Direct, st.State);

        var take = await host.Takeover.ApplyAsync(["strata"], release: false);
        Assert.True(take.Ok);
        Assert.Equal(manualBefore, File.ReadAllBytes(manualFile)); // pinned by hand: never moved again
        Assert.NotEqual(directBefore, File.ReadAllBytes(directFile));
        Assert.Equal(manualPort, _sys.ActiveStrataPorts["qwen4"]);
        Assert.Equal(0, _sys.StopStrataCalls);

        var rel = await host.Takeover.ApplyAsync(["strata"], release: true);
        Assert.True(rel.Ok);
        Assert.Equal(directBefore, File.ReadAllBytes(directFile));
        var pins = host.Runtime.Settings.Current.PinnedListeners;
        Assert.Contains(pins, p => p.Port == manualPub && p.TargetPort == manualPort && p.Enabled);
        Assert.Contains(pins, p => p.Port == directPort && p.TargetPort == 9 && !p.Enabled && p.Name == "Mine");
    }

    [Fact]
    public async Task Strata_InstanceThatDoesNotStop_RollsBack_WithoutStartingASecondOne()
    {
        var port = TestEngines.FreePort();
        var file = _sys.WriteStrataPreset("qwen4", port);
        await _sys.StartFakeServerAsync(port, "strata", "qwen4-35b");
        _sys.ActiveStrataPorts["qwen4"] = port;
        var before = File.ReadAllBytes(file);
        var host = await StartHostAsync();

        _sys.IgnoreStop = true;
        var res = await host.Takeover.ApplyAsync(["strata"], release: false);
        Assert.False(res.Ok);
        Assert.Equal(0, _sys.StartStrataCalls);

        // The user is told how to make the same setup by hand: new port in the preset file and a pin from the old port.
        var hidden = port + _sys.HiddenPortOffset;
        var r = Assert.Single(res.Results);
        Assert.Contains("qwen4", r.Message(tr: true));
        Assert.Contains(r.Guide(tr: true), g => g.Contains(file) && g.Contains($"{port} yerine {hidden}"));
        Assert.Contains(r.Guide(tr: true), g => g.Contains($"solovix pin add {port} 127.0.0.1:{hidden}"));
        Assert.Contains(r.Guide(tr: false), g => g.Contains($"from {port} to {hidden}"));
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.DoesNotContain(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == port);
        Assert.False(File.Exists(Paths.TakeoverFile));
    }

    [Fact]
    public async Task Ollama_PinOnDefaultPort_IsManualEvenWhenOllamaIsOffAndEnvDiffers()
    {
        // The user's machine: OLLAMA_HOST=0.0.0.0:<default>, a pin default -> hidden, Ollama not running right now.
        _sys.OllamaInstalled = true;
        var pubPort = _sys.OllamaDefaultPort;
        var hidden = TestEngines.FreePort();
        _sys.MemoryEnv.Write("OLLAMA_HOST", $"0.0.0.0:{pubPort}");
        var host = await StartHostAsync();
        host.Runtime.Settings.Patch(s => s.PinnedListeners.Add(new PinnedListenerConfig { Name = "Ollama", Port = pubPort, TargetHost = "127.0.0.1", TargetPort = hidden, Enabled = true }));
        await host.RestartGatewayAsync("test");

        var st = (await host.Takeover.GetOverviewAsync()).Engines.Single(e => e.Id == "ollama");
        Assert.Equal(TakeoverStatusKind.ThroughSolovix, st.State);
        Assert.True(st.ManualSetup);

        var take = await host.Takeover.ApplyAsync(["ollama"], release: false);
        Assert.False(take.Results[0].Changed);
        Assert.Equal(0, _sys.StopOllamaCalls);
        Assert.Equal($"0.0.0.0:{pubPort}", _sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.Contains(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == pubPort && p.TargetPort == hidden);
    }

    [Fact]
    public async Task Ollama_DisabledUserPinOnDefaultPort_ComesBackAfterRelease()
    {
        await _sys.StartInitialOllamaAsync();
        var pubPort = _sys.OllamaDefaultPort;
        var host = await StartHostAsync();
        host.Runtime.Settings.Patch(s => s.PinnedListeners.Add(new PinnedListenerConfig { Name = "Old", Port = pubPort, TargetHost = "127.0.0.1", TargetPort = 7, Enabled = false }));

        Assert.True((await host.Takeover.ApplyAsync(["ollama"], release: false)).Ok);
        Assert.DoesNotContain(host.Runtime.Settings.Current.PinnedListeners, p => p.Name == "Old");
        Assert.True((await host.Takeover.ApplyAsync(["ollama"], release: true)).Ok);
        var back = Assert.Single(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == pubPort);
        Assert.Equal("Old", back.Name);
        Assert.Equal(7, back.TargetPort);
        Assert.False(back.Enabled);
    }

    [Fact]
    public async Task Ollama_ThatDoesNotStop_RollsBack_EnvAndPins()
    {
        _sys.MemoryEnv.Write("OLLAMA_HOST", "127.0.0.1:" + _sys.OllamaDefaultPort);
        await _sys.StartInitialOllamaAsync();
        var host = await StartHostAsync();
        _sys.IgnoreStop = true;

        var res = await host.Takeover.ApplyAsync(["ollama"], release: false);
        Assert.False(res.Ok);
        Assert.Equal(0, _sys.StartOllamaCalls);
        Assert.Equal("127.0.0.1:" + _sys.OllamaDefaultPort, _sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.DoesNotContain(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == _sys.OllamaDefaultPort);
    }

    [Fact]
    public void IsolatedSystem_NeverGetsTheRealStrataFolder()
    {
        Assert.Null(new IsolatedTakeoverSystem(_dir, StrataPresetLocator.DefaultStrataRoot).StrataRoot);
        Assert.Equal(_sys.StrataRoot, new IsolatedTakeoverSystem(_dir, _sys.StrataRoot).StrataRoot);
    }

    // Manual engines (llama.cpp, vLLM)

    [Fact]
    public async Task ManualEngine_AllScenarios_Takeover_Release_ExactFileRestore_BusyPort_Rollback_ManualSetup_PortInUse()
    {
        var services = new MovableManualServiceManager(_sys);
        var pubPort = TestEngines.FreePort();
        var host = await StartHostAsync(services, healthTimeout: TimeSpan.FromMilliseconds(800));

        var cfg = new ManualEngineConfig
        {
            Id = "my-llama",
            Name = "Llama Server",
            EngineType = "llamacpp",
            Host = "127.0.0.1",
            Port = pubPort,
            Enabled = true,
            AutoStartEnabled = true,
            StartMode = EngineStartMode.Process,
            StartCommand = "llama-server.exe",
            StartArguments = $"-m model.gguf --port {pubPort} --ctx-size 8192",
            ManualModels = ["llama-3-8b"]
        };
        host.Runtime.Settings.Patch(s => s.ManualEngines.Add(cfg));
        await services.StartManualEngineNowAsync(cfg);
        var engineFile = Paths.EngineFile("my-llama");
        var beforeBytes = File.ReadAllBytes(engineFile);

        // 1) PortInUse when another program holds pubPort (while not managed)
        await services.StopManagedEngineNowAsync(cfg);
        _sys.ForeignOwners[pubPort] = new PortOwner(pubPort, 5555, "nginx", null);
        var inUse = await host.Takeover.ApplyAsync(["my-llama"], release: false);
        Assert.False(inUse.Ok);
        Assert.Equal("port_in_use", inUse.Results[0].ErrorCode);
        Assert.Equal(beforeBytes, File.ReadAllBytes(engineFile));
        _sys.ForeignOwners.Remove(pubPort);

        // 2) Busy hidden port + Rollback on failure
        await services.StartManualEngineNowAsync(cfg);
        var busyHidden = pubPort + _sys.HiddenPortOffset;
        _sys.OccupyPort(busyHidden);
        services.FailNextStart = true;
        var rolledBack = await host.Takeover.ApplyAsync(["my-llama"], release: false);
        Assert.False(rolledBack.Ok);
        Assert.Equal(beforeBytes, File.ReadAllBytes(engineFile));
        Assert.True(services.IsManagedRunning("127.0.0.1", pubPort));

        // 3) Takeover succeeds on next free hidden port -> Release restores exact engine JSON bytes
        var ok = await host.Takeover.ApplyAsync(["llamacpp"], release: false);
        Assert.True(ok.Ok);
        var updated = host.Runtime.Settings.Current.ManualEngines.Single(m => m.Id == "my-llama");
        Assert.True(updated.Port > busyHidden);
        Assert.Contains($"--port {updated.Port}", updated.StartArguments);
        Assert.True(services.IsManagedRunning("127.0.0.1", updated.Port));
        Assert.Contains(host.Runtime.Gateway.PinnedStatuses, p => p.Port == pubPort && p.Listening);

        var rel = await host.Takeover.ApplyAsync(["my-llama"], release: true);
        Assert.True(rel.Ok);
        Assert.Equal(beforeBytes, File.ReadAllBytes(engineFile));
        Assert.True(services.IsManagedRunning("127.0.0.1", pubPort));

        // 4) Manual setup recognition & preservation
        var extPinPort = TestEngines.FreePort();
        host.Runtime.Settings.Patch(s => s.PinnedListeners.Add(new PinnedListenerConfig
        {
            Name = "Manual Llama",
            Port = extPinPort,
            TargetHost = "127.0.0.1",
            TargetPort = pubPort,
            Enabled = true
        }));
        var manualSt = (await host.Takeover.GetOverviewAsync()).Engines.Single(e => e.Id == "my-llama");
        Assert.Equal(TakeoverStatusKind.ThroughSolovix, manualSt.State);
        Assert.True(manualSt.ManualSetup);
        Assert.False((await host.Takeover.ApplyAsync(["my-llama"], release: true)).Results[0].Changed);
        Assert.Contains(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == extPinPort);
    }

    // LM Studio

    [Fact]
    public async Task LmStudio_WithoutCliShowsGuide_WithCliSupportsTakeoverReleaseRollbackBusyPortManualAndPortInUse()
    {
        var pubPort = _sys.LmStudioDefaultPort;
        var host = await StartHostAsync(healthTimeout: TimeSpan.FromMilliseconds(800));

        // 1) Installed without lms CLI -> Incompatible + guide steps
        _sys.LmStudioInstalled = true;
        _sys.LmStudioCliInstalled = false;
        var noCli = (await host.Takeover.GetOverviewAsync()).Engines.Single(e => e.Id == "lmstudio");
        Assert.Equal(TakeoverStatusKind.Incompatible, noCli.State);
        Assert.NotEmpty(noCli.Guide(tr: true));
        Assert.NotEmpty(noCli.Guide(tr: false));

        // 2) PortInUse
        _sys.LmStudioCliInstalled = true;
        _sys.ForeignOwners[pubPort] = new PortOwner(pubPort, 8888, "other", null);
        var inUse = await host.Takeover.ApplyAsync(["lmstudio"], release: false);
        Assert.False(inUse.Ok);
        Assert.Equal("port_in_use", inUse.Results[0].ErrorCode);
        _sys.ForeignOwners.Remove(pubPort);

        // 3) Busy hidden port + Rollback
        await _sys.StartInitialLmStudioAsync(pubPort, withCli: true);
        var busyHidden = pubPort + _sys.HiddenPortOffset;
        _sys.OccupyPort(busyHidden);
        _sys.FailNextEngineStart = true;
        var failed = await host.Takeover.ApplyAsync(["lmstudio"], release: false);
        Assert.False(failed.Ok);
        Assert.Equal(pubPort, _sys.ActiveLmStudioPort);

        // 4) Takeover & Release
        var ok = await host.Takeover.ApplyAsync(["lms"], release: false);
        Assert.True(ok.Ok);
        Assert.True(_sys.ActiveLmStudioPort > busyHidden);
        Assert.Contains(host.Runtime.Gateway.PinnedStatuses, p => p.Port == pubPort && p.Listening);

        var rel = await host.Takeover.ApplyAsync(["lmstudio"], release: true);
        Assert.True(rel.Ok);
        Assert.Equal(pubPort, _sys.ActiveLmStudioPort);
        Assert.DoesNotContain(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == pubPort);

        // 5) Manual setup recognition
        var manualHidden = TestEngines.FreePort();
        await _sys.StartInitialLmStudioAsync(manualHidden, withCli: true);
        host.Runtime.Settings.Patch(s => s.PinnedListeners.Add(new PinnedListenerConfig
        {
            Name = "Manual LMS",
            Port = pubPort,
            TargetHost = "127.0.0.1",
            TargetPort = manualHidden,
            Enabled = true
        }));
        var manualSt = (await host.Takeover.GetOverviewAsync()).Engines.Single(e => e.Id == "lmstudio");
        Assert.Equal(TakeoverStatusKind.ThroughSolovix, manualSt.State);
        Assert.True(manualSt.ManualSetup);
        Assert.False((await host.Takeover.ApplyAsync(["lmstudio"], release: true)).Results[0].Changed);
        Assert.Contains(host.Runtime.Settings.Current.PinnedListeners, p => p.Port == pubPort);
    }

    // Daemon start/stop and crash recovery

    [Fact]
    public async Task Lifecycle_DaemonStopReleasesAndNextStartReacquires_WindowsShutdownRestoresSettingsOnly()
    {
        await _sys.StartInitialOllamaAsync();
        var strataPort = TestEngines.FreePort();
        var strataFile = _sys.WriteStrataPreset("qwen4", strataPort);
        var strataBefore = File.ReadAllBytes(strataFile);

        var host1 = await StartHostAsync();
        Assert.True((await host1.Takeover.ApplyAsync(["ollama", "strata"], release: false)).Ok);
        Assert.NotNull(_sys.MemoryEnv.Read("OLLAMA_HOST"));

        // Normal daemon stop -> releases back to original ports, keeps Enabled = true
        await host1.StopAsync();
        _hosts.Remove(host1);
        Assert.Null(_sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.Equal(_sys.OllamaDefaultPort, _sys.ActiveOllamaPort);
        Assert.Equal(strataBefore, File.ReadAllBytes(strataFile));
        Assert.DoesNotContain(new SettingsStore(Paths).Current.PinnedListeners, p => p.Port == _sys.OllamaDefaultPort || p.Port == strataPort);

        // Next daemon start -> automatically re-acquires enabled engines!
        // Block Ollama's port to also verify one engine's PortInUse does NOT block daemon startup or Strata's takeover!
        await _sys.StopOllamaAsync(CancellationToken.None);
        _sys.ForeignOwners[_sys.OllamaDefaultPort] = new PortOwner(_sys.OllamaDefaultPort, 9999, "proxy", null);

        var host2 = await StartHostAsync();
        var overview2 = await host2.Takeover.GetOverviewAsync();
        Assert.Equal(TakeoverStatusKind.PortInUse, overview2.Engines.Single(e => e.Id == "ollama").State);
        Assert.Equal(TakeoverStatusKind.ThroughSolovix, overview2.Engines.Single(e => e.Id == "strata").State);

        // Free Ollama port, retry Ollama, then simulate Windows shutdown (settingsOnly: engines NOT restarted)
        _sys.ForeignOwners.Remove(_sys.OllamaDefaultPort);
        await _sys.StartInitialOllamaAsync();
        Assert.True((await host2.Takeover.ApplyAsync(["ollama"], release: false)).Ok);

        var startsBeforeShutdown = _sys.StartOllamaCalls;
        host2.NotifyWindowsSessionEnding();
        await host2.StopAsync();
        _hosts.Remove(host2);

        Assert.Null(_sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.Equal(strataBefore, File.ReadAllBytes(strataFile));
        Assert.Equal(startsBeforeShutdown, _sys.StartOllamaCalls); // not restarted during Windows shutdown!
    }

    [Fact]
    public async Task Lifecycle_CrashRecovery_FlagsBannerWithoutLosingOriginals_AndOfflineReleaseRestoresAll()
    {
        _sys.MemoryEnv.Write("OLLAMA_HOST", "127.0.0.1:19999");
        await _sys.StartInitialOllamaAsync(19999);
        var host1 = await StartHostAsync();
        Assert.True((await host1.Takeover.ApplyAsync(["ollama"], release: false)).Ok);

        // Simulate a crashed daemon: copy takeover.json + pins.json + mutated env as they stand mid-run,
        // and change ActiveDaemonPid in takeover.json to a dead PID before starting a fresh daemon.
        var crashedTakeoverJson = File.ReadAllText(Paths.TakeoverFile);
        var crashedPinsJson = File.ReadAllText(Paths.PinsFile);
        var mutatedEnv = _sys.MemoryEnv.Read("OLLAMA_HOST");
        var hiddenPort = _sys.ActiveOllamaPort!.Value;

        await host1.StopAsync();
        _hosts.Remove(host1);

        // Re-create the exact post-crash disk & env state
        File.WriteAllText(Paths.TakeoverFile, crashedTakeoverJson.Replace($"\"active_daemon_pid\": {Environment.ProcessId}", "\"active_daemon_pid\": 999999"));
        File.WriteAllText(Paths.PinsFile, crashedPinsJson);
        _sys.MemoryEnv.Write("OLLAMA_HOST", mutatedEnv);
        await _sys.StartInitialOllamaAsync(hiddenPort);

        // Scenario A: Reopening Solovix continues the takeover, shows HasUnfinishedRecovery, and keeps original PreviousEnv ("127.0.0.1:19999")!
        var host2 = await StartHostAsync();
        var ov = await host2.Takeover.GetOverviewAsync();
        Assert.True(ov.HasUnfinishedRecovery);
        Assert.Equal(TakeoverStatusKind.ThroughSolovix, ov.Engines.Single(e => e.Id == "ollama").State);
        Assert.Equal("127.0.0.1:19999", new TakeoverStateStore(Paths.TakeoverFile).Load().Entries["ollama"].PreviousEnv);

        // Re-stage crash and test Scenario B: offline `release --all` without starting daemon
        await host2.StopAsync();
        _hosts.Remove(host2);
        File.WriteAllText(Paths.TakeoverFile, crashedTakeoverJson.Replace($"\"active_daemon_pid\": {Environment.ProcessId}", "\"active_daemon_pid\": 999999"));
        File.WriteAllText(Paths.PinsFile, crashedPinsJson);
        _sys.MemoryEnv.Write("OLLAMA_HOST", mutatedEnv);

        var offline = TakeoverCoordinator.CreateOffline(Paths, _sys, _sys.StrataRoot, _sys.CreateIsolatedDiscovery());
        var targets = await offline.ResolveTargetsAsync(null, all: true, forRelease: true);
        var rel = await offline.ApplyAsync(targets.TargetIds, release: true);
        Assert.True(rel.Ok);
        Assert.Equal("127.0.0.1:19999", _sys.MemoryEnv.Read("OLLAMA_HOST"));
        Assert.False(File.Exists(Paths.TakeoverFile));
    }

    // Queueing end to end (fake Ollama and Strata)

    [Fact]
    public async Task EndToEnd_FakeOllamaAndFakeStrata_OldPortsListenAndQueueRequestsThroughSolovix()
    {
        var ollamaOldPort = _sys.OllamaDefaultPort;
        var strataOldPort = TestEngines.FreePort();

        await _sys.StartInitialOllamaAsync(ollamaOldPort);
        await _sys.StartInitialStrataAsync("qwen4", strataOldPort, "qwen4-35b");

        var host = await StartHostAsync();
        var take = await host.Takeover.ApplyAsync(["ollama", "strata"], release: false);
        Assert.True(take.Ok);

        // Both engines moved to hidden ports, and Solovix is now listening on ollamaOldPort and strataOldPort!
        Assert.NotEqual(ollamaOldPort, _sys.ActiveOllamaPort);
        Assert.NotEqual(strataOldPort, _sys.ActiveStrataPorts["qwen4"]);

        var firstEnteredOllama = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstOllama = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionOrder = new List<string>();

        _sys.OnInferenceAsync = async (engine, _) =>
        {
            lock (executionOrder) executionOrder.Add(engine + ":start");
            if (engine == "ollama")
            {
                firstEnteredOllama.TrySetResult();
                await releaseFirstOllama.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            lock (executionOrder) executionOrder.Add(engine + ":end");
        };

        using var http = new HttpClient();

        // Send Request 1 directly to Ollama's OLD port (11434 equivalent)
        var req1Task = http.PostAsJsonAsync($"http://127.0.0.1:{ollamaOldPort}/v1/chat/completions", new
        {
            model = "gemma4:12b",
            messages = new[] { new { role = "user", content = "hi ollama" } }
        });

        await firstEnteredOllama.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // While Request 1 holds the GPU in Ollama, send Request 2 directly to Strata's OLD port (8082 equivalent)
        var req2Task = http.PostAsJsonAsync($"http://127.0.0.1:{strataOldPort}/v1/chat/completions", new
        {
            model = "qwen4-35b",
            messages = new[] { new { role = "user", content = "hi strata" } }
        });

        // Verify Request 2 is waiting inside Solovix's RequestCoordinator queue!
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && host.Runtime.Coordinator.GetSnapshot().Queue.Count == 0)
        {
            await Task.Delay(50);
        }
        Assert.Single(host.Runtime.Coordinator.GetSnapshot().Queue);
        Assert.Equal("strata", host.Runtime.Coordinator.GetSnapshot().Queue[0].Engine);

        // Let Request 1 finish -> Request 2 then executes through Strata
        releaseFirstOllama.TrySetResult();
        using var resp1 = await req1Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var resp2 = await req2Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(resp1.IsSuccessStatusCode);
        Assert.True(resp2.IsSuccessStatusCode);

        // Strictly serialized by Solovix queue (no concurrent VRAM collision)!
        Assert.Equal(["ollama:start", "ollama:end", "strata:start", "strata:end"], executionOrder);
    }
}
