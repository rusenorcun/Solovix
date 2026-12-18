using System.Net.NetworkInformation;
using System.Text.Json;
using Solovix.Core.Models;

namespace Solovix.Core.Engines;

public interface IPortDiscovery
{
    Task<List<BackendInfo>> DiscoverAsync(
        string host = "127.0.0.1",
        IEnumerable<int>? explicitPorts = null,
        IEnumerable<int>? ignorePorts = null,
        TimeSpan? probeTimeout = null,
        CancellationToken ct = default);

    Task<BackendInfo?> FingerprintPortAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default);
}

public sealed class PortDiscovery : IPortDiscovery
{
    public static readonly int[] CommonLlmPorts =
    [
        11434, 11433,               // Ollama
        1234,                       // LM Studio
        1337,                       // Jan
        5000, 5001,                 // TabbyAPI / KoboldCPP
        8000,                       // vLLM / SGLang
        8080, 8081, 8082, 8083, 8084, 8085,
        18080, 18081, 18082, 18083, 18084, 18085 // Strata / llama.cpp
    ];

    private const int MinScanPort = 1024;
    private const int MaxScanPort = 49151;

    private readonly HttpClient _http;
    private readonly IEngineAdapter _adapter;

    public PortDiscovery(HttpClient? httpClient = null, IEngineAdapter? adapter = null)
    {
        _http = httpClient ?? new HttpClient();
        _adapter = adapter ?? new EngineAdapter(_http);
    }

    public static IReadOnlySet<int> GetCandidateListeningPorts()
    {
        var ports = new HashSet<int>(CommonLlmPorts);
        try
        {
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            foreach (var ep in listeners)
            {
                if (ep.Port >= MinScanPort && ep.Port <= MaxScanPort)
                {
                    ports.Add(ep.Port);
                }
            }
        }
        catch
        {
            // Fall back to CommonLlmPorts
        }
        return ports;
    }

    public async Task<List<BackendInfo>> DiscoverAsync(
        string host = "127.0.0.1",
        IEnumerable<int>? explicitPorts = null,
        IEnumerable<int>? ignorePorts = null,
        TimeSpan? probeTimeout = null,
        CancellationToken ct = default)
    {
        var ignored = new HashSet<int>(ignorePorts ?? []);
        var candidates = (explicitPorts is not null ? explicitPorts.ToHashSet() : GetCandidateListeningPorts().ToHashSet())
            .Where(p => !ignored.Contains(p))
            .OrderBy(p => p)
            .ToList();

        if (candidates.Count == 0) return [];

        var timeout = probeTimeout ?? TimeSpan.FromMilliseconds(350);
        using var sem = new SemaphoreSlim(24);
        var tasks = candidates.Select(async port =>
        {
            await sem.WaitAsync(ct);
            try
            {
                return await FingerprintPortAsync(host, port, timeout, ct);
            }
            finally
            {
                sem.Release();
            }
        }).ToList();

        var results = await Task.WhenAll(tasks);
        return results
            .Where(b => b is not null)
            .Cast<BackendInfo>()
            .OrderBy(b => b.Engine, StringComparer.OrdinalIgnoreCase)
            .ThenBy(b => b.Port)
            .ToList();
    }

    public async Task<BackendInfo?> FingerprintPortAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        var found = await FingerprintCoreAsync(host, port, timeout, ct);
        if (found is null) return null;

