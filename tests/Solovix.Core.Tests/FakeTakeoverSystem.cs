using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Solovix.Core.Engines;
using Solovix.Core.Models;
using Solovix.Core.Takeover;

namespace Solovix.Core.Tests;

/// <summary>
/// Isolated in-process takeover test harness: temporary Home / LocalAppData / StrataRoot, in-memory HKCU\Environment,
/// real Kestrel loopback servers for fake Ollama, Strata, LM Studio and llama.cpp on ephemeral ports.
/// Never reads or writes real user environment variables, registry keys, Strata folders or running processes.
/// </summary>
public sealed class FakeTakeoverSystem : ITakeoverSystem, IAsyncDisposable
{
    private readonly Dictionary<int, WebApplication> _serversByPort = [];
    private readonly List<TcpListener> _blockers = [];
    private readonly HashSet<int> _occupiedPorts = [];

    public FakeTakeoverSystem(string rootDir)
    {
        RootDir = rootDir;
        HomeDirectory = Path.Combine(rootDir, "home");
        LocalAppDataDirectory = Path.Combine(HomeDirectory, "AppData", "Local");
        AppDataDirectory = Path.Combine(HomeDirectory, "AppData", "Roaming");
        StrataRoot = Path.Combine(LocalAppDataDirectory, "Strata");
        Directory.CreateDirectory(HomeDirectory);
        Directory.CreateDirectory(LocalAppDataDirectory);
        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(Path.Combine(StrataRoot, "launch"));

        // Pick non-colliding ephemeral public ports and a small offset so tests never touch 11434/8082/18082/1234.
        OllamaDefaultPort = TestEngines.FreePort();
        LmStudioDefaultPort = TestEngines.FreePort();
    }

    public string RootDir { get; }
    public int OllamaDefaultPort { get; set; }
    public int LmStudioDefaultPort { get; set; }
    public int HiddenPortOffset { get; set; } = 100;

    public string HomeDirectory { get; }
    public string LocalAppDataDirectory { get; }
    public string AppDataDirectory { get; }
    public string? StrataRoot { get; set; }

