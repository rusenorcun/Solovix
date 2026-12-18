using System.Text;
using System.Text.Json.Nodes;
using Solovix.Core.Engines;
using Solovix.Core.Models;

namespace Solovix.Core.Control;

/// <summary>Result of a model action; Code is set when it failed ("not_found", "upstream_error", ...).</summary>
public sealed record ModelActionResult(bool Ok, string Message, string? Code = null, IReadOnlyList<string>? Models = null);

/// <summary>load / unload / park by the model id a user types (tagged "name (engine)" or raw).</summary>
public sealed class ModelOperations
{
    private readonly SolovixRuntime _rt;
    private readonly HttpClient _http;

    public ModelOperations(SolovixRuntime runtime, HttpClient? http = null)
    {
        _rt = runtime;
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<IReadOnlyList<LoadedModelInfo>> GetLoadedAsync(CancellationToken ct = default)
    {
        var backends = await _rt.Registry.GetBackendsAsync(ct: ct);
        return await _rt.Coordinator.GetAllLoadedModelsAsync(backends, ct);
    }

    public static bool Matches(LoadedModelInfo m, string requested)
    {
        var wanted = requested.Trim();
        if (string.Equals(m.ModelName, wanted, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.TargetKey, wanted, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ModelTagging.FormatModelId(m.ModelName, m.Backend.Engine), wanted, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var (raw, hint) = ModelTagging.ParseModelId(wanted);
        if (!string.Equals(raw, m.ModelName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ModelTagging.NormalizeOllamaModel(raw), ModelTagging.NormalizeOllamaModel(m.ModelName), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return hint is null || string.Equals(hint, m.Backend.Engine, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ModelActionResult> UnloadAsync(string model, CancellationToken ct = default)
    {
        var loaded = await GetLoadedAsync(ct);
        var targets = loaded.Where(m => Matches(m, model)).ToList();
        if (targets.Count == 0)
        {
            var known = await _rt.Registry.ResolveAsync(model, ct);
            return known is null
                ? new ModelActionResult(false, $"Model '{model}' not found.", "not_found")
                : new ModelActionResult(true, $"Model '{model}' is not loaded.", Models: []);
        }
        return await UnloadManyAsync(targets, ct);
    }

    public async Task<ModelActionResult> UnloadAllAsync(CancellationToken ct = default)
        => await UnloadManyAsync(await GetLoadedAsync(ct), ct);

    private async Task<ModelActionResult> UnloadManyAsync(IReadOnlyList<LoadedModelInfo> targets, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(5, _rt.Settings.Current.UnloadTimeoutSec));
        var done = new List<string>();
        var failed = new List<string>();
        foreach (var m in targets)
        {
            var ok = await _rt.Adapter.UnloadModelAsync(m, timeout, ct);
            (ok ? done : failed).Add(m.ModelName);
            Log(ok ? "model_unloaded" : "model_unload_failed", m.Backend.Engine, m.ModelName, ok ? "Unloaded via control API." : "Unload via control API failed.");
        }
        return failed.Count == 0
            ? new ModelActionResult(true, done.Count == 0 ? "Nothing was loaded." : $"Unloaded: {string.Join(", ", done)}", Models: done)
            : new ModelActionResult(false, $"Could not unload: {string.Join(", ", failed)}", "upstream_error", done);
    }

    public async Task<ModelActionResult> ParkAsync(string model, CancellationToken ct = default)
    {
        var loaded = await GetLoadedAsync(ct);
        var target = loaded.FirstOrDefault(m => Matches(m, model));
        if (target is null)
        {
            return new ModelActionResult(false, $"Model '{model}' is not loaded.", "not_found");
        }
        // Reading a big model into RAM takes a while; with too short a wait the park fell back to a full unload.
        var settings = _rt.Settings.Current;
        var outcome = await _rt.Adapter.ParkModelToRamAsync(target, settings.OllamaParkKeepAlive, TimeSpan.FromSeconds(Math.Max(120, settings.UnloadTimeoutSec)), ct);
        Log("model_parked", target.Backend.Engine, target.ModelName, $"Park via control API: {outcome}.");
        return outcome switch
        {
            ParkOutcome.ParkedInRam => new ModelActionResult(true, $"Parked {target.ModelName} in RAM.", Models: [target.ModelName]),
            ParkOutcome.FellBackToUnload => new ModelActionResult(true, $"{target.Backend.Engine} cannot park; {target.ModelName} was unloaded.", Models: [target.ModelName]),
            _ => new ModelActionResult(false, $"Could not park {target.ModelName}.", "upstream_error")
        };
    }

    /// <summary>Queues like an inference request, frees VRAM per policy, then asks the engine to load the model.</summary>
    public async Task<ModelActionResult> LoadAsync(string model, CancellationToken ct = default)
    {
        var resolved = await _rt.Registry.ResolveAsync(model, ct);
        if (resolved is null) return new ModelActionResult(false, $"Model '{model}' not found.", "not_found");
        var (backend, raw, size) = resolved.Value;
        var settings = _rt.Settings.Current;
        if (_rt.GamingMode.IsEnabled) return new ModelActionResult(false, "Gaming Mode is on.", "gaming_mode_active");

        var targetKey = ModelTagging.TargetKeyFor(backend, raw);
        var reqId = _rt.Coordinator.NextId();
        var ticket = await _rt.Coordinator.AcquireAsync(reqId, "load", targetKey, backend.Engine, raw, size, "/control/load", "control", ct);
        ServiceLease? lease = null;
        try
        {
            var manual = backend.ManualConfigId is null ? null : settings.ManualEngines.FirstOrDefault(m => m.Id == backend.ManualConfigId);
            // Free VRAM first: an engine that starts here (Strata) loads its model as it starts.
            var backends = await _rt.Registry.GetBackendsAsync(ct: ct);
            var prep = await _rt.Coordinator.EnsureTargetMemoryReadyAsync(backends, targetKey, backend.Engine, raw, size, reqId, ct);
            if (!prep.Success) return new ModelActionResult(false, prep.ErrorMessage ?? "Not enough memory.", "memory_guard");
            lease = await _rt.ServiceManager.EnsureEngineRunningAsync(backend, manual, ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, settings.UpstreamTimeoutSec)));
            HttpResponseMessage resp;
            if (string.Equals(backend.Engine, "ollama", StringComparison.OrdinalIgnoreCase))
            {
                resp = await PostJsonAsync($"{backend.BaseUrl}/api/generate", new JsonObject { ["model"] = raw, ["keep_alive"] = settings.OllamaParkKeepAlive }, cts.Token);
            }
            else if (string.Equals(backend.Engine, "strata", StringComparison.OrdinalIgnoreCase))
            {
                resp = await PostJsonAsync($"{backend.BaseUrl}/load", new JsonObject { ["model"] = raw }, cts.Token);
            }
            else
            {
                resp = await PostJsonAsync($"{backend.BaseUrl}/v1/chat/completions", new JsonObject
                {
                    ["model"] = raw,
                    ["max_tokens"] = 1,
                    ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "." })
                }, cts.Token);
            }

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    return new ModelActionResult(false, $"{backend.Engine} answered HTTP {(int)resp.StatusCode}.", "upstream_error");
                }
            }
            Log("model_loaded", backend.Engine, raw, $"[#{reqId}] Loaded via control API.");
            return new ModelActionResult(true, $"Loaded {raw} on {backend.Engine}:{backend.Port}.", Models: [raw]);
        }
        catch (HttpRequestException ex)
        {
            return new ModelActionResult(false, $"{backend.Engine} did not answer: {ex.Message}", "upstream_error");
        }
        finally
        {
            if (lease is not null)
            {
                try { await _rt.ServiceManager.ReleaseEngineUsageAsync(lease); } catch { }
            }
            _rt.Coordinator.Release(ticket);
        }
    }

    private Task<HttpResponseMessage> PostJsonAsync(string url, JsonObject body, CancellationToken ct)
        => _http.PostAsync(url, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);

    private void Log(string evt, string engine, string model, string details)
    {
        var snap = _rt.Memory.GetSnapshot();
        _rt.Logs.LogLifecycle(LifecycleLogEntry.Now(snap, "model", evt, details, engine: engine, model: model));
    }
}