        // A legacy coordinator proxy (vram-proxy.py) mirrors real engines on extra ports
        // (e.g. 8082 -> Strata 18082, 11434 -> Ollama 11433). Counting the mirror as an engine
        // would list every model twice and route around the real backend, so skip it.
        if (await IsLegacyProxyPortAsync($"http://{host}:{port}", timeout, ct)) return null;
        return found;
    }

    /// <summary>True when the port belongs to the old Python VRAM proxy (it answers /_vram/status on every port).</summary>
    public async Task<bool> IsLegacyProxyPortAsync(string baseUrl, TimeSpan timeout, CancellationToken ct = default)
    {
        try
        {
            using var doc = await GetJsonAsync($"{baseUrl}/_vram/status", timeout, ct);
            return doc is not null &&
                   doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("listen", out _);
        }
        catch
        {
            return false;
        }
    }

    private async Task<BackendInfo?> FingerprintCoreAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        var baseUrl = $"http://{host}:{port}";

        // 1. /health (Strata + Solovix self-skip)
        try
        {
            using var healthDoc = await GetJsonAsync($"{baseUrl}/health", timeout, ct);
            if (healthDoc is not null && healthDoc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var svc = healthDoc.RootElement.TryGetProperty("service", out var sp)
                    ? (sp.GetString() ?? string.Empty).ToLowerInvariant()
                    : string.Empty;

                if (svc is "solovix" or "vram-proxy-unified")
                {
                    return null;
                }

                if (svc == "strata")
                {
                    var stub = new BackendInfo("strata", host, port, false, null, true, []);
                    var models = await _adapter.FetchModelsAsync(stub, TimeSpan.FromMilliseconds(Math.Max(timeout.TotalMilliseconds, 800)), ct);
                    return stub with { Models = models };
                }
            }
        }
        catch
        {
            // Ignore
        }

        // 2. /api/version (Ollama)
        try
        {
            using var verDoc = await GetJsonAsync($"{baseUrl}/api/version", timeout, ct);
            if (verDoc is not null && verDoc.RootElement.ValueKind == JsonValueKind.Object &&
                verDoc.RootElement.TryGetProperty("version", out _))
            {
                var stub = new BackendInfo("ollama", host, port, false, null, true, []);
                var models = await _adapter.FetchModelsAsync(stub, TimeSpan.FromMilliseconds(Math.Max(timeout.TotalMilliseconds, 800)), ct);
                return stub with { Models = models };
            }
        }
        catch
        {
            // Ignore
        }

        // 3. /v1/models (LM Studio, llama.cpp, vLLM, generic OpenAI)
        try
        {
            using var modelsDoc = await GetJsonAsync($"{baseUrl}/v1/models", timeout, ct);
            if (modelsDoc is null || modelsDoc.RootElement.ValueKind != JsonValueKind.Object ||
                !modelsDoc.RootElement.TryGetProperty("data", out var dataProp) ||
                dataProp.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var engine = "openai";
            foreach (var item in dataProp.EnumerateArray())
            {
                var ownedBy = item.TryGetProperty("owned_by", out var ob) ? (ob.GetString() ?? "").ToLowerInvariant() : "";
                if (ownedBy == "llamacpp") { engine = "llamacpp"; break; }
                if (ownedBy == "vllm") { engine = "vllm"; break; }
            }

            if (engine == "openai")
            {
                try
                {
                    using var lmDoc = await GetJsonAsync($"{baseUrl}/api/v0/models", timeout, ct);
                    if (lmDoc is not null && lmDoc.RootElement.TryGetProperty("data", out var lmData) && lmData.ValueKind == JsonValueKind.Array)
                    {
                        engine = "lmstudio";
                    }
                }
                catch { }
            }

            if (engine == "openai")
            {
                try
                {
                    using var propsDoc = await GetJsonAsync($"{baseUrl}/props", timeout, ct);
                    if (propsDoc is not null && propsDoc.RootElement.TryGetProperty("default_generation_settings", out _))
                    {
                        engine = "llamacpp";
                    }
                }
                catch { }
            }

            var stub = new BackendInfo(engine, host, port, false, null, true, []);
            var models = await _adapter.FetchModelsAsync(stub, TimeSpan.FromMilliseconds(Math.Max(timeout.TotalMilliseconds, 800)), ct);
            return stub with { Models = models };
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var resp = await _http.GetAsync(url, cts.Token);
        if (!resp.IsSuccessStatusCode) return null;
        var text = await resp.Content.ReadAsStringAsync(cts.Token);
        if (string.IsNullOrWhiteSpace(text)) return null;
        return JsonDocument.Parse(text);
    }
}
