using System.IO;
using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Models;
using Solovix.Core.Takeover;

namespace Solovix.App.Services;

/// <summary>
/// The GUI's view of the daemon: polls status, settings and logs over the control pipe and
/// sends every change back as config operations. Events fire on a pool thread.
/// </summary>
public sealed class DaemonConnection : IDisposable
{
    private readonly ControlClient _client;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly object _logGate = new();
    private readonly List<RequestLogEntry> _requests = [];
    private readonly List<LifecycleLogEntry> _lifecycle = [];
    private Task? _loop;
    private int _tick;
    private bool _logsLoaded;
    private volatile bool _windowVisible = true;

    public DaemonConnection(string? pipeName = null)
    {
        _client = new ControlClient(pipeName, TimeSpan.FromSeconds(30));
        PipeName = _client.PipeName;
    }

    public string PipeName { get; }
    public ControlClient Client => _client;
    public bool Connected { get; private set; }
    public StatusDto? Status { get; private set; }
    public AppSettings Settings { get; private set; } = new();
    public IReadOnlyList<ConfigErrorDto> ConfigErrors { get; private set; } = [];
    public IReadOnlyList<EngineDto> Engines { get; private set; } = [];
    public IReadOnlyList<ModelDto> Models { get; private set; } = [];
    public TakeoverOverviewDto? Takeover { get; private set; }

    public bool GatewayRunning => Connected && Status?.Gateway.Running == true;
    public bool GamingMode => Status?.GamingMode ?? Settings.GamingModeEnabled;
    public string GatewayUrl => Status?.Gateway.Url ?? $"http://{Settings.Host}:{Settings.Port}/v1";

    /// <summary>Folder of the daemon's log files.</summary>
    public string LogDirectory => Path.Combine(Status?.Daemon.ConfigDir ?? ConfigPaths.DefaultDataDirectory, "logs");

    public event Action? StatusChanged;
    public event Action<AppSettings>? SettingsChanged;
    public event Action<bool>? ConnectionChanged;
    public event Action? EnginesChanged;
    public event Action? RequestsLogged;
    public event Action? LifecycleLogged;

    /// <summary>Newest first, at most 1000 (as the log pages show them).</summary>
    public IReadOnlyList<RequestLogEntry> RecentRequests
    {
        get { lock (_logGate) return _requests.AsEnumerable().Reverse().ToList(); }
    }

    public IReadOnlyList<LifecycleLogEntry> RecentLifecycle
    {
        get { lock (_logGate) return _lifecycle.AsEnumerable().Reverse().ToList(); }
    }

