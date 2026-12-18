using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Solovix.Core.Models;

namespace Solovix.Core.Engines;

public interface IEngineAdapter
{
    Task<List<ModelDescriptor>> FetchModelsAsync(BackendInfo backend, TimeSpan timeout, CancellationToken ct = default);
    Task<List<LoadedModelInfo>> ProbeLoadedModelsAsync(BackendInfo backend, TimeSpan timeout, CancellationToken ct = default);
    Task<bool> UnloadModelAsync(LoadedModelInfo loaded, TimeSpan timeout, CancellationToken ct = default);
    Task<ParkOutcome> ParkModelToRamAsync(LoadedModelInfo loaded, string keepAlive, TimeSpan timeout, CancellationToken ct = default);
}

public sealed class EngineAdapter : IEngineAdapter
{
    private readonly HttpClient _http;

    public EngineAdapter(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<List<ModelDescriptor>> FetchModelsAsync(BackendInfo backend, TimeSpan timeout, CancellationToken ct = default)
    {
        var byId = new Dictionary<string, ModelDescriptor>(StringComparer.OrdinalIgnoreCase);

        // 1. OpenAI /v1/models
        try
        {
            using var doc = await GetJsonAsync($"{backend.BaseUrl}/v1/models", timeout, ct);
            if (doc is not null && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var idProp))
                        continue;
                    var id = idProp.GetString()?.Trim();
                    if (string.IsNullOrEmpty(id)) continue;
                    var ownedBy = item.TryGetProperty("owned_by", out var ob) ? ob.GetString() ?? backend.Engine : backend.Engine;
                    var rawObj = JsonNode.Parse(item.GetRawText()) as JsonObject;
                    byId[id] = new ModelDescriptor(id, ownedBy, ModelTagging.EstimateModelSizeFromNameBytes(id), rawObj);
                }
            }
        }
        catch
        {
            // Ignore and try engine-specific endpoints
        }

        // 2. Ollama /api/tags enriches exact byte sizes
        if (string.Equals(backend.Engine, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = await GetJsonAsync($"{backend.BaseUrl}/api/tags", timeout, ct);
                if (doc is not null && doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in models.EnumerateArray())
                    {
                        var name = (m.TryGetProperty("name", out var n) ? n.GetString() : null)
                                ?? (m.TryGetProperty("model", out var mp) ? mp.GetString() : null);
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        long? sizeBytes = m.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var sv) ? sv : null;
                        if (byId.TryGetValue(name, out var existing))
                        {
                            byId[name] = existing with { SizeBytes = sizeBytes ?? existing.SizeBytes };
                        }
                        else
                        {
                            byId[name] = new ModelDescriptor(name, "ollama", sizeBytes);
                        }
                    }
                }
            }
            catch
            {
                // Ignore
            }
        }

        // 3. Strata /health fallback
        if (byId.Count == 0 && string.Equals(backend.Engine, "strata", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = await GetJsonAsync($"{backend.BaseUrl}/health", timeout, ct);
                if (doc is not null && doc.RootElement.TryGetProperty("model", out var mp))
                {
                    var id = mp.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(id))
                    {
                        byId[id] = new ModelDescriptor(id, "strata", ModelTagging.EstimateModelSizeFromNameBytes(id));
                    }
                }
            }
            catch
            {
                // Ignore
            }
        }

        return [.. byId.Values];
    }

    public async Task<List<LoadedModelInfo>> ProbeLoadedModelsAsync(BackendInfo backend, TimeSpan timeout, CancellationToken ct = default)
    {
        var engine = backend.Engine.ToLowerInvariant();
        if (engine == "strata")
        {
            try
            {
                using var doc = await GetJsonAsync($"{backend.BaseUrl}/health", timeout, ct);
                if (doc is not null &&
                    doc.RootElement.TryGetProperty("loaded", out var loadedProp) &&
                    loadedProp.ValueKind == JsonValueKind.True)
                {
                    var name = doc.RootElement.TryGetProperty("model", out var mp)
                        ? mp.GetString() ?? $"port-{backend.Port}"
                        : $"port-{backend.Port}";
                    var size = backend.Models.FirstOrDefault(m => m.Id == name)?.SizeBytes
                               ?? ModelTagging.EstimateModelSizeFromNameBytes(name);
                    return [new LoadedModelInfo(backend.Key, backend, name, ModelResidency.Vram, size, size)];
                }
            }
            catch
            {
                // Offline or unreachable
            }
            return [];
        }

        if (engine == "ollama")
        {
            var result = new List<LoadedModelInfo>();
            try
            {
                using var doc = await GetJsonAsync($"{backend.BaseUrl}/api/ps", timeout, ct);
                if (doc is not null && doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in models.EnumerateArray())
                    {
                        var raw = (m.TryGetProperty("name", out var n) ? n.GetString() : null)
                               ?? (m.TryGetProperty("model", out var mp) ? mp.GetString() : null);
                        raw = raw?.Trim();
                        if (string.IsNullOrEmpty(raw)) continue;

                        long? totalSize = m.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : null;
                        long? vramSize = m.TryGetProperty("size_vram", out var vsz) && vsz.TryGetInt64(out var vs) ? vs : null;

                        // Some Ollama versions report less than the file on disk for a loaded model
                        // (0.40: gemma4:12b, 7.5 GB, as 1.5 GB). A loaded model is never smaller than its file.
                        var diskSize = backend.Models.FirstOrDefault(x => string.Equals(x.Id, raw, StringComparison.OrdinalIgnoreCase))?.SizeBytes;
                        if (diskSize is long disk && (totalSize is null || totalSize < disk))
                        {
                            if (vramSize > 0 && vramSize >= totalSize) vramSize = disk;
                            totalSize = disk;
                        }

                        var residency = vramSize is null || vramSize > 0
                            ? ModelResidency.Vram
                            : ModelResidency.RamParked;

                        result.Add(new LoadedModelInfo(
                            TargetKey: ModelTagging.TargetKeyFor(backend, raw),
                            Backend: backend,
                            ModelName: raw,
                            Residency: residency,
                            SizeBytes: totalSize,
                            VramBytes: vramSize));
                    }
                }
            }
            catch
            {
                // Ignore
            }
            return result;
        }

        if (engine == "lmstudio")
        {
            var result = new List<LoadedModelInfo>();
            try
            {
                using var doc = await GetJsonAsync($"{backend.BaseUrl}/api/v0/models", timeout, ct);
                if (doc is not null && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in data.EnumerateArray())
                    {
                        var state = m.TryGetProperty("state", out var st) ? st.GetString() : null;
                        var id = m.TryGetProperty("id", out var ip) ? ip.GetString() : null;
                        if (string.Equals(state, "loaded", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(id))
                        {
                            var size = ModelTagging.EstimateModelSizeFromNameBytes(id);
                            result.Add(new LoadedModelInfo($"lmstudio:{backend.Port}:{id}", backend, id, ModelResidency.Vram, size, size));
                        }
                    }
                }
            }
            catch
            {
                // Ignore
            }
            return result;
        }

        return [];
    }

    public async Task<bool> UnloadModelAsync(LoadedModelInfo loaded, TimeSpan timeout, CancellationToken ct = default)
    {
        var engine = loaded.Backend.Engine.ToLowerInvariant();
        try
        {
            if (engine == "strata")
            {
                return await PostJsonAsync($"{loaded.Backend.BaseUrl}/unload?wait=30", new JsonObject(), timeout, ct);
            }

            if (engine == "ollama")
            {
                return await PostJsonAsync(
                    $"{loaded.Backend.BaseUrl}/api/generate",
                    new JsonObject { ["model"] = loaded.ModelName, ["prompt"] = "", ["keep_alive"] = 0, ["stream"] = false },
                    timeout,
                    ct);
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    public async Task<ParkOutcome> ParkModelToRamAsync(LoadedModelInfo loaded, string keepAlive, TimeSpan timeout, CancellationToken ct = default)
    {
        var engine = loaded.Backend.Engine.ToLowerInvariant();
        if (engine == "ollama")
        {
            try
            {
                // Reload the model with num_gpu=0 so Ollama keeps weights warm in System RAM with 0 VRAM.
                var ok = await PostJsonAsync(
                    $"{loaded.Backend.BaseUrl}/api/generate",
                    new JsonObject
                    {
                        ["model"] = loaded.ModelName,
                        ["prompt"] = "",
                        ["keep_alive"] = string.IsNullOrWhiteSpace(keepAlive) ? "30m" : keepAlive,
                        ["stream"] = false,
                        ["options"] = new JsonObject { ["num_gpu"] = 0 }
                    },
                    timeout,
                    ct);

                if (ok)
                {
                    return ParkOutcome.ParkedInRam;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // A big model read into RAM can take longer than the request may wait.
            }

            // Ollama may have finished parking anyway: unloading it then would drop a model that is already in RAM.
            var now = await ProbeLoadedModelsAsync(loaded.Backend, TimeSpan.FromSeconds(2), ct);
            if (now.Any(m => m.Residency == ModelResidency.RamParked && string.Equals(m.ModelName, loaded.ModelName, StringComparison.OrdinalIgnoreCase)))
            {
                return ParkOutcome.ParkedInRam;
            }

            var unloaded = await UnloadModelAsync(loaded, timeout, ct);
            return unloaded ? ParkOutcome.FellBackToUnload : ParkOutcome.Failed;
        }

        // Strata and other engines have no native RAM-park endpoint -> fall back to full unload.
        var fallbackOk = await UnloadModelAsync(loaded, timeout, ct);
        return fallbackOk ? ParkOutcome.FellBackToUnload : ParkOutcome.Failed;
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

    private async Task<bool> PostJsonAsync(string url, JsonObject payload, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(url, content, cts.Token);
        return resp.IsSuccessStatusCode;
    }
}
