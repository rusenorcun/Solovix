using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Security.Principal;
using System.Text.Json;
using Solovix.Core.Config;
using Solovix.Core.Models;
using Solovix.Core.Takeover;

namespace Solovix.Core.Control;

public sealed class DaemonNotRunningException(string pipe)
    : Exception($"Solovix daemon is not running (no pipe \\\\.\\pipe\\{pipe}).")
{
    public string Pipe { get; } = pipe;
}

/// <summary>An error the daemon answered with ({"error":{"code","message"}}).</summary>
public sealed class ControlException(int status, string code, string message, IReadOnlyList<string>? candidates = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public IReadOnlyList<string>? Candidates { get; } = candidates;
}

/// <summary>Typed client for the daemon's control pipe; shared by the CLI, the TUI and the GUI.</summary>
public sealed class ControlClient : IDisposable
{
    private readonly HttpClient _http;

    public ControlClient(string? pipeName = null, TimeSpan? timeout = null)
    {
        PipeName = pipeName ?? ControlPipe.DefaultName;
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = ConnectAsync,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            UseProxy = false
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://solovix.pipe/"),
            Timeout = timeout ?? TimeSpan.FromMinutes(15)
        };
    }

    public string PipeName { get; }

    /// <summary>True when a pipe with this name exists right now (cheap; does not connect).</summary>
    public static bool PipeExists(string pipeName)
    {
        try
        {
            return Directory.EnumerateFiles(@"\\.\pipe\")
                .Any(p => string.Equals(Path.GetFileName(p), pipeName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return true; // cannot tell: let the connect attempt decide
        }
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        if (!PipeExists(PipeName)) throw new DaemonNotRunningException(PipeName);
        // Not PipeOptions.CurrentUserOnly: it compares the pipe's owner with the token owner, which is
        // Administrators in an elevated process. The daemon sets the user's SID as owner, so check that.
        var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(3000, ct);
            if (!IsOwnedByCurrentUser(pipe))
                throw new UnauthorizedAccessException("The control pipe is not owned by the current user.");
            return pipe;
        }
        catch (TimeoutException)
        {
            await pipe.DisposeAsync();
            throw new DaemonNotRunningException(PipeName);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    private static bool IsOwnedByCurrentUser(NamedPipeClientStream pipe)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        using var id = WindowsIdentity.GetCurrent();
        return owner is not null && (owner.Equals(id.User) || owner.Equals(id.Owner));
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        if (!PipeExists(PipeName)) return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var resp = await _http.GetAsync("v1/ping", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or DaemonNotRunningException or OperationCanceledException or IOException)
        {
            return false;
        }
    }

    public Task<StatusDto> GetStatusAsync(CancellationToken ct = default) => GetAsync<StatusDto>("v1/status", ct);

    public Task<List<ModelDto>> GetModelsAsync(bool refresh = false, CancellationToken ct = default)
        => GetAsync<List<ModelDto>>(refresh ? "v1/models?refresh=true" : "v1/models", ct);

    public Task<List<LoadedModelDto>> GetLoadedAsync(CancellationToken ct = default) => GetAsync<List<LoadedModelDto>>("v1/models/loaded", ct);

    public Task<OkResult> LoadAsync(string model, CancellationToken ct = default) => PostAsync<OkResult>("v1/models/load", new ModelRequest(model), ct);
    public Task<OkResult> UnloadAsync(string model, CancellationToken ct = default) => PostAsync<OkResult>("v1/models/unload", new ModelRequest(model), ct);
    public Task<OkResult> UnloadAllAsync(CancellationToken ct = default) => PostAsync<OkResult>("v1/models/unload", new ModelRequest(All: true), ct);
    public Task<OkResult> ParkAsync(string model, CancellationToken ct = default) => PostAsync<OkResult>("v1/models/park", new ModelRequest(model), ct);

    public Task<List<EngineDto>> GetEnginesAsync(CancellationToken ct = default) => GetAsync<List<EngineDto>>("v1/engines", ct);

    public Task<OkResult> EngineActionAsync(string id, string action, CancellationToken ct = default)
        => PostAsync<OkResult>($"v1/engines/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(action)}", null, ct);

    public Task<List<PinDto>> GetPinsAsync(CancellationToken ct = default) => GetAsync<List<PinDto>>("v1/pins", ct);

    public Task<ConfigView> GetConfigAsync(CancellationToken ct = default) => GetAsync<ConfigView>("v1/config", ct);

    public Task<ConfigOpsResult> ApplyOpsAsync(IEnumerable<ConfigOp> ops, CancellationToken ct = default)
        => PostAsync<ConfigOpsResult>("v1/config/ops", new ConfigOpsRequest(ops.ToList()), ct);

    public Task<ConfigView> ReloadConfigAsync(CancellationToken ct = default) => PostAsync<ConfigView>("v1/config/reload", null, ct);

    public Task<List<RequestLogEntry>> GetRequestLogsAsync(LogQuery q, CancellationToken ct = default)
        => GetAsync<List<RequestLogEntry>>("v1/logs/requests" + Query(q), ct);

    public Task<List<LifecycleLogEntry>> GetLifecycleLogsAsync(LogQuery q, CancellationToken ct = default)
        => GetAsync<List<LifecycleLogEntry>>("v1/logs/lifecycle" + Query(q), ct);

    public Task<OkResult> SetGamingAsync(bool enabled, CancellationToken ct = default) => PostAsync<OkResult>("v1/gaming", new GamingRequest(enabled), ct);

    public Task<List<BackendDto>> ScanAsync(CancellationToken ct = default) => PostAsync<List<BackendDto>>("v1/scan", null, ct);

    public Task<OkResult> StrataSyncAsync(CancellationToken ct = default) => PostAsync<OkResult>("v1/strata/sync", null, ct);

    public Task<OkResult> RestartGatewayAsync(CancellationToken ct = default) => PostAsync<OkResult>("v1/gateway/restart", null, ct);

    public Task<OkResult> StopGatewayAsync(CancellationToken ct = default) => PostAsync<OkResult>("v1/gateway/stop", null, ct);

    public Task<OkResult> StartGatewayAsync(CancellationToken ct = default) => PostAsync<OkResult>("v1/gateway/start", null, ct);

    /// <summary>What answers on host:port, or null when nothing answers as an engine.</summary>
    public async Task<BackendDto?> ProbeAsync(string host, int port, CancellationToken ct = default)
    {
        try
        {
            return await GetAsync<BackendDto>($"v1/probe?host={Uri.EscapeDataString(host)}&port={port}", ct);
        }
        catch (ControlException e) when (e.Code == "not_found")
        {
            return null;
        }
    }

    public Task<TakeoverOverviewDto> GetTakeoverAsync(CancellationToken ct = default)
        => GetAsync<TakeoverOverviewDto>("v1/takeover", ct);

    public Task<TakeoverPreviewResponse> PreviewTakeoverAsync(TakeoverRequest request, CancellationToken ct = default)
        => PostAsync<TakeoverPreviewResponse>("v1/takeover/preview", request, ct);

    public Task<TakeoverApplyResponse> ApplyTakeoverAsync(TakeoverRequest request, CancellationToken ct = default)
        => PostAsync<TakeoverApplyResponse>("v1/takeover/apply", request, ct);

    public Task<OkResult> ShutdownAsync(CancellationToken ct = default) => PostAsync<OkResult>("v1/shutdown", null, ct);

    private static string Query(LogQuery q)
    {
        var parts = new List<string> { $"tail={q.Tail}" };
        if (q.Since is { } s) parts.Add("since=" + Uri.EscapeDataString(s.ToUniversalTime().ToString("O")));
        if (!string.IsNullOrWhiteSpace(q.Filter)) parts.Add("filter=" + Uri.EscapeDataString(q.Filter));
        if (!string.IsNullOrWhiteSpace(q.Outcome)) parts.Add("outcome=" + Uri.EscapeDataString(q.Outcome));
        return "?" + string.Join("&", parts);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        using var resp = await SendAsync(() => _http.GetAsync(path, ct));
        return await ReadAsync<T>(resp, ct);
    }

    private async Task<T> PostAsync<T>(string path, object? body, CancellationToken ct)
    {
        var json = body is null ? "{}" : JsonSerializer.Serialize(body, ControlJson.Options.GetTypeInfo(body.GetType()));
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var resp = await SendAsync(() => _http.PostAsync(path, content, ct));
        return await ReadAsync<T>(resp, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            return await send();
        }
        catch (HttpRequestException ex) when (FindNotRunning(ex) is { } nr)
        {
            throw nr;
        }
        catch (HttpRequestException ex) when (ex.InnerException is IOException or TimeoutException)
        {
            throw new DaemonNotRunningException(PipeName);
        }
    }

    private static DaemonNotRunningException? FindNotRunning(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is DaemonNotRunningException d) return d;
            ex = ex.InnerException;
        }
        return null;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage resp, CancellationToken ct)
    {
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            ErrorBody? err = null;
            try { err = CoreJson.Deserialize<ErrorBody>(text, ControlJson.Options); } catch (JsonException) { }
            throw new ControlException((int)resp.StatusCode, err?.Error.Code ?? "error",
                err?.Error.Message ?? $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}",
                err?.Error.Candidates);
        }
        return CoreJson.Deserialize<T>(text, ControlJson.Options)
               ?? throw new ControlException((int)HttpStatusCode.InternalServerError, "empty_response", "The daemon sent an empty answer.");
    }

    public void Dispose() => _http.Dispose();
}