    /// <summary>Stands in for HKCU\Environment; tests may also write it directly to play the user.</summary>
    public sealed class MemoryEnvironment
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        public int BroadcastCount { get; internal set; }
        public string? Read(string name) => _values.GetValueOrDefault(name);
        public void Write(string name, string? value)
        {
            if (value is null) _values.Remove(name);
            else _values[name] = value;
        }
    }

    public MemoryEnvironment MemoryEnv { get; } = new();
    public string? ReadUserEnvironment(string name) => MemoryEnv.Read(name);
    public void WriteUserEnvironment(string name, string? value)
    {
        MemoryEnv.Write(name, value);
        MemoryEnv.BroadcastCount++;
    }

    /// <summary>Probes only ports started inside this fake harness, never the real machine's TCP table.</summary>
    public IPortDiscovery CreateIsolatedDiscovery() => new ScopedDiscovery(this);

    private sealed class ScopedDiscovery(FakeTakeoverSystem owner) : IPortDiscovery
    {
        private readonly PortDiscovery _inner = new();

        public Task<List<BackendInfo>> DiscoverAsync(
            string host = "127.0.0.1",
            IEnumerable<int>? explicitPorts = null,
            IEnumerable<int>? ignorePorts = null,
            TimeSpan? probeTimeout = null,
            CancellationToken ct = default)
        {
            var ports = owner._serversByPort.Keys.Concat(explicitPorts ?? []).Distinct().ToArray();
            return _inner.DiscoverAsync(host, ports, ignorePorts, probeTimeout ?? TimeSpan.FromMilliseconds(500), ct);
        }

        public Task<BackendInfo?> FingerprintPortAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
            => _inner.FingerprintPortAsync(host, port, timeout, ct);
    }

    // Configurable state & failure injection
    public bool OllamaInstalled { get; set; }
    public bool OllamaTrayRunning { get; set; }
    public bool OllamaWindowsService { get; set; }
    public bool LmStudioInstalled { get; set; }
    public bool LmStudioCliInstalled { get; set; }
    public bool FailNextEngineStart { get; set; }
    /// <summary>The engine ignores the stop request and keeps its port (e.g. a CLI that failed).</summary>
    public bool IgnoreStop { get; set; }
    public bool StartUnhealthyServer { get; set; }
    public TimeSpan StartDelay { get; set; } = TimeSpan.Zero;

    public int StopOllamaCalls { get; private set; }
    public int StartOllamaCalls { get; private set; }
    public int StopStrataCalls { get; private set; }
    public int StartStrataCalls { get; private set; }
    public int StopLmStudioCalls { get; private set; }
    public int StartLmStudioCalls { get; private set; }
    public int ForeignProcessTouchedCount { get; private set; }

    public int? ActiveOllamaPort { get; private set; }
    public string? LastOllamaStartEnv { get; private set; }
    public bool LastOllamaUsedTray { get; private set; }
    public Dictionary<string, int> ActiveStrataPorts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int? ActiveLmStudioPort { get; private set; }

    /// <summary>Optional hook on /v1/chat/completions to block/inspect requests in E2E queue tests.</summary>
    public Func<string, string, Task>? OnInferenceAsync { get; set; }

    /// <summary>Simulated foreign processes holding ports (e.g. external proxy on default port).</summary>
    public Dictionary<int, PortOwner> ForeignOwners { get; } = [];
    public Dictionary<int, (string? Task, string? Service)> AutostartOrigins { get; } = [];
    public HashSet<int> UncontrollablePids { get; } = [];
    public HashSet<int> DockerPids { get; } = [];

    public PortOwner? FindPortOwner(int port)
    {
        if (ForeignOwners.TryGetValue(port, out var foreign)) return foreign;
        if (ActiveOllamaPort == port) return new PortOwner(port, 90001, OllamaTrayRunning ? "ollama app" : "ollama", OllamaExePath);
        foreach (var kv in ActiveStrataPorts)
        {
            if (kv.Value == port)
                return new PortOwner(port, 90002, "python", Path.Combine(StrataRoot ?? RootDir, "components", "python.exe"));
        }
        if (ActiveLmStudioPort == port) return new PortOwner(port, 90003, "lms", LmsCliPath);
        return PortOwnerLookup.FindListener(port);
    }

    public bool IsPortFree(int port)
    {
        if (_occupiedPorts.Contains(port)) return false;
        if (ForeignOwners.ContainsKey(port)) return false;
        if (_serversByPort.ContainsKey(port)) return false;
        return WindowsTakeoverSystem.CanBindLoopback(port);
    }

    public void OccupyPort(int port)
    {
        _occupiedPorts.Add(port);
        try
        {
            var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            _blockers.Add(l);
        }
        catch (SocketException)
        {
            // Already occupied by another OS socket: still busy for ChooseHiddenPort.
        }
    }

    public bool CanControlProcess(int pid) => !UncontrollablePids.Contains(pid);
    public bool IsDockerProcess(PortOwner owner) => DockerPids.Contains(owner.ProcessId);

    public (string? TaskName, string? ServiceName) FindAutostartOrigin(PortOwner owner)
        => AutostartOrigins.TryGetValue(owner.ProcessId, out var o) ? o : (null, null);

    // Ollama -----------------------------------------------------------------------------------------

    private string OllamaExePath => Path.Combine(LocalAppDataDirectory, "Programs", "Ollama", "ollama.exe");
    private string OllamaTrayPath => Path.Combine(LocalAppDataDirectory, "Programs", "Ollama", "ollama app.exe");

    public bool IsOllamaWindowsService() => OllamaWindowsService;
    public string? FindOllamaExecutable() => OllamaInstalled ? OllamaExePath : null;
    public string? FindOllamaTrayExecutable() => OllamaInstalled && OllamaTrayRunning ? OllamaTrayPath : null;
    public bool IsOllamaOwner(PortOwner owner) => owner.ProcessName is "ollama" or "ollama app";
    public bool IsOllamaTrayRunning() => OllamaTrayRunning && ActiveOllamaPort is not null;
    public bool IsOllamaProcessRunning() => ActiveOllamaPort is not null;

    public async Task StartInitialOllamaAsync(int? port = null)
    {
        OllamaInstalled = true;
        var p = port ?? OllamaDefaultPort;
        await StartFakeServerAsync(p, "ollama");
        ActiveOllamaPort = p;
    }

    public async Task StopOllamaAsync(CancellationToken ct)
    {
        StopOllamaCalls++;
        if (StartDelay > TimeSpan.Zero) await Task.Delay(StartDelay, ct);
        if (IgnoreStop) return;
        if (ActiveOllamaPort is { } p)
        {
            await StopServerOnPortAsync(p);
            ActiveOllamaPort = null;
        }
    }

    public async Task<bool> StartOllamaAsync(int port, string? ollamaHostEnv, bool useTrayApp, CancellationToken ct)
    {
        StartOllamaCalls++;
        LastOllamaStartEnv = ollamaHostEnv;
        LastOllamaUsedTray = useTrayApp;
        if (StartDelay > TimeSpan.Zero) await Task.Delay(StartDelay, ct);
        if (FailNextEngineStart)
        {
            FailNextEngineStart = false;
            return false;
        }
        await StartFakeServerAsync(port, StartUnhealthyServer ? "broken" : "ollama");
        ActiveOllamaPort = port;
        return true;
    }

    // Strata -----------------------------------------------------------------------------------------

    public string WriteStrataPreset(string preset, int port, string model = "qwen4-35b", string? rawJson = null)
    {
        var dir = Path.Combine(StrataRoot!, "launch");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, preset + ".json");
        var content = rawJson ?? $"{{\r\n  \"model_name\": \"{model}\",\r\n  \"port\": {port},\r\n  \"host\": \"127.0.0.1\",\r\n  \"args\": [\r\n    \"--kv\",\r\n    \"int8\"\r\n  ]\r\n}}\r\n";
        File.WriteAllText(path, content);
        return path;
    }

    public async Task StartInitialStrataAsync(string preset, int port, string model = "qwen4-35b", string? rawJson = null)
    {
        WriteStrataPreset(preset, port, model, rawJson);
        await StartFakeServerAsync(port, "strata", model);
        ActiveStrataPorts[preset] = port;
    }

    public bool IsStrataOwner(PortOwner owner, string? strataRoot, BackendInfo? fingerprint)
        => !ForeignOwners.ContainsKey(owner.Port) && fingerprint?.Engine == "strata";

    public async Task StopStrataPresetAsync(string strataRoot, string preset, int port, CancellationToken ct)
    {
        StopStrataCalls++;
        if (StartDelay > TimeSpan.Zero) await Task.Delay(StartDelay, ct);
        if (IgnoreStop) return;
        await StopServerOnPortAsync(port);
        ActiveStrataPorts.Remove(preset);
    }

    public async Task<bool> StartStrataPresetAsync(string strataRoot, StrataLaunchPreset preset, CancellationToken ct)
    {
        StartStrataCalls++;
        if (StartDelay > TimeSpan.Zero) await Task.Delay(StartDelay, ct);
        if (FailNextEngineStart)
        {
            FailNextEngineStart = false;
            return false;
        }
        await StartFakeServerAsync(preset.Port, StartUnhealthyServer ? "broken" : "strata", preset.ModelName);
        ActiveStrataPorts[preset.Preset] = preset.Port;
        return true;
    }

    // LM Studio --------------------------------------------------------------------------------------

    private string LmsCliPath => Path.Combine(HomeDirectory, ".lmstudio", "bin", "lms.exe");

    public bool IsLmStudioInstalled() => LmStudioInstalled;
    public string? FindLmStudioCli() => LmStudioInstalled && LmStudioCliInstalled ? LmsCliPath : null;
    public bool IsLmStudioOwner(PortOwner owner, BackendInfo? fingerprint)
        => !ForeignOwners.ContainsKey(owner.Port) && (owner.ProcessName is "lms" or "LM Studio" || fingerprint?.Engine == "lmstudio");

    public async Task StartInitialLmStudioAsync(int? port = null, bool withCli = true)
    {
        LmStudioInstalled = true;
        LmStudioCliInstalled = withCli;
        var p = port ?? LmStudioDefaultPort;
        await StartFakeServerAsync(p, "lmstudio");
        ActiveLmStudioPort = p;
    }

    public async Task StopLmStudioServerAsync(CancellationToken ct)
    {
        StopLmStudioCalls++;
        if (StartDelay > TimeSpan.Zero) await Task.Delay(StartDelay, ct);
        if (ActiveLmStudioPort is { } p)
        {
            await StopServerOnPortAsync(p);
            ActiveLmStudioPort = null;
        }
    }

    public async Task<bool> StartLmStudioServerAsync(int port, CancellationToken ct)
    {
        StartLmStudioCalls++;
        if (StartDelay > TimeSpan.Zero) await Task.Delay(StartDelay, ct);
        if (FailNextEngineStart)
        {
            FailNextEngineStart = false;
            return false;
        }
        await StartFakeServerAsync(port, StartUnhealthyServer ? "broken" : "lmstudio");
        ActiveLmStudioPort = port;
        return true;
    }

    // Fake HTTP servers ------------------------------------------------------------------------------

    public async Task StartFakeServerAsync(int port, string kind, string modelName = "test-model")
    {
        await StopServerOnPortAsync(port);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        var app = builder.Build();

        if (kind == "ollama")
        {
            app.MapGet("/api/version", () => Results.Json(new { version = "0.9.0" }));
            app.MapGet("/api/tags", () => Results.Json(new { models = new[] { new { name = "gemma4:12b", size = 4_000_000_000L } } }));
            app.MapGet("/api/ps", () => Results.Json(new { models = Array.Empty<object>() }));
            app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = "gemma4:12b", @object = "model", owned_by = "library" } } }));
            app.MapPost("/api/generate", () => Results.Json(new { model = "gemma4:12b", done = true }));
            app.MapPost("/v1/chat/completions", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var m = doc.RootElement.TryGetProperty("model", out var mp) ? mp.GetString() ?? "gemma4:12b" : "gemma4:12b";
                if (OnInferenceAsync is not null) await OnInferenceAsync("ollama", m);
                return Results.Json(new { id = "chat-ollama", @object = "chat.completion", model = m, choices = new[] { new { index = 0, message = new { role = "assistant", content = "ok-ollama" }, finish_reason = "stop" } } });
            });
        }
        else if (kind == "strata")
        {
            app.MapGet("/health", () => Results.Json(new { status = "ok", service = "strata", model = modelName, loaded = false }));
            app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = modelName, @object = "model", owned_by = "strata" } } }));
            app.MapPost("/unload", () => Results.Json(new { status = "ok" }));
            app.MapPost("/v1/chat/completions", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var m = doc.RootElement.TryGetProperty("model", out var mp) ? mp.GetString() ?? modelName : modelName;
                if (OnInferenceAsync is not null) await OnInferenceAsync("strata", m);
                return Results.Json(new { id = "chat-strata", @object = "chat.completion", model = m, choices = new[] { new { index = 0, message = new { role = "assistant", content = "ok-strata" }, finish_reason = "stop" } } });
            });
        }
        else if (kind == "lmstudio")
        {
            app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = "qwen-lms", @object = "model", owned_by = "organization_owner" } } }));
            app.MapGet("/api/v0/models", () => Results.Json(new { data = new[] { new { id = "qwen-lms", state = "not-loaded" } } }));
            app.MapPost("/v1/chat/completions", () => Results.Json(new { id = "chat-lms", model = "qwen-lms", choices = Array.Empty<object>() }));
        }
        else if (kind == "llamacpp")
        {
            app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = modelName, @object = "model", owned_by = "llamacpp" } } }));
            app.MapPost("/v1/chat/completions", () => Results.Json(new { id = "chat-llama", model = modelName, choices = Array.Empty<object>() }));
        }
        else
        {
            app.MapGet("/", () => Results.StatusCode(500));
        }

        await app.StartAsync();
        _serversByPort[port] = app;
    }

    public async Task StopServerOnPortAsync(int port)
    {
        if (_serversByPort.Remove(port, out var app))
        {
            try { await app.StopAsync(); await app.DisposeAsync(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var l in _blockers)
        {
            try { l.Stop(); } catch { }
        }
        _blockers.Clear();
        foreach (var app in _serversByPort.Values.ToList())
        {
            try { await app.StopAsync(); await app.DisposeAsync(); } catch { }
        }
        _serversByPort.Clear();
    }
}
