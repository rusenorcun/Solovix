using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Solovix.Core.Engines;
using Solovix.Core.Memory;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class PinnedListenerTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "solovix_pin_" + Guid.NewGuid().ToString("N"));
    private readonly List<WebApplication> _servers = [];
    private readonly HttpClient _client = new();
    private SolovixRuntime? _runtime;

    // Mock engine state
    private bool _strataLoaded;
    private int _strataUnloads;
    private string? _strataLastModel;
    private readonly List<string> _ollamaLoaded = [];
    private int _ollamaUnloads;

    private sealed class FixedDiscovery(params int[] ports) : IPortDiscovery
    {
        private readonly PortDiscovery _inner = new();
        public Task<List<BackendInfo>> DiscoverAsync(string host = "127.0.0.1", IEnumerable<int>? explicitPorts = null,
            IEnumerable<int>? ignorePorts = null, TimeSpan? probeTimeout = null, CancellationToken ct = default)
            => _inner.DiscoverAsync(host, ports, ignorePorts, TimeSpan.FromMilliseconds(500), ct);
        public Task<BackendInfo?> FingerprintPortAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
            => _inner.FingerprintPortAsync(host, port, timeout, ct);
    }

    private sealed class PlentyMemory : IMemoryMonitor
    {
        public MemorySnapshot GetSnapshot(bool forceFresh = false) => new(
            64L << 30, 64L << 30, 16L << 30, 16L << 30, 0, "TestGPU", true, DateTimeOffset.UtcNow);
        public SafeParkDecision EvaluateSafeParking(MemorySnapshot s, IReadOnlyList<LoadedModelInfo> l, long? i, AppSettings st, string k)
            => new(true, 0, 0, 0, 0, 0, 0, 0, "ok");
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private async Task<int> StartAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        _servers.Add(app);
        return new Uri(app.Urls.First()).Port;
    }

    private Task<int> StartStrataAsync() => StartAsync(app =>
    {
        app.MapGet("/health", () => Results.Json(new { status = "ok", service = "strata", model = "qwen4-35b", loaded = _strataLoaded }));
        app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = "qwen4-35b", owned_by = "strata" } } }));
        app.MapPost("/unload", () => { _strataUnloads++; _strataLoaded = false; return Results.Json(new { status = "unloaded" }); });
        app.MapPost("/load", () => { _strataLoaded = true; return Results.Json(new { status = "loaded" }); });
        app.MapPost("/v1/messages", async (HttpRequest req) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body);
            _strataLastModel = doc.RootElement.GetProperty("model").GetString();
            _strataLoaded = true;
            return Results.Json(new { id = "msg_1", type = "message", content = Array.Empty<object>() });
        });
    });

    private Task<int> StartOllamaAsync() => StartAsync(app =>
    {
        app.MapGet("/api/version", () => Results.Json(new { version = "0.40.0" }));
        app.MapGet("/api/tags", () => Results.Json(new { models = new[] { new { name = "gemma4:12b", size = 8_000_000_000L } } }));
        app.MapGet("/api/ps", () => Results.Json(new { models = _ollamaLoaded.Select(m => new { name = m, size = 8_000_000_000L, size_vram = 8_000_000_000L }) }));
        app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = "gemma4:12b", owned_by = "library" } } }));
        app.MapPost("/api/generate", async (HttpRequest req) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var model = doc.RootElement.GetProperty("model").GetString()!;
            if (doc.RootElement.TryGetProperty("keep_alive", out var ka) && ka.ValueKind == JsonValueKind.Number && ka.GetInt32() == 0)
            {
                _ollamaUnloads++;
                _ollamaLoaded.Remove(model);
            }
            else if (!_ollamaLoaded.Contains(model))
            {
                _ollamaLoaded.Add(model);
            }
            return Results.Json(new { model, done = true });
        });
    });

    private async Task StartRuntimeAsync(int[] discoverPorts, List<PinnedListenerConfig> pins)
    {
        Directory.CreateDirectory(_dir);
        _runtime = new SolovixRuntime(
            settingsPath: Path.Combine(_dir, "settings.json"),
            logsDirectory: Path.Combine(_dir, "logs"),
            memoryMonitor: new PlentyMemory(),
            discovery: new FixedDiscovery(discoverPorts));
        _runtime.Settings.Patch(s =>
        {
            s.Port = 0;
            s.UnloadSettleSec = 0;
            s.SafeParkingEnabled = false;
            s.PinnedListeners = pins;
        });
        await _runtime.StartAsync(portOverride: 0);
    }

    public async ValueTask DisposeAsync()
    {
        if (_runtime is not null) await _runtime.DisposeAsync();
        foreach (var s in _servers) { try { await s.StopAsync(); await s.DisposeAsync(); } catch { } }
        _client.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task PinnedStrataPort_QueuesInference_EvictsOllama_AndKeepsBodyUntouched()
    {
        var strata = await StartStrataAsync();
        var ollama = await StartOllamaAsync();
        _ollamaLoaded.Add("gemma4:12b");
        var pinPort = FreePort();
        await StartRuntimeAsync([strata, ollama, pinPort],
            [new PinnedListenerConfig { Name = "qwen4", Port = pinPort, TargetPort = strata }]);

        // Claude Code talks Anthropic API with a Claude model name to a single-model Strata server.
        var resp = await _client.PostAsJsonAsync($"http://127.0.0.1:{pinPort}/v1/messages",
            new { model = "claude-sonnet", max_tokens = 10, messages = new[] { new { role = "user", content = "hi" } } });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("claude-sonnet", _strataLastModel);   // forwarded as sent
        Assert.Equal(1, _ollamaUnloads);                     // the other engine's model was evicted first
        var log = Assert.Single(_runtime!.Logs.GetRecentRequests());
        Assert.Equal($":{pinPort}/v1/messages", log.Path);
        Assert.Equal("strata", log.Engine);
        Assert.Equal("qwen4-35b", log.ResolvedModel);
    }

    [Fact]
    public async Task PinnedPort_ForwardsNonInferenceRequestsUnqueued()
    {
        var strata = await StartStrataAsync();
        var pinPort = FreePort();
        await StartRuntimeAsync([strata], [new PinnedListenerConfig { Port = pinPort, TargetPort = strata }]);

        var health = await _client.GetFromJsonAsync<JsonElement>($"http://127.0.0.1:{pinPort}/health");
        Assert.Equal("strata", health.GetProperty("service").GetString());

        var unload = await _client.PostAsync($"http://127.0.0.1:{pinPort}/unload?wait=60", JsonContent.Create(new { }));
        Assert.Equal(HttpStatusCode.OK, unload.StatusCode);
        Assert.Equal(1, _strataUnloads);
        Assert.Empty(_runtime!.Logs.GetRecentRequests());
    }

    [Fact]
    public async Task OllamaUnloadRequestIsNotTreatedAsALoad()
    {
        var strata = await StartStrataAsync();
        var ollama = await StartOllamaAsync();
        _strataLoaded = true;
        _ollamaLoaded.Add("gemma4:12b");
        var pinPort = FreePort();
        await StartRuntimeAsync([strata, ollama], [new PinnedListenerConfig { Port = pinPort, TargetPort = ollama }]);

        var resp = await _client.PostAsJsonAsync($"http://127.0.0.1:{pinPort}/api/generate",
            new { model = "gemma4:12b", prompt = "", keep_alive = 0, stream = false });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Empty(_ollamaLoaded);
        Assert.True(_strataLoaded);          // nothing else was evicted
        Assert.Equal(0, _strataUnloads);
        Assert.Contains(_runtime!.Logs.GetRecentRequests(), r => r.Outcome == "unload_passthrough");
    }

    [Fact]
    public async Task BusyPinnedPortDoesNotStopTheGateway_AndPinnedPortsAreNotDiscoveredAsEngines()
    {
        var strata = await StartStrataAsync();
        var freePin = FreePort();
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var busyPin = ((IPEndPoint)blocker.LocalEndpoint).Port;

        await StartRuntimeAsync([strata, freePin],
        [
            new PinnedListenerConfig { Port = freePin, TargetPort = strata },
            new PinnedListenerConfig { Port = busyPin, TargetPort = strata }
        ]);

        var statuses = _runtime!.Gateway.PinnedStatuses;
        Assert.True(statuses.Single(s => s.Port == freePin).Listening);
        var busy = statuses.Single(s => s.Port == busyPin);
        Assert.False(busy.Listening);
        Assert.Contains("PID", busy.Error);
        Assert.Contains(_runtime.Logs.GetRecentLifecycle(), l => l.EventType == "pinned_listener_failed");

        var models = await _client.GetFromJsonAsync<JsonElement>($"http://127.0.0.1:{_runtime.Gateway.BoundPort}/v1/models");
        Assert.Single(models.GetProperty("data").EnumerateArray());
    }

    [Theory]
    [InlineData("/api/generate", """{"model":"m","keep_alive":0}""", true)]
    [InlineData("/api/generate", """{"model":"m","keep_alive":"0s","prompt":""}""", true)]
    [InlineData("/api/chat", """{"model":"m","keep_alive":0,"messages":[]}""", true)]
    [InlineData("/api/generate", """{"model":"m","keep_alive":0,"prompt":"hi"}""", false)]
    [InlineData("/api/generate", """{"model":"m","keep_alive":"5m"}""", false)]
    [InlineData("/v1/chat/completions", """{"model":"m","keep_alive":0}""", false)]
    public void DetectsOllamaUnloadOnlyRequests(string path, string json, bool expected)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject;
        Assert.Equal(expected, Solovix.Core.Gateway.SolovixGatewayServer.IsOllamaUnloadOnly(path, payload));
    }
}
