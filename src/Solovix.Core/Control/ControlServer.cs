using System.Security.Principal;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Transport.NamedPipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Solovix.Core.Config;
using Solovix.Core.Engines;
using Solovix.Core.Models;
using Solovix.Core.Takeover;

namespace Solovix.Core.Control;

/// <summary>
/// The daemon's control API: JSON over a per-user named pipe. Every operation that changes state
/// (settings, models, Gaming Mode, shutdown) lives here and nowhere on the TCP gateway.
/// </summary>
public sealed class ControlServer : IAsyncDisposable
{
    private readonly DaemonHost _host;
    private readonly string _pipeName;
    private WebApplication? _app;

    public ControlServer(DaemonHost host, string pipeName)
    {
        _host = host;
        _pipeName = pipeName;
    }

    public bool CurrentUserOnly { get; private set; }

    private SolovixRuntime Rt => _host.Runtime;

    public async Task StartAsync(CancellationToken ct = default)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseNamedPipes(o =>
        {
            // .NET's CurrentUserOnly grants the token's owner, which for the boot task's S4U token is not the
            // user, so the app and terminals of that same user were refused. Grant the user's SID instead.
            o.CurrentUserOnly = false;
            o.PipeSecurity = UserOnlyPipeSecurity();
        });
        builder.WebHost.ConfigureKestrel(k => k.ListenNamedPipe(_pipeName));
        var app = builder.Build();
        Map(app);
        await app.StartAsync(ct);
        CurrentUserOnly = app.Services.GetRequiredService<IOptions<NamedPipeTransportOptions>>().Value.PipeSecurity is not null;
        _app = app;
    }

    /// <summary>
    /// Only this user: owner and the one allowed SID.
    /// </summary>
    public static PipeSecurity UserOnlyPipeSecurity()
    {
        using var id = WindowsIdentity.GetCurrent();
        var user = id.User?.Value ?? throw new InvalidOperationException("No user SID.");
        var sec = new PipeSecurity();
        sec.SetSecurityDescriptorSddlForm($"O:{user}D:P(A;;FA;;;{user})");
        return sec;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null) return;
        try
        {
            await _app.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token);
        }
        catch
        {
        }
        await _app.DisposeAsync();
        _app = null;
    }

    private static IResult Json(object value, int status = 200)
        => Results.Json(value, ControlJson.Options.GetTypeInfo(value.GetType()), statusCode: status);

    private static IResult Error(int status, string code, string message, IReadOnlyList<string>? candidates = null)
        => Json(new ErrorBody(new ErrorDetail(code, message, candidates)), status);

    private static IResult FromAction(ModelActionResult r) => r.Ok
        ? Json(new OkResult(true, r.Message, r.Models?.ToList())) // a concrete list: Data is serialized by its runtime type
        : r.Code switch
        {
            "not_found" => Error(404, "not_found", r.Message),
            "gaming_mode_active" => Error(409, r.Code, r.Message),
            "memory_guard" => Error(409, r.Code, r.Message),
            _ => Error(502, r.Code ?? "upstream_error", r.Message)
        };

    private static async Task<T?> ReadAsync<T>(HttpRequest req) where T : class
    {
        try
        {
            return await CoreJson.DeserializeAsync<T>(req.Body, ControlJson.Options, req.HttpContext.RequestAborted);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Map(WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            try
            {
                await next(ctx);
            }
            catch (ConfigOpException ex)
            {
                if (!ctx.Response.HasStarted)
                    await Error(ex.Code == ConfigOpException.NotFound ? 404 : 400, ex.Code, ex.Message).ExecuteAsync(ctx);
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (!ctx.Response.HasStarted) await Error(500, "internal_error", ex.Message).ExecuteAsync(ctx);
            }
        });

        var v1 = app.MapGroup("/v1");

        v1.MapGet("/ping", () => Json(new OkResult(true, "pong")));
        v1.MapGet("/status", async (HttpRequest req) => Json(await BuildStatusAsync(req.HttpContext.RequestAborted)));

        v1.MapGet("/models", async (HttpRequest req) =>
        {
            var refresh = string.Equals(req.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase);
            var models = await Rt.Registry.ListModelsAsync(force: refresh, ct: req.HttpContext.RequestAborted);
            return Json(models.Select(m => new ModelDto(m.DisplayId, m.RawId, m.Engine, m.Host, m.Port, m.IsOnline, m.AutoStartEnabled, ToMb(m.SizeBytes))).ToList());
        });
        v1.MapGet("/models/loaded", async (HttpRequest req) => Json((await _host.Models.GetLoadedAsync(req.HttpContext.RequestAborted)).Select(ToDto).ToList()));
        v1.MapPost("/models/load", async (HttpRequest req) =>
        {
            var body = await ReadAsync<ModelRequest>(req);
            if (string.IsNullOrWhiteSpace(body?.Model)) return Error(400, "invalid_value", "model is required");
            return FromAction(await _host.Models.LoadAsync(body.Model, req.HttpContext.RequestAborted));
        });
        v1.MapPost("/models/unload", async (HttpRequest req) =>
        {
            var body = await ReadAsync<ModelRequest>(req);
            if (body is null || (!body.All && string.IsNullOrWhiteSpace(body.Model))) return Error(400, "invalid_value", "model or all is required");
            return FromAction(body.All
                ? await _host.Models.UnloadAllAsync(req.HttpContext.RequestAborted)
                : await _host.Models.UnloadAsync(body.Model!, req.HttpContext.RequestAborted));
        });
        v1.MapPost("/models/park", async (HttpRequest req) =>
        {
            var body = await ReadAsync<ModelRequest>(req);
            if (string.IsNullOrWhiteSpace(body?.Model)) return Error(400, "invalid_value", "model is required");
            return FromAction(await _host.Models.ParkAsync(body.Model, req.HttpContext.RequestAborted));
        });

        v1.MapGet("/engines", async (HttpRequest req) => Json(await BuildEnginesAsync(req.HttpContext.RequestAborted)));
        v1.MapPost("/engines/{id}/{action}", async (string id, string action, HttpRequest req) => await EngineActionAsync(id, action, req.HttpContext.RequestAborted));

        v1.MapGet("/pins", () => Json(BuildPins()));

        v1.MapGet("/config", () => Json(ConfigView.From(Rt.Settings.Current, Rt.Settings.Errors, Rt.Settings.Paths)));
        v1.MapPost("/config/ops", async (HttpRequest req) =>
        {
            var body = await ReadAsync<ConfigOpsRequest>(req);
            if (body?.Ops is null) return Error(400, "invalid_value", "ops is required");
            var before = Rt.Settings.Current;
            var next = before.Clone();
            foreach (var op in body.Ops) ConfigOps.Apply(next, op);
            var changed = ConfigOps.Diff(before, next).Count > 0;
            if (changed) Rt.Settings.Update(next);
            return Json(new ConfigOpsResult(changed, ConfigView.From(Rt.Settings.Current, Rt.Settings.Errors, Rt.Settings.Paths)));
        });
        v1.MapPost("/config/reload", () =>
        {
            Rt.Settings.Reload();
            return Json(ConfigView.From(Rt.Settings.Current, Rt.Settings.Errors, Rt.Settings.Paths));
        });

        v1.MapGet("/logs/requests", (HttpRequest req) => Json(LogQueries.Apply(Rt.Logs.GetRecentRequests(5000), ParseLogQuery(req))));
        v1.MapGet("/logs/lifecycle", (HttpRequest req) => Json(LogQueries.Apply(Rt.Logs.GetRecentLifecycle(5000), ParseLogQuery(req))));

        v1.MapPost("/gaming", async (HttpRequest req) =>
        {
            var body = await ReadAsync<GamingRequest>(req);
            if (body is null) return Error(400, "invalid_value", "enabled is required");
            Rt.GamingMode.SetEnabled(body.Enabled, "control");
            return Json(new OkResult(true, null, new GamingState(Rt.GamingMode.IsEnabled)));
        });
        v1.MapPost("/scan", async (HttpRequest req) =>
        {
            var found = await Rt.Registry.RescanAsync(req.HttpContext.RequestAborted);
            return Json(found.Select(ToDto).ToList());
        });
        v1.MapPost("/strata/sync", async (HttpRequest req) =>
        {
            var changes = Rt.SyncStrataPresets();
            if (changes.Count > 0) await Rt.Registry.RescanAsync(req.HttpContext.RequestAborted);
            return Json(new OkResult(true, changes.Count == 0 ? "Nothing to change." : string.Join("; ", changes), changes.ToList()));
        });
        v1.MapPost("/gateway/restart", async () =>
        {
            await _host.RestartGatewayAsync("control");
            return Json(new OkResult(Rt.Gateway.IsRunning, _host.GatewayError));
        });
        v1.MapPost("/gateway/stop", async () =>
        {
            await _host.StopGatewayAsync("control");
            return Json(new OkResult(!Rt.Gateway.IsRunning, "Gateway stopped."));
        });
        v1.MapPost("/gateway/start", async () =>
        {
            await _host.RestartGatewayAsync("control");
            return Json(new OkResult(Rt.Gateway.IsRunning, _host.GatewayError));
        });
        v1.MapGet("/probe", async (HttpRequest req) =>
        {
            var host = req.Query["host"].ToString();
            if (string.IsNullOrWhiteSpace(host)) host = "127.0.0.1";
            if (!int.TryParse(req.Query["port"], out var port) || port is < 1 or > 65535) return Error(400, "invalid_value", "port must be 1-65535");
            var probe = await Rt.Discovery.FingerprintPortAsync(host, port, TimeSpan.FromSeconds(3), req.HttpContext.RequestAborted);
            return probe is null ? Error(404, "not_found", $"Nothing answered as an engine on {host}:{port}.") : Json(ToDto(probe));
        });
        v1.MapGet("/takeover", async (HttpRequest req) => Json(await _host.Takeover.GetOverviewAsync(req.HttpContext.RequestAborted)));
        v1.MapPost("/takeover/preview", async (HttpRequest req) =>
        {
            var body = await ReadAsync<TakeoverRequest>(req);
            if (body is null || (!body.All && string.IsNullOrWhiteSpace(body.Engine)))
                return Error(400, "invalid_value", "engine or all is required");

            var ct = req.HttpContext.RequestAborted;
            var resolved = await _host.Takeover.ResolveTargetsAsync(body.Engine, body.All, body.Release, ct);
            if (resolved.AmbiguousCandidates.Count > 1)
                return Error(400, "ambiguous_engine", $"'{body.Engine}' matches more than one engine.", resolved.AmbiguousCandidates);
            if (!body.All && resolved.TargetIds.Count == 0)
                return Error(404, "not_found", $"Unknown engine: {body.Engine}", resolved.AllKnownIds);

            return Json(await _host.Takeover.PreviewAsync(resolved.TargetIds, body.Release, body.All, ct));
        });
        v1.MapPost("/takeover/apply", async (HttpRequest req) =>
        {
            var body = await ReadAsync<TakeoverRequest>(req);
            var ct = req.HttpContext.RequestAborted;
            if (body?.DismissRecovery == true)
            {
                _host.Takeover.DismissRecoveryNotice();
                return Json(new TakeoverApplyResponse(true, [], await _host.Takeover.GetOverviewAsync(ct)));
            }
            if (body is null || (!body.All && string.IsNullOrWhiteSpace(body.Engine)))
                return Error(400, "invalid_value", "engine or all is required");

            var resolved = await _host.Takeover.ResolveTargetsAsync(body.Engine, body.All, body.Release, ct);
            if (resolved.AmbiguousCandidates.Count > 1)
                return Error(400, "ambiguous_engine", $"'{body.Engine}' matches more than one engine.", resolved.AmbiguousCandidates);
            if (!body.All && resolved.TargetIds.Count == 0)
                return Error(404, "not_found", $"Unknown engine: {body.Engine}", resolved.AllKnownIds);

            return Json(await _host.Takeover.ApplyAsync(resolved.TargetIds, body.Release, ct));
        });
        v1.MapPost("/shutdown", () =>
        {
            _host.RequestShutdown();
            return Json(new OkResult(true, "Shutting down."));
        });
    }

    private static LogQuery ParseLogQuery(HttpRequest r)
    {
        var tail = int.TryParse(r.Query["tail"], out var t) ? t : 50;
        DateTimeOffset? since = DateTimeOffset.TryParse(r.Query["since"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var s) ? s : null;
        var filter = r.Query["filter"].ToString();
        var outcome = r.Query["outcome"].ToString();
        return new LogQuery(tail, since, string.IsNullOrWhiteSpace(filter) ? null : filter, string.IsNullOrWhiteSpace(outcome) ? null : outcome);
    }

    private static double? ToMb(long? bytes) => bytes is null ? null : Math.Round(bytes.Value / (1024.0 * 1024.0), 1);

    private static LoadedModelDto ToDto(LoadedModelInfo m) => new(
        m.ModelName,
        ModelTagging.FormatModelId(m.ModelName, m.Backend.Engine),
        m.Backend.Engine,
        m.Backend.Port,
        ConfigKeys.EnumValue(m.Residency),
        ToMb(m.SizeBytes),
        ToMb(m.VramBytes),
        m.TargetKey);

    private static BackendDto ToDto(BackendInfo b)
        => new(b.Engine, b.Host, b.Port, b.IsOnline, b.IsManual, b.ManualConfigId, b.Models.Select(m => m.Id).ToList(), b.Key);

    private List<PinDto> BuildPins()
    {
        var running = Rt.Gateway.PinnedStatuses;
        return Rt.Settings.Current.PinnedListeners.Select(p =>
        {
            var st = running.FirstOrDefault(r => r.Port == p.Port && string.Equals(r.Target, p.TargetBaseUrl, StringComparison.OrdinalIgnoreCase));
            return new PinDto(p.Name, p.Port, $"{p.TargetHost}:{p.TargetPort}", p.Enabled, st?.Listening == true, st?.Error);
        }).ToList();
    }

    public async Task<StatusDto> BuildStatusAsync(CancellationToken ct)
    {
        var s = Rt.Settings.Current;
        var backends = await Rt.Registry.GetBackendsAsync(ct: ct);
        IReadOnlyList<LoadedModelInfo> loaded;
        try
        {
            loaded = await Rt.Coordinator.GetAllLoadedModelsAsync(backends, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            loaded = [];
        }
        var snap = Rt.Coordinator.GetSnapshot();
        var mem = Rt.Memory.GetSnapshot();
        static double Mb(long b) => Math.Round(b / (1024.0 * 1024.0), 0);
        static RequestDto Req(Scheduling.QueueTicket t) => new(t.ReqId, t.ModelName, t.Engine, t.TargetKey, t.Client, t.WasPrioritized, t.SkipCount);

        var gw = Rt.Gateway;
        var host = gw.IsRunning ? gw.BoundHost : s.Host;
        var port = gw.IsRunning ? gw.BoundPort : s.Port;
        return new StatusDto(
            Daemon: new DaemonDto(Environment.ProcessId, Gateway.SolovixGatewayServer.Version, _host.StartedAt, _pipeName, Rt.Settings.Paths.DataDirectory),
            Gateway: new GatewayDto(gw.IsRunning, host, port, $"http://{host}:{port}/v1", _host.GatewayError),
            GamingMode: Rt.GamingMode.IsEnabled,
            QueuePolicy: ConfigKeys.EnumValue(s.QueuePolicy),
            EvictionPolicy: ConfigKeys.EnumValue(s.EvictionPolicy),
            SafeParking: s.SafeParkingEnabled,
            Memory: new MemoryDto(Mb(mem.TotalRamBytes), Mb(mem.AvailableRamBytes), Mb(mem.TotalVramBytes), Mb(mem.AvailableVramBytes), Mb(mem.UsedVramBytes), mem.GpuName, mem.HasGpu),
            Active: snap.Active is null ? null : Req(snap.Active),
            Queue: snap.Queue.Select(Req).ToList(),
            Loaded: loaded.Select(ToDto).ToList(),
            Backends: backends.Select(ToDto).ToList(),
            Pins: BuildPins(),
            ConfigErrors: Rt.Settings.Errors.Select(e => new ConfigErrorDto(e.File, e.Message)).ToList());
    }

    private async Task<List<EngineDto>> BuildEnginesAsync(CancellationToken ct)
    {
        var s = Rt.Settings.Current;
        var backends = await Rt.Registry.GetBackendsAsync(ct: ct);
        var list = new List<EngineDto>();
        foreach (var e in s.ManualEngines)
        {
            var b = backends.FirstOrDefault(x => x.ManualConfigId == e.Id);
            var models = b?.Models.Select(m => m.Id).ToList() ?? [.. e.ManualModels];
            list.Add(new EngineDto(e.Id, e.Name, e.EngineType, e.Host, e.Port, true, e.Enabled, b?.IsOnline == true,
                Rt.ServiceManager.IsManagedRunning(e.Host, e.Port), e.AutoStartEnabled, models));
        }
        foreach (var b in backends.Where(b => !b.IsManual))
        {
            list.Add(new EngineDto(b.Key, $"{b.Engine} :{b.Port}", b.Engine, b.Host, b.Port, false, true, b.IsOnline,
                Rt.ServiceManager.IsManagedRunning(b.Host, b.Port), false, b.Models.Select(m => m.Id).ToList()));
        }
        return list;
    }

    private async Task<IResult> EngineActionAsync(string id, string action, CancellationToken ct)
    {
        var s = Rt.Settings.Current;
        var manual = s.ManualEngines.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        var backends = await Rt.Registry.GetBackendsAsync(ct: ct);
        var discovered = backends.FirstOrDefault(b => string.Equals(b.Key, id, StringComparison.OrdinalIgnoreCase));
        if (manual is null && discovered is null) return Error(404, "not_found", $"No engine with id '{id}'.");

        switch (action.ToLowerInvariant())
        {
            case "test":
            {
                var host = manual?.Host ?? discovered!.Host;
                var port = manual?.Port ?? discovered!.Port;
                var probe = await Rt.Discovery.FingerprintPortAsync(host, port, TimeSpan.FromSeconds(3), ct);
                return probe is null
                    ? Error(502, "upstream_error", $"Nothing answered as an engine on {host}:{port}.")
                    : Json(new OkResult(true, $"{probe.Engine} on {host}:{port}: {probe.Models.Count} model(s).", ToDto(probe)));
            }
            case "start":
            case "stop":
            {
                if (manual is null) return Error(400, "invalid_value", "Only engines you added (with a start command) can be started or stopped.");
                var ok = action.Equals("start", StringComparison.OrdinalIgnoreCase)
                    ? await Rt.ServiceManager.StartManualEngineNowAsync(manual, ct)
                    : await Rt.ServiceManager.StopManagedEngineNowAsync(manual, ct);
                await Rt.Registry.RescanAsync(ct);
                return ok ? Json(new OkResult(true, $"{action} {manual.Id}: ok")) : Error(502, "upstream_error", $"{action} {manual.Id} failed (see lifecycle log).");
            }
            default:
                return Error(400, "invalid_value", $"Unknown engine action '{action}' (test, start, stop).");
        }
    }
}