    /// <summary>Polls every second while the window is shown, every 5 seconds while only the tray is left.</summary>
    public void Start()
    {
        _loop ??= Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try { await RefreshAsync(_cts.Token); } catch { /* next tick */ }
                try { await Task.Delay(TimeSpan.FromSeconds(_windowVisible ? 1 : 5), _cts.Token); } catch (OperationCanceledException) { }
            }
        });
    }

    /// <summary>
    /// The tray needs only the status: while the window is closed engines and logs are not polled and the
    /// log copies are dropped (they are read again, in full, when the window opens).
    /// </summary>
    public void SetWindowVisible(bool visible)
    {
        if (_windowVisible == visible) return;
        _windowVisible = visible;
        if (visible)
        {
            _ = RefreshAsync(full: true);
            return;
        }
        lock (_logGate)
        {
            _requests.Clear();
            _requests.TrimExcess();
            _lifecycle.Clear();
            _lifecycle.TrimExcess();
            _logsLoaded = false;
        }
        Engines = [];
        Models = [];
        Takeover = null;
    }

    /// <summary>One poll: status and settings each time; while the window is shown also engines/models every 3rd time, logs every 2nd.</summary>
    public async Task RefreshAsync(CancellationToken ct = default, bool full = false)
    {
        if (full) await _pollGate.WaitAsync(ct);
        else if (!await _pollGate.WaitAsync(0, ct)) return;
        try
        {
            var tick = _tick++;
            StatusDto st;
            ConfigView view;
            try
            {
                st = await _client.GetStatusAsync(ct);
                view = await _client.GetConfigAsync(ct);
            }
            catch (Exception ex) when (ex is DaemonNotRunningException or IOException or TimeoutException or System.Net.Http.HttpRequestException or ControlException)
            {
                SetConnected(false);
                return;
            }
            SetConnected(true);

            var next = view.ToSettings();
            var settingsChanged = ConfigOps.Diff(Settings, next).Count > 0;
            Settings = next;
            ConfigErrors = view.Errors;
            Status = st;
            if (settingsChanged) SettingsChanged?.Invoke(next);
            StatusChanged?.Invoke();

            if (!_windowVisible) return;
            if (full || tick % 3 == 0) await RefreshEnginesAsync(ct);
            if (full || tick % 2 == 0) await PollLogsAsync(ct);
        }
        finally
        {
            _pollGate.Release();
        }
    }

    public async Task RefreshEnginesAsync(CancellationToken ct = default)
    {
        try
        {
            Engines = await _client.GetEnginesAsync(ct);
            Models = await _client.GetModelsAsync(false, ct);
            Takeover = await _client.GetTakeoverAsync(ct);
            EnginesChanged?.Invoke();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    private async Task PollLogsAsync(CancellationToken ct)
    {
        DateTimeOffset? reqSince, lifeSince;
        lock (_logGate)
        {
            reqSince = _requests.Count > 0 ? _requests[^1].TimestampUtc : null;
            lifeSince = _lifecycle.Count > 0 ? _lifecycle[^1].TimestampUtc : null;
        }
        var first = !_logsLoaded;
        var reqs = await _client.GetRequestLogsAsync(new LogQuery(first ? 1000 : 0, reqSince), ct);
        var life = await _client.GetLifecycleLogsAsync(new LogQuery(first ? 1000 : 0, lifeSince), ct);
        lock (_logGate)
        {
            if (!_windowVisible) return; // dropped meanwhile; read in full when the window opens
            _logsLoaded = true;
            Append(_requests, reqs);
            Append(_lifecycle, life);
        }
        if (reqs.Count > 0 || first) RequestsLogged?.Invoke();
        if (life.Count > 0 || first) LifecycleLogged?.Invoke();
    }

    private static void Append<T>(List<T> list, List<T> items)
    {
        list.AddRange(items);
        if (list.Count > 1000) list.RemoveRange(0, list.Count - 1000);
    }

    private void SetConnected(bool connected)
    {
        if (Connected == connected) return;
        Connected = connected;
        ConnectionChanged?.Invoke(connected);
        StatusChanged?.Invoke();
    }

    // changes ----------------------------------------------------------------------------------------

    /// <summary>Applies a mutation of the current settings as config operations (the daemon validates and saves).</summary>
    public Task<ConfigOpsResult> PatchSettingsAsync(Action<AppSettings> mutate)
    {
        var next = Settings.Clone();
        mutate(next);
        return UpdateSettingsAsync(next);
    }

    public async Task<ConfigOpsResult> UpdateSettingsAsync(AppSettings next)
    {
        var ops = ConfigOps.Diff(Settings, next);
        var result = await _client.ApplyOpsAsync(ops);
        var applied = result.Settings.ToSettings();
        var changed = ConfigOps.Diff(Settings, applied).Count > 0;
        Settings = applied;
        ConfigErrors = result.Settings.Errors;
        if (changed) SettingsChanged?.Invoke(applied);
        _ = RefreshAsync(full: true);
        return result;
    }

    public async Task SetGamingAsync(bool enabled)
    {
        await _client.SetGamingAsync(enabled);
        await RefreshAsync(full: true);
    }

    public async Task RescanAsync()
    {
        await _client.ScanAsync();
        await RefreshAsync(full: true);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(2000); } catch { }
        _client.Dispose();
        _cts.Dispose();
    }
}
