using System.Diagnostics;
using System.Net.Http.Json;
using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

/// <summary>The control API over a real named pipe, with a daemon whose engines are mocks.</summary>
public sealed class ControlApiTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "solovix_ctl_" + Guid.NewGuid().ToString("N"));
    private readonly string _pipe = "solovix-test-" + Guid.NewGuid().ToString("N");
    private readonly TestEngines _engines = new();
    private readonly TestEngines.CountingServiceManager _services = new();
    private TestEngines.MockOllama _ollama = null!;
    private DaemonHost _host = null!;
    private ControlClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _ollama = await _engines.StartOllamaAsync();
        var paths = new ConfigPaths(_dir, Path.Combine(_dir, "run"));
        var seed = new SettingsStore(paths);
        seed.Patch(s =>
        {
            s.Port = 1; // replaced by GatewayPortOverride
            s.UnloadSettleSec = 0;
            s.SafeParkingEnabled = false;
        });
        seed.Dispose();

        _host = DaemonHost.TryAcquire(new DaemonHostOptions
        {
            Paths = paths,
            PipeName = _pipe,
            MutexName = ControlPipe.MutexNameFor(_pipe),
            Memory = new TestEngines.PlentyMemory(),
            ServiceManager = _services,
            Discovery = new TestEngines.FixedDiscovery(_ollama.Port),
            GatewayPortOverride = 0
        })!;
        await _host.StartAsync();
        _client = new ControlClient(_pipe);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.DisposeAsync();
        await _engines.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task Status_OverPipe_ReportsGatewayAndBackends()
    {
        var st = await _client.GetStatusAsync();
        Assert.True(st.Gateway.Running);
        Assert.True(st.Gateway.Port > 0);
        Assert.Equal(Environment.ProcessId, st.Daemon.Pid);
        Assert.Contains(st.Backends, b => b.Port == _ollama.Port && b.Online && b.Engine == "ollama");
        Assert.Equal("loaded_model_priority", st.QueuePolicy);
        Assert.Empty(st.ConfigErrors);
    }

    [Fact]
    public async Task Health_StillServedOnGateway_ButNoControlRoutes()
    {
        var st = await _client.GetStatusAsync();
        using var http = new HttpClient();
        var health = await http.GetAsync($"http://127.0.0.1:{st.Gateway.Port}/health");
        Assert.True(health.IsSuccessStatusCode);
        var ctl = await http.PostAsync($"http://127.0.0.1:{st.Gateway.Port}/v1/shutdown", null);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, ctl.StatusCode);
        Assert.True(_host.IsRunning);
    }

    [Fact]
    public async Task Models_List_IncludesMockOllamaModels()
    {
        var models = await _client.GetModelsAsync();
        Assert.Contains(models, m => m.Id == "gpt-oss:20b (ollama)" && m.RawId == "gpt-oss:20b");
    }

    [Fact]
    public async Task Load_ThenUnload_CallsEngine()
    {
        var load = await _client.LoadAsync("gemma4:12b (ollama)");
        Assert.True(load.Ok);
        lock (_ollama.Gate) Assert.Contains("gemma4:12b", _ollama.Loaded);

        var loaded = await _client.GetLoadedAsync();
        Assert.Contains(loaded, m => m.Model == "gemma4:12b");

        var unload = await _client.UnloadAsync("gemma4:12b (ollama)");
        Assert.True(unload.Ok);
        lock (_ollama.Gate)
        {
            Assert.Contains("gemma4:12b", _ollama.UnloadCalls);
            Assert.DoesNotContain("gemma4:12b", _ollama.Loaded);
        }
    }

    [Fact]
    public async Task Park_StaysListedAsRam_ThenLoadPutsItBackInVram()
    {
        Assert.True((await _client.LoadAsync("gemma4:12b (ollama)")).Ok);
        Assert.True((await _client.ParkAsync("gemma4:12b (ollama)")).Ok);
        lock (_ollama.Gate) Assert.Contains("gemma4:12b", _ollama.OnCpu);

        // A parked model (size_vram 0) is still listed, as RAM, in both the loaded list and the status.
        Assert.Equal("ram_parked", Assert.Single(await _client.GetLoadedAsync()).Residency);
        Assert.Equal("ram_parked", Assert.Single((await _client.GetStatusAsync()).Loaded).Residency);

        // Ollama would keep serving the CPU copy; load drops it first so the model goes back to the GPU.
        Assert.True((await _client.LoadAsync("gemma4:12b (ollama)")).Ok);
        lock (_ollama.Gate)
        {
            Assert.DoesNotContain("gemma4:12b", _ollama.OnCpu);
            Assert.Equal(2, _ollama.GpuLoads.Count(m => m == "gemma4:12b"));
        }
        Assert.Equal("vram", Assert.Single(await _client.GetLoadedAsync()).Residency);
    }

    [Fact]
    public async Task LoadingParkedModel_AppliesEvictionPolicyToTheModelInVram()
    {
        lock (_ollama.Gate)
        {
            _ollama.Use("gemma4:12b", 0);    // parked in RAM
            _ollama.Use("gpt-oss:20b", null); // in VRAM
        }
        Assert.True((await _client.LoadAsync("gemma4:12b (ollama)")).Ok);
        lock (_ollama.Gate)
        {
            Assert.Contains("gpt-oss:20b", _ollama.UnloadCalls); // default policy: full unload
            Assert.DoesNotContain("gpt-oss:20b", _ollama.Loaded);
            Assert.Contains("gemma4:12b", _ollama.Loaded);
            Assert.DoesNotContain("gemma4:12b", _ollama.OnCpu);
        }
    }

    [Fact]
    public async Task Unload_ParkedModel_RemovesItFromRam()
    {
        lock (_ollama.Gate) _ollama.Use("gemma4:12b", 0);
        Assert.True((await _client.UnloadAsync("gemma4:12b (ollama)")).Ok);
        lock (_ollama.Gate) Assert.Empty(_ollama.Loaded);
        Assert.Empty(await _client.GetLoadedAsync());
    }

    [Fact]
    public async Task UnloadAll_UnloadsEverything()
    {
        lock (_ollama.Gate) _ollama.Loaded.AddRange(["gpt-oss:20b", "gemma4:12b"]);
        var r = await _client.UnloadAllAsync();
        Assert.True(r.Ok);
        lock (_ollama.Gate) Assert.Empty(_ollama.Loaded);
    }

    [Fact]
    public async Task Unload_UnknownModel_IsNotFound()
    {
        var ex = await Assert.ThrowsAsync<ControlException>(() => _client.UnloadAsync("nope:1b"));
        Assert.Equal(404, ex.Status);
        Assert.Equal("not_found", ex.Code);
    }

    [Fact]
    public async Task ConfigOps_Set_PersistsAndApplies()
    {
        var result = await _client.ApplyOpsAsync([ConfigOp.Set("queue.policy", "smallest")]);
        Assert.True(result.Changed);
        Assert.Equal(QueuePolicy.SmallestModelFirst, result.Settings.Config.Queue.Policy);
        Assert.Equal(QueuePolicy.SmallestModelFirst, _host.Runtime.Settings.Current.QueuePolicy);
        Assert.Contains("smallest_model_first", File.ReadAllText(Path.Combine(_dir, "config.json")));

        var view = await _client.GetConfigAsync();
        Assert.Equal(QueuePolicy.SmallestModelFirst, view.Config.Queue.Policy);
        Assert.Equal(_dir, view.Directory);
    }

    [Fact]
    public async Task ConfigOps_BadKey_ReturnsNotFoundCode()
    {
        var ex = await Assert.ThrowsAsync<ControlException>(() => _client.ApplyOpsAsync([ConfigOp.Set("queue.polcy", "fifo")]));
        Assert.Equal("not_found", ex.Code);
        var ex2 = await Assert.ThrowsAsync<ControlException>(() => _client.ApplyOpsAsync([ConfigOp.Set("queue.policy", "zzz")]));
        Assert.Equal("invalid_value", ex2.Code);
    }

    [Fact]
    public async Task Gaming_On_BlocksInference()
    {
        await _client.SetGamingAsync(true);
        var st = await _client.GetStatusAsync();
        Assert.True(st.GamingMode);

        using var http = new HttpClient();
        var resp = await http.PostAsJsonAsync($"http://127.0.0.1:{st.Gateway.Port}/v1/chat/completions",
            new { model = "gpt-oss:20b (ollama)", messages = new[] { new { role = "user", content = "hi" } } });
        Assert.Equal(503, (int)resp.StatusCode);

        await _client.SetGamingAsync(false);
        Assert.False((await _client.GetStatusAsync()).GamingMode);
    }

    [Fact]
    public async Task Engines_And_Scan()
    {
        await _client.ApplyOpsAsync([new ConfigOp(ConfigOp.Ops.EngineUpsert, Id: "box", Engine: new EngineDocument { Name = "Box", Type = "llamacpp", Port = TestEngines.FreePort() })]);
        var scan = await _client.ScanAsync();
        Assert.Contains(scan, b => b.Port == _ollama.Port);

        var engines = await _client.GetEnginesAsync();
        var box = Assert.Single(engines, e => e.Id == "box");
        Assert.True(box.Manual);
        Assert.False(box.Online);
        Assert.Contains(engines, e => e.Id == $"ollama:{_ollama.Port}" && e.Online);

        var test = await _client.EngineActionAsync($"ollama:{_ollama.Port}", "test");
        Assert.True(test.Ok);
        await _client.EngineActionAsync("box", "start");
        Assert.Equal(1, _services.StartNowCalls);

        var ex = await Assert.ThrowsAsync<ControlException>(() => _client.EngineActionAsync("nope", "start"));
        Assert.Equal(404, ex.Status);
    }

    [Fact]
    public async Task Logs_ReturnLifecycleEntries()
    {
        var entries = await _client.GetLifecycleLogsAsync(new LogQuery(Tail: 50));
        Assert.Contains(entries, e => e.EventType == "gateway_started");
        var since = await _client.GetLifecycleLogsAsync(new LogQuery(Since: DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.Empty(since);
    }

    [Fact]
    public async Task Gateway_StopThenStart_StaysStoppedOnConfigChange()
    {
        var stop = await _client.StopGatewayAsync();
        Assert.True(stop.Ok);
        Assert.False((await _client.GetStatusAsync()).Gateway.Running);

        // A listener change while stopped by the user must not bring it back.
        await _client.ApplyOpsAsync([ConfigOp.PinAdd(TestEngines.FreePort(), "127.0.0.1:1", null)]);
        await Task.Delay(700);
        Assert.False((await _client.GetStatusAsync()).Gateway.Running);

        var start = await _client.StartGatewayAsync();
        Assert.True(start.Ok);
        Assert.True((await _client.GetStatusAsync()).Gateway.Running);
    }

    [Fact]
    public async Task Probe_FingerprintsAnyPort_AndBackendsCarryTheirKey()
    {
        var found = await _client.ProbeAsync("127.0.0.1", _ollama.Port);
        Assert.NotNull(found);
        Assert.Equal("ollama", found!.Engine);
        Assert.NotEmpty(found.Models);

        Assert.Null(await _client.ProbeAsync("127.0.0.1", TestEngines.FreePort()));

        var st = await _client.GetStatusAsync();
        var b = Assert.Single(st.Backends, x => x.Port == _ollama.Port);
        Assert.False(string.IsNullOrEmpty(b.Key));
        Assert.True((await _client.EngineActionAsync(b.Key!, "test")).Ok);
    }

    [Fact]
    public void Csv_Exports_AreStatic()
    {
        var csv = Solovix.Core.Logging.LogStore.ToLifecycleCsv([new LifecycleLogEntry(DateTimeOffset.UtcNow, "system", "x", null, null, null, null, null, "d,1")]);
        Assert.Contains("\"d,1\"", csv);
    }

    [Fact]
    public async Task Pipe_IsCurrentUserOnly()
    {
        Assert.True(_host.Control.CurrentUserOnly);

        // The user's SID, not the token owner (an S4U boot-task token's owner is not the user).
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var sec = ControlServer.UserOnlyPipeSecurity();
        Assert.Equal(user, sec.GetOwner(typeof(System.Security.Principal.SecurityIdentifier)));
        var rule = Assert.Single(sec.GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.IO.Pipes.PipeAccessRule>());
        Assert.Equal(user, rule.IdentityReference);
        Assert.True(await _client.PingAsync());
    }

    [Fact]
    public async Task Client_NoServer_ThrowsDaemonNotRunning_Quickly()
    {
        using var client = new ControlClient("solovix-test-missing-" + Guid.NewGuid().ToString("N"));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<DaemonNotRunningException>(() => client.GetStatusAsync());
        Assert.False(await client.PingAsync());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), sw.Elapsed.ToString());
    }
}
