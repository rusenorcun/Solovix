using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Solovix.Core.Engines;
using Solovix.Core.Memory;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class GatewayHardeningTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "solovix_gw_" + Guid.NewGuid().ToString("N"));
    private readonly List<WebApplication> _servers = [];
    private readonly HttpClient _client = new();
    private SolovixRuntime? _runtime;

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

    private async Task<int> StartUpstreamAsync(TimeSpan chatDelay)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = new[] { new { id = "m1", owned_by = "openai" } } }));
        app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            await Task.Delay(chatDelay, ctx.RequestAborted);
            return Results.Json(new { id = "c", model = "m1", choices = Array.Empty<object>() });
        });
        await app.StartAsync();
        _servers.Add(app);
        return new Uri(app.Urls.First()).Port;
    }

    private async Task<string> StartGatewayAsync(int? upstreamPort, Action<AppSettings>? configure = null)
    {
        Directory.CreateDirectory(_dir);
        _runtime = new SolovixRuntime(
            settingsPath: Path.Combine(_dir, "settings.json"),
            logsDirectory: Path.Combine(_dir, "logs"),
            memoryMonitor: new PlentyMemory(),
            discovery: upstreamPort is int p ? new FixedDiscovery(p) : new FixedDiscovery());
        _runtime.Settings.Patch(s =>
        {
            s.Port = 0;
            s.SafeParkingEnabled = false;
            configure?.Invoke(s);
        });
        await _runtime.StartAsync(portOverride: 0);
        return $"http://127.0.0.1:{_runtime.Gateway.BoundPort}";
    }

    public async ValueTask DisposeAsync()
    {
        if (_runtime is not null) await _runtime.DisposeAsync();
        foreach (var s in _servers) { try { await s.StopAsync(); await s.DisposeAsync(); } catch { } }
        _client.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static HttpRequestMessage Get(string url, string? origin)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (origin is not null) req.Headers.Add("Origin", origin);
        return req;
    }

    [Fact]
    public async Task ForeignBrowserOriginIsRejected_LocalAndNonBrowserAllowed()
    {
        var baseUrl = await StartGatewayAsync(null);

        var foreign = await _client.SendAsync(Get($"{baseUrl}/v1/models", "https://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.False(foreign.Headers.Contains("Access-Control-Allow-Origin"));

        var preflight = new HttpRequestMessage(HttpMethod.Options, $"{baseUrl}/v1/chat/completions");
        preflight.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(preflight)).StatusCode);

        var local = await _client.SendAsync(Get($"{baseUrl}/v1/models", "http://localhost:3000"));
        Assert.Equal(HttpStatusCode.OK, local.StatusCode);
        Assert.Equal("http://localhost:3000", local.Headers.GetValues("Access-Control-Allow-Origin").Single());

        var noOrigin = await _client.SendAsync(Get($"{baseUrl}/v1/models", null));
        Assert.Equal(HttpStatusCode.OK, noOrigin.StatusCode);
    }

    [Fact]
    public async Task ConfiguredOriginIsAllowed()
    {
        var baseUrl = await StartGatewayAsync(null, s => s.AllowedOrigins = ["https://chat.example"]);
        var resp = await _client.SendAsync(Get($"{baseUrl}/v1/models", "https://chat.example"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task NonStringModelIsBadRequestAndLogged()
    {
        var baseUrl = await StartGatewayAsync(null);
        var resp = await _client.PostAsync($"{baseUrl}/v1/chat/completions",
            new StringContent("""{"model": 42, "messages": []}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains(_runtime!.Logs.GetRecentRequests(), r => r.HttpStatus == 400 && r.Outcome == "invalid_model");
    }

    [Fact]
    public async Task UpstreamTimeoutIs504()
    {
        var upstream = await StartUpstreamAsync(TimeSpan.FromSeconds(10));
        var baseUrl = await StartGatewayAsync(upstream, s => s.UpstreamTimeoutSec = 1);

        var resp = await _client.PostAsJsonAsync($"{baseUrl}/v1/chat/completions", new { model = "m1", messages = Array.Empty<object>() });

        Assert.Equal(HttpStatusCode.GatewayTimeout, resp.StatusCode);
        Assert.Contains(_runtime!.Logs.GetRecentRequests(), r => r.HttpStatus == 504 && r.Outcome == "upstream_timeout");
    }
}
