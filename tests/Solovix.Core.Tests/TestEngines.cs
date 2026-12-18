using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Solovix.Core.Engines;
using Solovix.Core.Memory;
using Solovix.Core.Models;

namespace Solovix.Core.Tests;

/// <summary>Shared fakes for tests that run a whole daemon: mock engines, discovery, memory, services.</summary>
public sealed class TestEngines : IAsyncDisposable
{
    private readonly List<WebApplication> _servers = [];

    public sealed class FixedDiscovery(params int[] ports) : IPortDiscovery
    {
        private readonly PortDiscovery _inner = new();

        public Task<List<BackendInfo>> DiscoverAsync(string host = "127.0.0.1", IEnumerable<int>? explicitPorts = null,
            IEnumerable<int>? ignorePorts = null, TimeSpan? probeTimeout = null, CancellationToken ct = default)
            => _inner.DiscoverAsync(host, ports.Concat(explicitPorts ?? []).Distinct(), ignorePorts, TimeSpan.FromMilliseconds(800), ct);

        public Task<BackendInfo?> FingerprintPortAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
            => _inner.FingerprintPortAsync(host, port, timeout, ct);
    }

    public sealed class PlentyMemory : IMemoryMonitor
    {
        public MemorySnapshot GetSnapshot(bool forceFresh = false) => new(
            64L << 30, 48L << 30, 16L << 30, 14L << 30, 2L << 30, "TestGPU", true, DateTimeOffset.UtcNow);

        public SafeParkDecision EvaluateSafeParking(MemorySnapshot snapshot, IReadOnlyList<LoadedModelInfo> currentlyLoaded,
            long? incomingModelBytes, AppSettings settings, string targetKey)
            => new(true, 0, 0, 0, 0, 0, 0, 0, "ok");
    }

    public sealed class CountingServiceManager : IEngineServiceManager
    {
        public int StopAllCalls;
        public int StartNowCalls;
        public int StopNowCalls;

        public bool IsManagedRunning(string host, int port) => false;
        public Task<ServiceLease> EnsureEngineRunningAsync(BackendInfo backend, ManualEngineConfig? config, CancellationToken ct = default)
            => Task.FromResult(new ServiceLease($"{backend.Host}:{backend.Port}", false, config));
        public Task ReleaseEngineUsageAsync(ServiceLease lease) => Task.CompletedTask;
        public Task<bool> StartManualEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default)
        {
            Interlocked.Increment(ref StartNowCalls);
            return Task.FromResult(true);
        }
        public Task<bool> StopManagedEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default)
        {
            Interlocked.Increment(ref StopNowCalls);
            return Task.FromResult(true);
        }
        public Task StopAllStartedBySolovixAsync()
        {
            Interlocked.Increment(ref StopAllCalls);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A small Ollama: /api/tags lists Models, /api/ps lists Loaded, keep_alive 0 unloads. Like the real scheduler,
    /// options.num_gpu = 0 (re)loads a model on the CPU (size_vram 0), and a request without num_gpu never moves a
    /// loaded model (no reload), so a model parked in RAM stays there until it is unloaded first.
    /// </summary>
    public sealed class MockOllama
    {
        public int Port { get; init; }
        public List<string> Models { get; } = ["gpt-oss:20b", "gemma4:12b"];
        public List<string> Loaded { get; } = [];
        /// <summary>Loaded models that sit in RAM (num_gpu 0).</summary>
        public HashSet<string> OnCpu { get; } = [];
        public List<string> UnloadCalls { get; } = [];
        public List<string> LoadCalls { get; } = [];
        /// <summary>Loads that went to the GPU.</summary>
        public List<string> GpuLoads { get; } = [];
        public List<string> Requests { get; } = [];
        public object Gate { get; } = new();

        /// <summary>A generate/chat request for <paramref name="model"/>; numGpu null = not sent.</summary>
        public void Use(string model, int? numGpu)
        {
            if (numGpu == 0)
            {
                if (!Loaded.Contains(model)) Loaded.Add(model);
                OnCpu.Add(model);
            }
            else if (!Loaded.Contains(model) || (numGpu > 0 && OnCpu.Contains(model)))
            {
                if (!Loaded.Contains(model)) Loaded.Add(model);
                OnCpu.Remove(model);
                GpuLoads.Add(model);
            }
        }
    }

    public async Task<MockOllama> StartOllamaAsync()
    {
        MockOllama? mock = null;
        var port = await StartAsync(app =>
        {
            app.MapGet("/api/version", () => Results.Json(new { version = "0.9.0" }));
            app.MapGet("/api/tags", () =>
            {
                lock (mock!.Gate) return Results.Json(new { models = mock.Models.Select(m => new { name = m, size = 8_000_000_000L }).ToArray() });
            });
            app.MapGet("/api/ps", () =>
            {
                lock (mock!.Gate) return Results.Json(new { models = mock.Loaded.Select(m => new { name = m, size = 8_000_000_000L, size_vram = mock.OnCpu.Contains(m) ? 0L : 8_000_000_000L }).ToArray() });
            });
            app.MapGet("/v1/models", () =>
            {
                lock (mock!.Gate) return Results.Json(new { @object = "list", data = mock.Models.Select(m => new { id = m, @object = "model", owned_by = "library" }).ToArray() });
            });
            app.MapPost("/api/generate", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var model = doc.RootElement.GetProperty("model").GetString() ?? "";
                var unload = doc.RootElement.TryGetProperty("keep_alive", out var ka) &&
                             ((ka.ValueKind == JsonValueKind.Number && ka.GetDouble() == 0) || (ka.ValueKind == JsonValueKind.String && ka.GetString() is "0" or "0s"));
                lock (mock!.Gate)
                {
                    mock.Requests.Add("generate:" + model);
                    if (unload)
                    {
                        mock.UnloadCalls.Add(model);
                        mock.Loaded.Remove(model);
                        mock.OnCpu.Remove(model);
                    }
                    else
                    {
                        mock.LoadCalls.Add(model);
                        int? numGpu = doc.RootElement.TryGetProperty("options", out var o) && o.TryGetProperty("num_gpu", out var ng) ? ng.GetInt32() : null;
                        mock.Use(model, numGpu);
                    }
                }
                return Results.Json(new { model, done = true });
            });
            app.MapPost("/v1/chat/completions", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var model = doc.RootElement.GetProperty("model").GetString() ?? "";
                lock (mock!.Gate)
                {
                    mock.Requests.Add("chat:" + model);
                    mock.Use(model, null);
                }
                return Results.Json(new { id = "x", model, choices = Array.Empty<object>() });
            });
        }, p => mock = new MockOllama { Port = p });
        return mock!;
    }

    private async Task<int> StartAsync(Action<WebApplication> configure, Action<int>? onPort = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        configure(app);
        await app.StartAsync();
        var port = new Uri(app.Urls.First()).Port;
        onPort?.Invoke(port);
        _servers.Add(app);
        return port;
    }

    /// <summary>
    /// A free port low enough that the takeover's hidden port (+10000) is still a valid port. The test
    /// takeover uses +100, and the next one when that is busy, so those two must be free as well.
    /// </summary>
    public static int FreePort()
    {
        while (true)
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            if (port <= 55000 && CanBind(port + 100) && CanBind(port + 101)) return port;
        }
    }

    private static bool CanBind(int port)
    {
        try
        {
            var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _servers)
        {
            try { await s.StopAsync(); await s.DisposeAsync(); } catch { }
        }
    }
}
