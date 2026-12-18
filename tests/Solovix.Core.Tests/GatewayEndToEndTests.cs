using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Solovix.Core;
using Solovix.Core.Engines;
using Solovix.Core.Memory;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class GatewayEndToEndTests : IAsyncDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "solovix_e2e_" + Guid.NewGuid().ToString("N"));
    private readonly List<WebApplication> _mockServers = [];
    private readonly HttpClient _client = new();

    private sealed class IsolatedDiscovery(params int[] allowedPorts) : IPortDiscovery
    {
        private readonly PortDiscovery _inner = new();
        private readonly int[] _allowed = allowedPorts;

        public Task<List<BackendInfo>> DiscoverAsync(
            string host = "127.0.0.1",
            IEnumerable<int>? explicitPorts = null,
            IEnumerable<int>? ignorePorts = null,
            TimeSpan? probeTimeout = null,
            CancellationToken ct = default)
            => _inner.DiscoverAsync(host, _allowed, ignorePorts, probeTimeout ?? TimeSpan.FromMilliseconds(500), ct);

        public Task<BackendInfo?> FingerprintPortAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
            => _inner.FingerprintPortAsync(host, port, timeout, ct);
    }

    private sealed class MockMemory(long availRamGb, long availVramGb) : IMemoryMonitor
    {
        public long AvailRamGb { get; set; } = availRamGb;
        public long AvailVramGb { get; set; } = availVramGb;

        public MemorySnapshot GetSnapshot(bool forceFresh = false) => new(
            64L * 1024 * 1024 * 1024,
            AvailRamGb * 1024 * 1024 * 1024,
            16L * 1024 * 1024 * 1024,
            AvailVramGb * 1024 * 1024 * 1024,
            (16 - AvailVramGb) * 1024 * 1024 * 1024,
            "TestGPU",
            true,
            DateTimeOffset.UtcNow);

        public SafeParkDecision EvaluateSafeParking(
            MemorySnapshot snapshot,
            IReadOnlyList<LoadedModelInfo> currentlyLoaded,
            long? incomingModelBytes,
            AppSettings settings,
            string targetKey)
            => new SystemMemoryMonitor().EvaluateSafeParking(snapshot, currentlyLoaded, incomingModelBytes, settings, targetKey);
    }

    private sealed class MockServiceManager : IEngineServiceManager
    {
        public bool Online { get; private set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        private readonly Func<Task> _onStart;
        private readonly Func<Task> _onStop;

        public MockServiceManager(Func<Task> onStart, Func<Task> onStop)
        {
            _onStart = onStart;
            _onStop = onStop;
        }

        public bool IsManagedRunning(string host, int port) => Online;

        public async Task<ServiceLease> EnsureEngineRunningAsync(BackendInfo backend, ManualEngineConfig? config, CancellationToken ct = default)
        {
            if (config?.AutoStartEnabled == true && !Online)
            {
                StartCalls++;
                await _onStart();
                Online = true;
                return new ServiceLease($"{backend.Host}:{backend.Port}", StartedBySolovix: true, config);
            }
            return new ServiceLease($"{backend.Host}:{backend.Port}", StartedBySolovix: false, config);
        }

        public async Task ReleaseEngineUsageAsync(ServiceLease lease)
        {
            if (lease.StartedBySolovix && lease.Config?.RestoreAfterRequest == true && Online)
            {
                StopCalls++;
                await _onStop();
                Online = false;
            }
        }

        public Task<bool> StartManualEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> StopManagedEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default) => Task.FromResult(true);
        public Task StopAllStartedBySolovixAsync() => Task.CompletedTask;
    }

    private async Task<(WebApplication App, int Port)> StartMockServerAsync(Action<WebApplication> configure)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        configure(app);
        await app.StartAsync();
        var port = new Uri(app.Urls.First()).Port;
        _mockServers.Add(app);
        return (app, port);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _mockServers)
        {
            try { await s.StopAsync(); await s.DisposeAsync(); } catch { }
        }
        _client.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public async Task EndToEndDiscoveryEvictionGamingModeAndSafeParking()
    {
        Directory.CreateDirectory(_tempDir);
        bool strataLoaded = true;
        int strataUnloadCalls = 0;
        string? ollamaLastModel = null;
        var ollamaLoaded = new List<string>();

        var (_, strataPort) = await StartMockServerAsync(app =>
        {
            app.MapGet("/health", () => Results.Json(new { status = "ok", service = "strata", model = "qwen4-35b", loaded = strataLoaded }));
            app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = "qwen4-35b", @object = "model", owned_by = "strata" } } }));
            app.MapPost("/unload", () =>
            {
                strataUnloadCalls++;
                strataLoaded = false;
                return Results.Json(new { status = "unloaded" });
            });
            app.MapPost("/v1/chat/completions", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                strataLoaded = true;
                return Results.Json(new { id = "cmpl-strata", model = doc.RootElement.GetProperty("model").GetString(), choices = Array.Empty<object>() });
            });
        });

        var (_, ollamaPort) = await StartMockServerAsync(app =>
        {
            app.MapGet("/api/version", () => Results.Json(new { version = "0.9.0" }));
            app.MapGet("/api/tags", () => Results.Json(new
            {
                models = new[]
                {
                    new { name = "gpt-oss:20b", size = 12_000_000_000L }
                }
            }));
            app.MapGet("/api/ps", () => Results.Json(new
            {
                models = ollamaLoaded.Select(m => new { name = m, size = 12_000_000_000L, size_vram = 12_000_000_000L })
            }));
            app.MapGet("/v1/models", () => Results.Json(new
            {
                @object = "list",
                data = new[] { new { id = "gpt-oss:20b", @object = "model", owned_by = "library" } }
            }));
            app.MapPost("/api/generate", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                if (doc.RootElement.TryGetProperty("keep_alive", out var ka) && ka.ValueKind == JsonValueKind.Number && ka.GetInt32() == 0)
                {
                    var m = doc.RootElement.GetProperty("model").GetString();
                    if (m is not null) ollamaLoaded.Remove(m);
                }
                return Results.Json(new { done = true });
            });
            app.MapPost("/v1/chat/completions", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                ollamaLastModel = doc.RootElement.GetProperty("model").GetString();
                if (ollamaLastModel is not null && !ollamaLoaded.Contains(ollamaLastModel)) ollamaLoaded.Add(ollamaLastModel);
                return Results.Json(new { id = "cmpl-ollama", model = ollamaLastModel, choices = Array.Empty<object>() });
            });
        });

        var mockMem = new MockMemory(availRamGb: 64, availVramGb: 16);
        await using var runtime = new SolovixRuntime(
            settingsPath: Path.Combine(_tempDir, "settings.json"),
            logsDirectory: Path.Combine(_tempDir, "logs"),
            memoryMonitor: mockMem,
            discovery: new IsolatedDiscovery(strataPort, ollamaPort));

        runtime.Settings.Patch(s =>
        {
            s.Host = "127.0.0.1";
            s.Port = 0; // dynamic port
            s.UnloadSettleSec = 0;
            s.SafeParkingEnabled = true;
            s.ManualEngines =
            [
                // 16 GB: still too big in step 4 even after the 12 GB Ollama model's VRAM is freed (1 + 1 - 2 + 12 = 12 GB).
                new ManualEngineConfig { Name = "MockStrata", EngineType = "strata", Host = "127.0.0.1", Port = strataPort, EstimatedModelSizeMb = 16384 },
                new ManualEngineConfig { Name = "MockOllama", EngineType = "ollama", Host = "127.0.0.1", Port = ollamaPort }
            ];
        });

        await runtime.StartAsync(portOverride: 0);
        var baseUrl = $"http://127.0.0.1:{runtime.Gateway.BoundPort}";

        // 1. Unified /v1/models lists both engines tagged
        var modelsJson = await _client.GetFromJsonAsync<JsonElement>($"{baseUrl}/v1/models");
        var ids = modelsJson.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToHashSet();
        Assert.Contains("qwen4-35b (strata)", ids);
        Assert.Contains("gpt-oss:20b (ollama)", ids);

        // 2. Request to Ollama unloads Strata and strips tag
        var resp1 = await _client.PostAsJsonAsync($"{baseUrl}/v1/chat/completions", new
        {
            model = "gpt-oss:20b (ollama)",
            messages = new[] { new { role = "user", content = "merhaba" } }
        });
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        Assert.Equal("gpt-oss:20b", ollamaLastModel);
        Assert.False(strataLoaded);
        Assert.True(strataUnloadCalls >= 1);

        // 3. Gaming mode immediately returns 503 and logs rejection
        runtime.GamingMode.SetEnabled(true, "test");
        var respGm = await _client.PostAsJsonAsync($"{baseUrl}/v1/chat/completions", new
        {
            model = "gpt-oss:20b (ollama)",
            messages = new[] { new { role = "user", content = "blocked" } }
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, respGm.StatusCode);
        Assert.Contains(runtime.Logs.GetRecentRequests(), r => r.Outcome == "rejected_gaming_mode");
        runtime.GamingMode.SetEnabled(false, "test");

        // 4. Safe Parking Guard blocks loading if memory is insufficient
        mockMem.AvailRamGb = 1;
        mockMem.AvailVramGb = 1;
        var respMem = await _client.PostAsJsonAsync($"{baseUrl}/v1/chat/completions", new
        {
            model = "qwen4-35b (strata)",
            messages = new[] { new { role = "user", content = "too big" } }
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, respMem.StatusCode);
        Assert.Contains(runtime.Logs.GetRecentLifecycle(), l => l.EventType == "safe_park_blocked");
    }

    [Fact]
    public async Task OnDemandServiceAutoStartsAndRestoresAfterRequest()
    {
        Directory.CreateDirectory(_tempDir);
        WebApplication? lazyServer = null;
        int lazyPort = 0;

        // Reserve an ephemeral port by starting and stopping once, or better: start server only inside mock OnStart!
        // To know the port ahead of time without collision, find a free TCP port first.
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            lazyPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        var svcMgr = new MockServiceManager(
            onStart: async () =>
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, lazyPort));
                lazyServer = builder.Build();
                lazyServer.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = "lazy-model", @object = "model", owned_by = "openai" } } }));
                lazyServer.MapPost("/v1/chat/completions", () => Results.Json(new { id = "cmpl-lazy", model = "lazy-model", choices = Array.Empty<object>() }));
                await lazyServer.StartAsync();
            },
            onStop: async () =>
            {
                if (lazyServer is not null)
                {
                    await lazyServer.StopAsync();
                    await lazyServer.DisposeAsync();
                    lazyServer = null;
                }
            });

        await using var runtime = new SolovixRuntime(
            settingsPath: Path.Combine(_tempDir, "settings.json"),
            logsDirectory: Path.Combine(_tempDir, "logs"),
            memoryMonitor: new MockMemory(64, 16),
            serviceManager: svcMgr,
            discovery: new IsolatedDiscovery(lazyPort));

        runtime.Settings.Patch(s =>
        {
            s.Port = 0;
            s.SafeParkingEnabled = false;
            s.ManualEngines =
            [
                new ManualEngineConfig
                {
                    Name = "LazyEngine",
                    EngineType = "openai",
                    Host = "127.0.0.1",
                    Port = lazyPort,
                    ManualModels = ["lazy-model"],
                    AutoStartEnabled = true,
                    RestoreAfterRequest = true,
                    IdleStopDelaySec = 0
                }
            ];
        });

        await runtime.StartAsync(portOverride: 0);
        var baseUrl = $"http://127.0.0.1:{runtime.Gateway.BoundPort}";

        var resp = await _client.PostAsJsonAsync($"{baseUrl}/v1/chat/completions", new
        {
            model = "lazy-model (openai)",
            messages = new[] { new { role = "user", content = "wake up" } }
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(1, svcMgr.StartCalls);
        Assert.Equal(1, svcMgr.StopCalls);
        Assert.False(svcMgr.Online);
    }

    [Fact]
    public async Task AutoStartedEngine_StartsOnlyAfterOtherEnginesLeftVram()
    {
        // An engine like Strata loads its model as it starts, so the GPU has to be free by then.
        Directory.CreateDirectory(_tempDir);
        var ollamaLoaded = new List<string> { "gpt-oss:20b" };
        bool? ollamaLoadedAtStart = null;
        WebApplication? lazyServer = null;
        var lazyPort = TestEngines.FreePort();

        var (_, ollamaPort) = await StartMockServerAsync(app =>
        {
            app.MapGet("/api/version", () => Results.Json(new { version = "0.9.0" }));
            app.MapGet("/api/tags", () => Results.Json(new { models = new[] { new { name = "gpt-oss:20b", size = 12_000_000_000L } } }));
            app.MapGet("/api/ps", () => Results.Json(new
            {
                models = ollamaLoaded.Select(m => new { name = m, size = 12_000_000_000L, size_vram = 12_000_000_000L })
            }));
            app.MapPost("/api/generate", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                if (doc.RootElement.TryGetProperty("keep_alive", out var ka) && ka.ValueKind == JsonValueKind.Number && ka.GetInt32() == 0)
                {
                    ollamaLoaded.Remove(doc.RootElement.GetProperty("model").GetString()!);
                }
                return Results.Json(new { done = true });
            });
        });

        var svcMgr = new MockServiceManager(
            onStart: async () =>
            {
                ollamaLoadedAtStart = ollamaLoaded.Count > 0;
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, lazyPort));
                lazyServer = builder.Build();
                lazyServer.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = "lazy-model", @object = "model", owned_by = "openai" } } }));
                lazyServer.MapPost("/v1/chat/completions", () => Results.Json(new { id = "cmpl-lazy", model = "lazy-model", choices = Array.Empty<object>() }));
                await lazyServer.StartAsync();
            },
            onStop: () => Task.CompletedTask);

        await using var runtime = new SolovixRuntime(
            settingsPath: Path.Combine(_tempDir, "settings.json"),
            logsDirectory: Path.Combine(_tempDir, "logs"),
            memoryMonitor: new MockMemory(64, 16),
            serviceManager: svcMgr,
            discovery: new IsolatedDiscovery(ollamaPort, lazyPort));

        runtime.Settings.Patch(s =>
        {
            s.Port = 0;
            s.UnloadSettleSec = 0;
            s.SafeParkingEnabled = false;
            s.ManualEngines =
            [
                new ManualEngineConfig { Name = "MockOllama", EngineType = "ollama", Host = "127.0.0.1", Port = ollamaPort },
                new ManualEngineConfig
                {
                    Name = "LazyEngine",
                    EngineType = "openai",
                    Host = "127.0.0.1",
                    Port = lazyPort,
                    ManualModels = ["lazy-model"],
                    AutoStartEnabled = true
                }
            ];
        });

        try
        {
            await runtime.StartAsync(portOverride: 0);
            var baseUrl = $"http://127.0.0.1:{runtime.Gateway.BoundPort}";

            var resp = await _client.PostAsJsonAsync($"{baseUrl}/v1/chat/completions", new
            {
                model = "lazy-model (openai)",
                messages = new[] { new { role = "user", content = "wake up" } }
            });

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(1, svcMgr.StartCalls);
            Assert.False(ollamaLoadedAtStart);
        }
        finally
        {
            if (lazyServer is not null) { await lazyServer.StopAsync(); await lazyServer.DisposeAsync(); }
        }
    }

    [Fact]
    public async Task TaggedRequestRoutesToMatchingEngineEvenWhenTagModelsIsFalse()
    {
        Directory.CreateDirectory(_tempDir);
        var ollamaHits = 0;
        var strataHits = 0;
        string? strataReceivedModel = null;

        var (_, ollamaPort) = await StartMockServerAsync(app =>
        {
            app.MapGet("/api/tags", () => Results.Json(new { models = new[] { new { name = "x", size = 1_000_000L } } }));
            app.MapGet("/api/ps", () => Results.Json(new { models = Array.Empty<object>() }));
            app.MapPost("/v1/chat/completions", () =>
            {
                ollamaHits++;
                return Results.Json(new { id = "ollama-1", model = "x", choices = Array.Empty<object>() });
            });
        });

        var (_, strataPort) = await StartMockServerAsync(app =>
        {
            app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = "x", @object = "model", owned_by = "strata" } } }));
            app.MapPost("/v1/chat/completions", async (HttpRequest req) =>
            {
                strataHits++;
                using var doc = await JsonDocument.ParseAsync(req.Body);
                strataReceivedModel = doc.RootElement.GetProperty("model").GetString();
                return Results.Json(new { id = "strata-1", model = "x", choices = Array.Empty<object>() });
            });
        });

        await using var runtime = new SolovixRuntime(
            settingsPath: Path.Combine(_tempDir, "settings.json"),
            logsDirectory: Path.Combine(_tempDir, "logs"),
            memoryMonitor: new MockMemory(64, 16),
            discovery: new IsolatedDiscovery(ollamaPort));

        runtime.Settings.Patch(s =>
        {
            s.Port = 0;
            s.TagModels = false;
            s.SafeParkingEnabled = false;
            s.ManualEngines =
            [
                new ManualEngineConfig
                {
                    Name = "StrataMock",
                    EngineType = "strata",
                    Host = "127.0.0.1",
                    Port = strataPort,
                    ManualModels = ["x"]
                }
            ];
        });

        await runtime.StartAsync(portOverride: 0);
        var baseUrl = $"http://127.0.0.1:{runtime.Gateway.BoundPort}";

        var resp = await _client.PostAsJsonAsync($"{baseUrl}/v1/chat/completions", new
        {
            model = "x (strata)",
            messages = new[] { new { role = "user", content = "hi" } }
        });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(1, strataHits);
        Assert.Equal(0, ollamaHits);
        Assert.Equal("x", strataReceivedModel);
    }
}
