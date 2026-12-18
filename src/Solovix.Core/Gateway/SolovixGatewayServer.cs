using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Solovix.Core.Engines;
using Solovix.Core.Gaming;
using Solovix.Core.Logging;
using Solovix.Core.Memory;
using Solovix.Core.Models;
using Solovix.Core.Scheduling;

namespace Solovix.Core.Gateway;

public sealed record PinnedListenerStatus(int Port, string Target, bool Listening, string? Error);

public sealed class SolovixGatewayServer : IAsyncDisposable
{
    public static readonly string Version =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    private static readonly HashSet<string> InferencePaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/v1/chat/completions",
        "/v1/completions",
        "/completion",
        "/v1/messages",
        "/v1/responses",
        "/v1/embeddings",
        "/v1/images/generations",
        "/api/chat",
        "/api/generate",
        "/api/embed",
        "/api/embeddings"
    };

    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "connection", "keep-alive", "proxy-authenticate", "proxy-authorization",
        "te", "trailers", "transfer-encoding", "upgrade", "host"
    };

    private readonly SettingsStore _settingsStore;
    private readonly EngineRegistry _registry;
    private readonly RequestCoordinator _coordinator;
    private readonly IEngineServiceManager _serviceManager;
    private readonly GamingModeService _gamingMode;
    private readonly IMemoryMonitor _memory;
    private readonly LogStore _logs;
    private readonly HttpClient _upstreamHttp;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private WebApplication? _app;
    private readonly List<WebApplication> _pinnedApps = [];
    private List<PinnedListenerStatus> _pinnedStatuses = [];

    /// <summary>Which pinned ports are listening, and why the others are not.</summary>
    public IReadOnlyList<PinnedListenerStatus> PinnedStatuses => _pinnedStatuses;

    public bool IsRunning => _app is not null;
    public int BoundPort { get; private set; }
    public string BoundHost { get; private set; } = "127.0.0.1";

    public event Action<bool>? RunningChanged;

    public SolovixGatewayServer(
        SettingsStore settingsStore,
        EngineRegistry registry,
        RequestCoordinator coordinator,
        IEngineServiceManager serviceManager,
        GamingModeService gamingMode,
        IMemoryMonitor memory,
        LogStore logs,
        HttpClient? upstreamHttp = null)
    {
        _settingsStore = settingsStore;
        _registry = registry;
        _coordinator = coordinator;
        _serviceManager = serviceManager;
        _gamingMode = gamingMode;
        _memory = memory;
        _logs = logs;
        _upstreamHttp = upstreamHttp ?? new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.None
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task StartAsync(CancellationToken ct = default, int? portOverride = null)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (_app is not null) return;

            var settings = _settingsStore.Current;
            var listenPort = portOverride ?? settings.Port;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();

            var ip = IPAddress.TryParse(settings.Host, out var parsedIp)
                ? parsedIp
                : IPAddress.Loopback;

            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Limits.MaxRequestBodySize = 256 * 1024 * 1024;
                k.Listen(ip, listenPort);
            });

            var app = builder.Build();
            app.Run(HandleHttpAsync);
            await app.StartAsync(ct);

            _app = app;
            BoundHost = settings.Host;

            var addresses = app.Services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses;
            var firstAddr = addresses?.FirstOrDefault() ?? app.Urls.FirstOrDefault();
            if (firstAddr is not null && Uri.TryCreate(firstAddr, UriKind.Absolute, out var uri))
            {
                BoundPort = uri.Port;
            }
            else
            {
                BoundPort = listenPort;
            }

            await StartPinnedListenersAsync(settings, ip, ct);
            RunningChanged?.Invoke(true);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (_app is null) return;
            foreach (var pinned in _pinnedApps)
            {
                try { await pinned.StopAsync(ct); await pinned.DisposeAsync(); } catch { }
            }
            _pinnedApps.Clear();
            _pinnedStatuses = [];
            await _app.StopAsync(ct);
            await _app.DisposeAsync();
            _app = null;
            BoundPort = 0;
            RunningChanged?.Invoke(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task RestartAsync(CancellationToken ct = default)
    {
        await StopAsync(ct);
        await StartAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    /// <summary>
    /// Each pinned port is its own small server, so one busy port (say, a real Ollama still on 11434)
    /// only disables that port and never stops the gateway from starting.
    /// </summary>
    private async Task StartPinnedListenersAsync(AppSettings settings, IPAddress ip, CancellationToken ct)
    {
        var statuses = new List<PinnedListenerStatus>();
        foreach (var pin in settings.PinnedListeners.Where(p => p.Enabled))
        {
            var cfg = pin.Clone();
            WebApplication? app = null;
            try
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(k =>
                {
                    k.Limits.MaxRequestBodySize = 256 * 1024 * 1024;
                    k.Listen(ip, cfg.Port);
                });
                app = builder.Build();
                app.Run(ctx => HandleHttpCoreAsync(ctx, cfg));
                await app.StartAsync(ct);
                _pinnedApps.Add(app);
                statuses.Add(new PinnedListenerStatus(cfg.Port, cfg.TargetBaseUrl, true, null));
            }
            catch (Exception ex)
            {
                if (app is not null) { try { await app.DisposeAsync(); } catch { } }
                var why = $"{ex.Message} {PortOwnerLookup.Describe(cfg.Port)}";
                statuses.Add(new PinnedListenerStatus(cfg.Port, cfg.TargetBaseUrl, false, why));
                var snap = _memory.GetSnapshot();
                _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "system", "pinned_listener_failed", $"Pinned port {cfg.Port} -> {cfg.TargetBaseUrl} could not start: {why}"));
            }
        }
        _pinnedStatuses = statuses;
    }

    private Task HandleHttpAsync(HttpContext ctx) => HandleHttpCoreAsync(ctx, pin: null);

    private async Task HandleHttpCoreAsync(HttpContext ctx, PinnedListenerConfig? pin)
    {
        var method = ctx.Request.Method.ToUpperInvariant();
        var cleanPath = ctx.Request.Path.Value ?? "/";

        // Browsers send Origin; a page from another site must not be able to drive local models.
        var origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin))
        {
            if (!IsOriginAllowed(origin, _settingsStore.Current.AllowedOrigins))
            {
                await WriteErrorAsync(ctx, 403, $"Origin '{origin}' is not allowed. Add it to AllowedOrigins in Solovix settings.", "origin_not_allowed");
                return;
            }
            ctx.Response.Headers["Access-Control-Allow-Origin"] = origin;
            ctx.Response.Headers["Vary"] = "Origin";
        }

        if (method == "OPTIONS")
        {
            ctx.Response.StatusCode = 204;
            ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
            ctx.Response.Headers["Access-Control-Allow-Headers"] = "*";
            return;
        }

        if (pin is not null)
        {
            // Inference (and Strata's explicit /load) is queued and gets VRAM prepared; the rest
            // (health, status, /unload, /api/ps, model lists) goes straight to the engine.
            var queued = method == "POST" &&
                         (InferencePaths.Contains(cleanPath) || cleanPath.Equals("/load", StringComparison.OrdinalIgnoreCase));
            if (queued)
            {
                await HandleInferenceAsync(ctx, cleanPath, pin);
            }
            else
            {
                await PassthroughAsync(ctx, pin.TargetBaseUrl);
            }
            return;
        }

        if (method == "POST" && cleanPath.Equals("/rescan", StringComparison.OrdinalIgnoreCase))
        {
            var found = await _registry.RescanAsync(ctx.RequestAborted);
            await WriteJsonAsync(ctx, 200, new JsonObject
            {
                ["status"] = "ok",
                ["backends"] = Array(found, b => new JsonObject
                {
                    ["engine"] = b.Engine,
                    ["host"] = b.Host,
                    ["port"] = b.Port,
                    ["online"] = b.IsOnline,
                    ["manual"] = b.IsManual,
                    ["models"] = b.Models.Count
                })
            });
            return;
        }

        if (method == "GET")
        {
            if (cleanPath is "/v1/models" or "/models")
            {
                var models = await _registry.ListModelsAsync(ct: ctx.RequestAborted);
                await WriteJsonAsync(ctx, 200, new JsonObject
                {
                    ["object"] = "list",
                    ["data"] = Array(models, ModelJson)
                });
                return;
            }

            if (cleanPath.StartsWith("/v1/models/", StringComparison.OrdinalIgnoreCase) ||
                cleanPath.StartsWith("/models/", StringComparison.OrdinalIgnoreCase))
            {
                var prefix = cleanPath.StartsWith("/v1/models/", StringComparison.OrdinalIgnoreCase) ? "/v1/models/" : "/models/";
                var wanted = WebUtility.UrlDecode(cleanPath[prefix.Length..]).Trim();
                var models = await _registry.ListModelsAsync(ct: ctx.RequestAborted);
                var match = models.FirstOrDefault(m => string.Equals(m.DisplayId, wanted, StringComparison.Ordinal));
                if (match is not null)
                {
                    await WriteJsonAsync(ctx, 200, ModelJson(match));
                    return;
                }
                await WriteErrorAsync(ctx, 404, $"Model not found: {wanted}", "invalid_request_error");
                return;
            }

            if (cleanPath is "/health" or "/")
            {
                var models = await _registry.ListModelsAsync(ct: ctx.RequestAborted);
                await WriteJsonAsync(ctx, 200, new JsonObject
                {
                    ["status"] = "ok",
                    ["service"] = "solovix",
                    ["version"] = Version,
                    ["gaming_mode"] = _gamingMode.IsEnabled,
                    ["models"] = Array(models, m => JsonValue.Create(m.DisplayId))
                });
                return;
            }

            if (cleanPath is "/status" or "/_vram/status")
            {
                var backends = await _registry.GetBackendsAsync(ct: ctx.RequestAborted);
                var coordSnap = _coordinator.GetSnapshot();
                var loaded = await _coordinator.GetAllLoadedModelsAsync(backends, ctx.RequestAborted);
                var mem = _memory.GetSnapshot();
                var settings = _settingsStore.Current;

                var active = coordSnap.Active;
                await WriteJsonAsync(ctx, 200, new JsonObject
                {
                    ["status"] = "ok",
                    ["service"] = "solovix",
                    ["version"] = Version,
                    ["gaming_mode"] = _gamingMode.IsEnabled,
                    ["queue_policy"] = settings.QueuePolicy.ToString(),
                    ["eviction_policy"] = settings.EvictionPolicy.ToString(),
                    ["safe_parking"] = settings.SafeParkingEnabled,
                    ["memory"] = new JsonObject
                    {
                        ["TotalRamBytes"] = mem.TotalRamBytes,
                        ["AvailableRamBytes"] = mem.AvailableRamBytes,
                        ["TotalVramBytes"] = mem.TotalVramBytes,
                        ["AvailableVramBytes"] = mem.AvailableVramBytes,
                        ["UsedVramBytes"] = mem.UsedVramBytes,
                        ["GpuName"] = mem.GpuName,
                        ["HasGpu"] = mem.HasGpu,
                        ["SampledAt"] = mem.SampledAt
                    },
                    ["active"] = active is null ? null : new JsonObject
                    {
                        ["req_id"] = active.ReqId,
                        ["target"] = active.TargetKey,
                        ["model"] = active.ModelName,
                        ["engine"] = active.Engine,
                        ["client"] = active.Client,
                        ["prioritized"] = active.WasPrioritized
                    },
                    ["queue_length"] = coordSnap.Queue.Count,
                    ["queue"] = Array(coordSnap.Queue, q => new JsonObject
                    {
                        ["req_id"] = q.ReqId,
                        ["target"] = q.TargetKey,
                        ["model"] = q.ModelName,
                        ["engine"] = q.Engine,
                        ["client"] = q.Client,
                        ["skip_count"] = q.SkipCount
                    }),
                    ["loaded_models"] = Array(loaded, m => new JsonObject
                    {
                        ["target_key"] = m.TargetKey,
                        ["engine"] = m.Backend.Engine,
                        ["port"] = m.Backend.Port,
                        ["model"] = m.ModelName,
                        ["residency"] = m.Residency.ToString(),
                        ["size_bytes"] = m.SizeBytes,
                        ["vram_bytes"] = m.VramBytes
                    }),
                    ["backends"] = Array(backends, b => new JsonObject
                    {
                        ["engine"] = b.Engine,
                        ["host"] = b.Host,
                        ["port"] = b.Port,
                        ["online"] = b.IsOnline,
                        ["manual"] = b.IsManual,
                        ["models"] = Array(b.Models, m => JsonValue.Create(m.Id))
                    })
                });
                return;
            }
        }

        if (method != "POST" || !InferencePaths.Contains(cleanPath))
        {
            await WriteErrorAsync(ctx, 404, $"Unsupported endpoint: {method} {cleanPath}", "invalid_request_error");
            return;
        }

        await HandleInferenceAsync(ctx, cleanPath);
    }

    private async Task HandleInferenceAsync(HttpContext ctx, string cleanPath, PinnedListenerConfig? pin = null)
    {
        var reqId = _coordinator.NextId();
        var sw = Stopwatch.StartNew();
        var clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
        var clientApp = ExtractClientApp(ctx.Request.Headers.UserAgent.ToString());
        var settings = _settingsStore.Current;
        var logPath = pin is null ? cleanPath : $":{pin.Port}{cleanPath}";
        string requestedModel = string.Empty;
        string requestSummary = string.Empty;
        QueueTicket? ticket = null;
        long queueWaitMs = 0;

        // One request-log line; the fields known so far are filled in here.
        void Log(int status, string outcome, string? error, string? model = null, string? engine = null, string? path = null, string? requested = null)
            => LogReq(reqId, clientIp, clientApp, path ?? logPath, requested ?? requestedModel, model, engine, requestSummary,
                settings.QueuePolicy, ticket?.WasPrioritized ?? false, queueWaitMs, sw.ElapsedMilliseconds, status, outcome, error);

        // An error answer before anything was sent upstream, and its log line.
        async Task RejectAsync(int status, string message, string errorType, string outcome, string? error = null, string? path = null, string? requested = null)
        {
            await WriteErrorAsync(ctx, status, message, errorType);
            Log(status, outcome, error ?? message, path: path, requested: requested);
        }

        byte[] bodyBytes;
        using (var ms = new MemoryStream())
        {
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            bodyBytes = ms.ToArray();
        }

        JsonObject? payloadObj = null;

        if (bodyBytes.Length > 0)
        {
            try
            {
                payloadObj = JsonNode.Parse(bodyBytes) as JsonObject;
            }
            catch
            {
                await RejectAsync(400, "Request body must be valid JSON", "invalid_request_error", "invalid_json", path: cleanPath);
                return;
            }
        }

        var modelNode = payloadObj?["model"];
        if (modelNode is not null)
        {
            if (modelNode is not JsonValue mv || !mv.TryGetValue<string>(out var modelText))
            {
                await RejectAsync(400, "'model' must be a string", "invalid_request_error", "invalid_model", path: cleanPath, requested: modelNode.ToJsonString());
                return;
            }
            requestedModel = modelText.Trim();
        }
        requestSummary = BuildRequestSummary(payloadObj, settings.LogPromptPreview);

        // Gaming mode: reject before the queue
        if (_gamingMode.IsEnabled)
        {
            await RejectAsync(503, "Solovix Gaming Mode is active; all inference requests are rejected.", "gaming_mode_active", "rejected_gaming_mode", path: cleanPath);
            return;
        }

        BackendInfo backend;
        string rawModel;
        long? modelSizeBytes;

        if (pin is not null)
        {
            var pinned = await ResolvePinnedAsync(pin, requestedModel, ctx.RequestAborted);
            if (pinned is null)
            {
                await RejectAsync(503, $"Engine behind pinned port {pin.Port} ({pin.TargetBaseUrl}) is not available.", "engine_unavailable", "pinned_target_unavailable");
                return;
            }
            (backend, rawModel, modelSizeBytes) = pinned.Value;
            // The body goes to the engine untouched: a client may send a name the engine ignores
            // (Claude Code sends Claude model names to a single-model Strata server).
        }
        else
        {
            if (payloadObj is null || string.IsNullOrEmpty(requestedModel))
            {
                await RejectAsync(400, "Missing 'model' field in request body", "invalid_request_error", "missing_model", error: "Missing 'model' field", requested: "");
                return;
            }

            // Model -> engine
            var resolved = await _registry.ResolveAsync(requestedModel, ctx.RequestAborted);
            if (resolved is null)
            {
                await RejectAsync(404, $"Model '{requestedModel}' not found on any discovered local engine.", "invalid_request_error", "model_not_found");
                return;
            }

            (backend, rawModel, modelSizeBytes) = resolved.Value;
            if (!string.Equals(rawModel, requestedModel, StringComparison.Ordinal))
            {
                payloadObj["model"] = rawModel;
                bodyBytes = Encoding.UTF8.GetBytes(payloadObj.ToJsonString());
            }
        }

        // An Ollama "unload" (keep_alive 0, nothing to generate) frees VRAM. Queuing it would make
        // Solovix evict every other model to "load" this one, the opposite of what was asked.
        if (IsOllamaUnloadOnly(cleanPath, payloadObj))
        {
            try
            {
                var status = await ForwardBufferedAsync(ctx, backend.BaseUrl, bodyBytes, settings.UpstreamTimeoutSec);
                Log(status, "unload_passthrough", null, rawModel, backend.Engine);
            }
            catch (Exception ex) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                if (!ctx.Response.HasStarted) await WriteErrorAsync(ctx, 502, $"Upstream error ({backend.BaseUrl}): {ex.Message}", "upstream_error");
                Log(502, "upstream_error", ex.Message, rawModel, backend.Engine);
            }
            return;
        }

        var targetKey = ModelTagging.TargetKeyFor(backend, rawModel);
        var manualCfg = backend.ManualConfigId is not null
            ? settings.ManualEngines.FirstOrDefault(m => m.Id == backend.ManualConfigId)
            : null;

        // Wait for a slot (queue policy, skip limit)
        ServiceLease? serviceLease = null;
        CancellationTokenSource? upstreamCts = null;

        try
        {
            ticket = await _coordinator.AcquireAsync(
                reqId: reqId,
                action: "infer",
                targetKey: targetKey,
                engine: backend.Engine,
                modelName: rawModel,
                estimatedSizeBytes: modelSizeBytes,
                path: ctx.Request.Path + ctx.Request.QueryString,
                client: clientIp,
                ct: ctx.RequestAborted);

            queueWaitMs = ticket.StartedAtUtc.HasValue
                ? (long)Math.Max(0, (ticket.StartedAtUtc.Value - ticket.EnqueuedAtUtc).TotalMilliseconds)
                : 0;

            // Make room in VRAM (park or unload others) before starting an offline engine:
            // Strata loads its model as it starts, so the GPU has to be free by then.
            var currentBackends = await _registry.GetBackendsAsync(ct: ctx.RequestAborted);
            var wasAlreadyLoaded = (await _coordinator.GetAllLoadedModelsAsync(currentBackends, ctx.RequestAborted))
                .Any(m => string.Equals(m.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase) && m.Residency == ModelResidency.Vram);

            var prep = await _coordinator.EnsureTargetMemoryReadyAsync(
                currentBackends,
                targetKey,
                backend.Engine,
                rawModel,
                modelSizeBytes,
                reqId,
                ctx.RequestAborted);

            if (!prep.Success)
            {
                await WriteErrorAsync(ctx, prep.HttpStatus, prep.ErrorMessage ?? "VRAM/RAM preparation failed.", "memory_guard");
                Log(prep.HttpStatus, "blocked_memory", prep.ErrorMessage, rawModel, backend.Engine);
                return;
            }

            // Start the engine if it is offline and allowed
            serviceLease = await _serviceManager.EnsureEngineRunningAsync(backend, manualCfg, ctx.RequestAborted);
            if (!backend.IsOnline)
            {
                backend = await _registry.RefreshBackendModelsAsync(backend, ctx.RequestAborted) ?? backend;
            }

            // Forward and stream the answer
            var targetUri = $"{backend.BaseUrl}{ctx.Request.Path}{ctx.Request.QueryString}";
            using var upstreamReq = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), targetUri);
            upstreamReq.Content = new ByteArrayContent(bodyBytes);

            CopyRequestHeaders(ctx, upstreamReq);

            if (upstreamReq.Content.Headers.ContentType is null)
            {
                upstreamReq.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            }

            upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            upstreamCts.CancelAfter(TimeSpan.FromSeconds(settings.UpstreamTimeoutSec));

            using var upstreamResp = await _upstreamHttp.SendAsync(
                upstreamReq,
                HttpCompletionOption.ResponseHeadersRead,
                upstreamCts.Token);

            var statusCode = await CopyResponseAsync(ctx, upstreamResp, upstreamCts.Token);

            if (!wasAlreadyLoaded && statusCode is >= 200 and < 300)
            {
                var snap = _memory.GetSnapshot(forceFresh: true);
                _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "model", "model_loaded", $"[#{reqId}] Loaded '{rawModel}' on {backend.Engine}:{backend.Port}.", engine: backend.Engine, model: rawModel, residency: "VRAM"));
            }

            var outcome = statusCode is >= 200 and < 300 ? "success" : $"upstream_http_{statusCode}";
            Log(statusCode, outcome, null, rawModel, backend.Engine);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            Log(499, "client_cancelled", "Client disconnected", rawModel, backend.Engine);
        }
        catch (OperationCanceledException) when (upstreamCts?.IsCancellationRequested == true)
        {
            var msg = $"Upstream {backend.BaseUrl} did not finish within {settings.UpstreamTimeoutSec:0} s.";
            if (!ctx.Response.HasStarted)
            {
                await WriteErrorAsync(ctx, 504, msg, "upstream_timeout");
            }
            Log(504, "upstream_timeout", msg, rawModel, backend.Engine);
        }
        catch (Exception ex)
        {
            if (!ctx.Response.HasStarted)
            {
                await WriteErrorAsync(ctx, 502, $"Upstream error ({backend.BaseUrl}): {ex.Message}", "upstream_error");
            }
            Log(502, "upstream_error", ex.Message, rawModel, backend.Engine);
        }
        finally
        {
            upstreamCts?.Dispose();
            if (serviceLease is not null)
            {
                try { await _serviceManager.ReleaseEngineUsageAsync(serviceLease); } catch { }
            }
            if (ticket is not null)
            {
                _coordinator.Release(ticket);
            }
        }
    }

    /// <summary>
    /// Finds the engine behind a pinned port. Single-model engines (a Strata server) are keyed by
    /// their own model whatever name the client sent; multi-model engines (Ollama) by the requested model.
    /// </summary>
    private async Task<(BackendInfo Backend, string RawModel, long? SizeBytes)?> ResolvePinnedAsync(
        PinnedListenerConfig pin, string requestedModel, CancellationToken ct)
    {
        static BackendInfo? Find(IReadOnlyList<BackendInfo> list, PinnedListenerConfig p) =>
            list.FirstOrDefault(b => b.Port == p.TargetPort &&
                                     (string.Equals(b.Host, p.TargetHost, StringComparison.OrdinalIgnoreCase) ||
                                      (IsLoopbackHost(b.Host) && IsLoopbackHost(p.TargetHost))));

        var backend = Find(await _registry.GetBackendsAsync(ct: ct), pin)
                      ?? Find(await _registry.GetBackendsAsync(force: true, ct: ct), pin);
        if (backend is null) return null;

        var (raw, _) = ModelTagging.ParseModelId(requestedModel);
        var singleModel = backend.Models.Count == 1 && !string.Equals(backend.Engine, "ollama", StringComparison.OrdinalIgnoreCase);
        if (singleModel || string.IsNullOrWhiteSpace(raw))
        {
            var only = backend.Models.FirstOrDefault();
            var name = only?.Id ?? (string.IsNullOrWhiteSpace(raw) ? $"port-{backend.Port}" : raw);
            return (backend, name, only?.SizeBytes ?? ModelTagging.EstimateModelSizeFromNameBytes(name));
        }

        var match = backend.Models.FirstOrDefault(m => string.Equals(m.Id, raw, StringComparison.OrdinalIgnoreCase));
        return (backend, match?.Id ?? raw, match?.SizeBytes ?? ModelTagging.EstimateModelSizeFromNameBytes(raw));
    }

    private static bool IsLoopbackHost(string host)
        => host is "127.0.0.1" or "localhost" or "::1" or "[::1]";

    /// <summary>Ollama's documented way to unload: /api/generate or /api/chat with keep_alive 0 and nothing to generate.</summary>
    public static bool IsOllamaUnloadOnly(string path, JsonObject? payload)
    {
        if (payload is null) return false;
        var isGenerate = path.Equals("/api/generate", StringComparison.OrdinalIgnoreCase);
        var isChat = path.Equals("/api/chat", StringComparison.OrdinalIgnoreCase);
        if (!isGenerate && !isChat) return false;

        var keepAlive = payload["keep_alive"];
        var zero = keepAlive switch
        {
            JsonValue v when v.TryGetValue<double>(out var d) => d == 0,
            JsonValue v when v.TryGetValue<string>(out var t) => t.Trim() is "0" or "0s" or "0m" or "0h",
            _ => false
        };
        if (!zero) return false;

        if (isGenerate)
        {
            var prompt = payload["prompt"];
            return prompt is null || (prompt is JsonValue pv && pv.TryGetValue<string>(out var ps) && string.IsNullOrEmpty(ps));
        }
        return payload["messages"] is null || payload["messages"] is JsonArray { Count: 0 };
    }

    private static readonly HashSet<string> RequestHeadersNotForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length", "Origin"
    };

    private static void CopyRequestHeaders(HttpContext ctx, HttpRequestMessage upstreamReq)
    {
        foreach (var header in ctx.Request.Headers)
        {
            if (HopByHopHeaders.Contains(header.Key) || RequestHeadersNotForwarded.Contains(header.Key)) continue;
            if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
            {
                upstreamReq.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
            else
            {
                upstreamReq.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }
    }

    private static async Task<int> CopyResponseAsync(HttpContext ctx, HttpResponseMessage upstreamResp, CancellationToken ct)
    {
        var statusCode = (int)upstreamResp.StatusCode;
        ctx.Response.StatusCode = statusCode;
        foreach (var h in upstreamResp.Headers.Concat(upstreamResp.Content.Headers))
        {
            // CORS is decided by Solovix, never by the engine behind it.
            if (HopByHopHeaders.Contains(h.Key) || h.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase)) continue;
            ctx.Response.Headers[h.Key] = h.Value.ToArray();
        }

        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await using var upstreamStream = await upstreamResp.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[8192];
        while (true)
        {
            var read = await upstreamStream.ReadAsync(buffer, ct);
            if (read <= 0) break;
            await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
            await ctx.Response.Body.FlushAsync(ct);
        }
        return statusCode;
    }

    private async Task<int> ForwardBufferedAsync(HttpContext ctx, string baseUrl, byte[] body, double timeoutSec)
    {
        using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), $"{baseUrl}{ctx.Request.Path}{ctx.Request.QueryString}")
        {
            Content = new ByteArrayContent(body)
        };
        CopyRequestHeaders(ctx, req);
        if (req.Content.Headers.ContentType is null) req.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        using var resp = await _upstreamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        return await CopyResponseAsync(ctx, resp, cts.Token);
    }

    /// <summary>Forwards a non-inference request on a pinned port to its engine, unqueued.</summary>
    private async Task PassthroughAsync(HttpContext ctx, string baseUrl)
    {
        try
        {
            using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), $"{baseUrl}{ctx.Request.Path}{ctx.Request.QueryString}");
            if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
            {
                req.Content = new StreamContent(ctx.Request.Body);
            }
            CopyRequestHeaders(ctx, req);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            cts.CancelAfter(TimeSpan.FromSeconds(_settingsStore.Current.UpstreamTimeoutSec));
            using var resp = await _upstreamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            await CopyResponseAsync(ctx, resp, cts.Token);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // Client went away.
        }
        catch (Exception ex)
        {
            if (!ctx.Response.HasStarted)
            {
                await WriteErrorAsync(ctx, 502, $"Engine at {baseUrl} did not answer: {ex.Message}", "upstream_error");
            }
        }
    }

    private void LogReq(
        long reqId,
        string clientIp,
        string clientApp,
        string path,
        string requestedModel,
        string? resolvedModel,
        string? engine,
        string summary,
        QueuePolicy policy,
        bool prioritized,
        long waitMs,
        long durationMs,
        int status,
        string outcome,
        string? error)
    {
        _logs.LogRequest(new RequestLogEntry(
            TimestampUtc: DateTimeOffset.UtcNow,
            ReqId: reqId,
            ClientIp: clientIp,
            ClientApp: clientApp,
            Method: "POST",
            Path: path,
            RequestedModel: requestedModel,
            ResolvedModel: resolvedModel,
            Engine: engine,
            RequestSummary: summary,
            QueuePolicy: policy,
            WasPrioritized: prioritized,
            QueueWaitMs: waitMs,
            DurationMs: durationMs,
            HttpStatus: status,
            Outcome: outcome,
            ErrorMessage: error));
    }

    /// <summary>Pages served from this machine are always allowed; others only when configured.</summary>
    public static bool IsOriginAllowed(string origin, IReadOnlyList<string> allowed)
    {
        if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var normalized = origin.Trim().TrimEnd('/');
        return allowed.Any(a => a == "*" || string.Equals(a, normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static string ExtractClientApp(string userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "Unknown";
        var first = userAgent.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? userAgent;
        return first.Length > 48 ? first[..48] : first;
    }

    private static string BuildRequestSummary(JsonObject? payload, bool includePreview)
    {
        if (payload is null) return string.Empty;
        if (!includePreview)
        {
            if (payload["messages"] is JsonArray msgs) return $"messages={msgs.Count}";
            return payload["prompt"] is not null ? "prompt" : "json";
        }

        if (payload["messages"] is JsonArray arr && arr.Count > 0)
        {
            var lastUser = arr.LastOrDefault(m => m?["role"]?.GetValue<string>() == "user") ?? arr.Last();
            var content = lastUser?["content"]?.ToString() ?? string.Empty;
            var clean = content.Replace("\r", " ").Replace("\n", " ").Trim();
            if (clean.Length > 120) clean = clean[..120] + "...";
            return $"[{arr.Count} msg] {clean}";
        }

        if (payload["prompt"] is JsonNode p)
        {
            var clean = p.ToString().Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length > 120 ? clean[..120] + "..." : clean;
        }

        if (payload["input"] is JsonNode inp)
        {
            var clean = inp.ToString().Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length > 120 ? clean[..120] + "..." : clean;
        }

        return "request";
    }

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static JsonObject ModelJson(UnifiedModelItem m) => new()
    {
        ["id"] = m.DisplayId,
        ["object"] = "model",
        ["owned_by"] = m.Engine,
        ["solovix"] = new JsonObject
        {
            ["engine"] = m.Engine,
            ["host"] = m.Host,
            ["port"] = m.Port,
            ["raw_id"] = m.RawId,
            ["online"] = m.IsOnline,
            ["auto_start"] = m.AutoStartEnabled,
            ["size_bytes"] = m.SizeBytes
        }
    };

    private static JsonArray Array<T>(IEnumerable<T> items, Func<T, JsonNode?> map) => new(items.Select(map).ToArray());

    private static async Task WriteJsonAsync(HttpContext ctx, int statusCode, JsonObject obj)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync(obj.ToJsonString(IndentedJson), Encoding.UTF8);
    }

    private static Task WriteErrorAsync(HttpContext ctx, int statusCode, string message, string type)
        => WriteJsonAsync(ctx, statusCode, new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = type } });
}
