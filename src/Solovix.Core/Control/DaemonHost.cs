using System.Diagnostics;
using Solovix.Core.Config;
using Solovix.Core.Engines;
using Solovix.Core.Gateway;
using Solovix.Core.Memory;
using Solovix.Core.Models;
using Solovix.Core.Takeover;

namespace Solovix.Core.Control;

public sealed class DaemonHostOptions
{
    public ConfigPaths Paths { get; init; } = ConfigPaths.Default;
    public string PipeName { get; init; } = ControlPipe.DefaultName;
    public string MutexName { get; init; } = ControlPipe.DefaultMutexName;
    public IMemoryMonitor? Memory { get; init; }
    public IEngineServiceManager? ServiceManager { get; init; }
    public IPortDiscovery? Discovery { get; init; }
    public string? StrataRoot { get; init; }
    public ITakeoverSystem? TakeoverSystem { get; init; }
    public TimeSpan TakeoverHealthTimeout { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan ShutdownReleaseTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Listen on this gateway port instead of the configured one (tests use 0).</summary>
    public int? GatewayPortOverride { get; init; }

    public TimeSpan ConfigDebounce { get; init; } = TimeSpan.FromMilliseconds(500);
    public string? ExePath { get; init; }
}

/// <summary>
/// The one background process of Solovix (`solovix daemon`): gateway, queue, eviction, logs, and the
/// control pipe the CLI, TUI and GUI talk to. Only one runs per user (named mutex).
/// </summary>
public sealed class DaemonHost : IAsyncDisposable
{
    private readonly DaemonHostOptions _options;
    private readonly SemaphoreSlim _gatewayGate = new(1, 1);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Mutex? _mutex;
    private SolovixRuntime? _runtime;
    private ControlServer? _control;
    private ModelOperations? _models;
    private TakeoverCoordinator? _takeover;
    private string _listenerSignature = string.Empty;
    private volatile bool _gatewayStoppedByUser;
    private volatile bool _windowsSessionEnding;
    private Timer? _restartTimer;
    private int _stopping;

    private DaemonHost(DaemonHostOptions options, Mutex mutex)
    {
        _options = options;
        _mutex = mutex;
        try
        {
            using var p = Process.GetCurrentProcess();
            StartedAt = new DateTimeOffset(p.StartTime);
        }
        catch
        {
            StartedAt = DateTimeOffset.Now;
        }
    }

    /// <summary>Takes the single-instance mutex; null when another daemon already runs for this user.</summary>
    public static DaemonHost? TryAcquire(DaemonHostOptions options)
    {
        Mutex mutex;
        bool createdNew;
        try
        {
            mutex = new Mutex(initiallyOwned: false, options.MutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // It exists and belongs to a daemon started another way (the boot task): that one runs.
            return null;
        }
        if (!createdNew)
        {
            mutex.Dispose();
            return null;
        }
        return new DaemonHost(options, mutex);
    }

    public SolovixRuntime Runtime => _runtime ?? throw new InvalidOperationException("Daemon not started.");
    public ControlServer Control => _control ?? throw new InvalidOperationException("Daemon not started.");
    public ModelOperations Models => _models ?? throw new InvalidOperationException("Daemon not started.");
    public TakeoverCoordinator Takeover => _takeover ?? throw new InvalidOperationException("Daemon not started.");
    public DateTimeOffset StartedAt { get; }
    public bool IsRunning { get; private set; }

    /// <summary>Marks that Windows is logging off or shutting down: release restores settings without restarting engines.</summary>
    public void NotifyWindowsSessionEnding() => _windowsSessionEnding = true;

    /// <summary>Why the gateway is not listening (port busy, ...); null while it is.</summary>
    public string? GatewayError { get; private set; }

    public string PipeName => _options.PipeName;

    public async Task StartAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(_options.Paths.DataDirectory);
        Directory.CreateDirectory(_options.Paths.RunDirectory);

        _runtime = new SolovixRuntime(
            memoryMonitor: _options.Memory,
            serviceManager: _options.ServiceManager,
            discovery: _options.Discovery,
            strataRoot: _options.StrataRoot,
            configPaths: _options.Paths);
        _models = new ModelOperations(_runtime);

        var usesReal = string.Equals(_options.Paths.DataDirectory, ConfigPaths.DefaultDataDirectory, StringComparison.OrdinalIgnoreCase);
        var takeoverSys = _options.TakeoverSystem ?? (usesReal
            ? new WindowsTakeoverSystem(strataRoot: _runtime.StrataRoot)
            : new IsolatedTakeoverSystem(_options.Paths.DataDirectory, _runtime.StrataRoot));
        _takeover = new TakeoverCoordinator(
            new TakeoverContext
            {
                Settings = _runtime.Settings,
                StateStore = new TakeoverStateStore(_options.Paths.TakeoverFile),
                System = takeoverSys,
                Discovery = _runtime.Discovery,
                ServiceManager = _runtime.ServiceManager,
                WaitActiveRequestsAsync = WaitForActiveEngineDrainAsync,
                ApplyGatewayPinsAsync = ApplyAndVerifyPinsAsync,
                RescanAsync = c => _runtime.Registry.RescanAsync(c),
                LogLifecycle = LogTakeover,
                HealthTimeout = _options.TakeoverHealthTimeout,
                IsDaemonRunning = true
            },
            c => _runtime.Registry.GetBackendsAsync(force: false, ct: c));

        // Make sure the files (and schemas) exist so people and agents can find and edit them.
        if (!File.Exists(_options.Paths.ConfigFile)) _runtime.Settings.Update(_runtime.Settings.Current);

        await StartRuntimeAsync(ct);

        _control = new ControlServer(this, _options.PipeName);
        await _control.StartAsync(ct);

        new DaemonInfo(Environment.ProcessId, StartedAt, SolovixGatewayServer.Version, _options.PipeName,
            _options.ExePath ?? Environment.ProcessPath, _runtime.Gateway.IsRunning ? $"http://{_runtime.Gateway.BoundHost}:{_runtime.Gateway.BoundPort}/v1" : null)
            .Write(_options.Paths.DaemonInfoFile);

        _runtime.Settings.SettingsChanged += OnSettingsChanged;
        _runtime.Settings.EnableHotReload(_options.ConfigDebounce);
        IsRunning = true;

        try
        {
            await _takeover.OnDaemonStartedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An engine that cannot be taken back must not stop Solovix itself from running.
            LogTakeover("takeover_failed", $"Startup takeover failed: {ex.Message}", null);
        }

        Log("daemon_started", $"Solovix daemon v{SolovixGatewayServer.Version} (pid {Environment.ProcessId}) serving \\\\.\\pipe\\{_options.PipeName}");
    }

    private async Task StartRuntimeAsync(CancellationToken ct)
    {
        _listenerSignature = ListenerSignature(_runtime!.Settings.Current);
        try
        {
            await _runtime.StartAsync(ct, _options.GatewayPortOverride);
            GatewayError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var s = _runtime.Settings.Current;
            GatewayError = $"{ex.Message} {PortOwnerLookup.Describe(_options.GatewayPortOverride ?? s.Port)}".Trim();
            Log("gateway_failed", $"Gateway could not start on {s.Host}:{s.Port}: {GatewayError}");
        }
    }

    private static string ListenerSignature(AppSettings s)
        => $"{s.Host}|{s.Port}|" + string.Join(",", s.PinnedListeners.Where(p => p.Enabled)
            .Select(p => $"{p.Port}>{p.TargetBaseUrl}".ToLowerInvariant()).OrderBy(x => x, StringComparer.Ordinal));

    private void OnSettingsChanged(AppSettings s)
    {
        if (_gatewayStoppedByUser || ListenerSignature(s) == _listenerSignature) return;
        _restartTimer?.Dispose();
        _restartTimer = new Timer(_ => _ = RestartGatewayAsync("config"), null, 300, Timeout.Infinite);
    }

    /// <summary>Stops and starts the gateway listeners (host, port and pinned ports are read again).</summary>
    public async Task RestartGatewayAsync(string reason)
    {
        if (_runtime is null || Volatile.Read(ref _stopping) == 1) return;
        await _gatewayGate.WaitAsync();
        try
        {
            if (Volatile.Read(ref _stopping) == 1) return;
            _restartTimer?.Dispose();
            _restartTimer = null;
            _gatewayStoppedByUser = false;
            var s = _runtime.Settings.Current;
            _listenerSignature = ListenerSignature(s);
            try
            {
                await _runtime.Gateway.StopAsync();
                await _runtime.Gateway.StartAsync(portOverride: _options.GatewayPortOverride);
                GatewayError = null;
                Log("gateway_restarted", $"Gateway restarted ({reason}) on http://{_runtime.Gateway.BoundHost}:{_runtime.Gateway.BoundPort}/v1");
            }
            catch (Exception ex)
            {
                GatewayError = $"{ex.Message} {PortOwnerLookup.Describe(_options.GatewayPortOverride ?? s.Port)}".Trim();
                Log("gateway_failed", $"Gateway could not restart ({reason}): {GatewayError}");
            }
        }
        finally
        {
            _gatewayGate.Release();
        }
    }

    private async Task WaitForActiveEngineDrainAsync(string host, int port, CancellationToken ct)
    {
        if (_runtime is null) return;
        var targetKey = $"{host}:{port}";
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var active = _runtime.Coordinator.GetSnapshot().Active;
            if (active is null || !string.Equals(active.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
                return;
            await Task.Delay(200, ct);
        }
    }

    private async Task<bool> ApplyAndVerifyPinsAsync(IReadOnlyList<int> requiredPorts, CancellationToken ct)
    {
        if (_runtime is null) return false;
        await RestartGatewayAsync("takeover");
        if (!_runtime.Gateway.IsRunning) return false;
        if (requiredPorts.Count == 0) return true;

        var statuses = _runtime.Gateway.PinnedStatuses;
        return requiredPorts.All(port => statuses.Any(s => s.Port == port && s.Listening));
    }

    private void LogTakeover(string evt, string details, string? engine)
    {
        if (_runtime is null) return;
        var snap = _runtime.Memory.GetSnapshot();
        _runtime.Logs.LogLifecycle(LifecycleLogEntry.Now(snap, "service", evt, details, engine: engine));
    }

    /// <summary>Stops the gateway listeners until <see cref="RestartGatewayAsync"/>; config changes do not restart it meanwhile.</summary>
    public async Task StopGatewayAsync(string reason)
    {
        if (_runtime is null || Volatile.Read(ref _stopping) == 1) return;
        await _gatewayGate.WaitAsync();
        try
        {
            _gatewayStoppedByUser = true;
            _restartTimer?.Dispose();
            await _runtime.Gateway.StopAsync();
            Log("gateway_stopped", $"Gateway stopped ({reason}).");
        }
        finally
        {
            _gatewayGate.Release();
        }
    }

    /// <summary>Asked over the pipe: answer first, then stop in the background.</summary>
    public void RequestShutdown()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(150);
            await StopAsync();
        });
    }

    public Task WaitForShutdownAsync() => _stopped.Task;

    /// <summary>Graceful stop: gateway off, taken-over engines and Solovix-started services restored, pipe and mutex released.</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 1)
        {
            await _stopped.Task;
            return;
        }

        try
        {
            _restartTimer?.Dispose();
            if (_runtime is not null)
            {
                _runtime.Settings.SettingsChanged -= OnSettingsChanged;
                Log("daemon_stopping", "Solovix daemon is shutting down.");
            }
            if (_control is not null) await _control.DisposeAsync();
            if (_runtime is not null)
            {
                // Free pinned ports before releasing taken-over engines back onto their original ports.
                await _gatewayGate.WaitAsync();
                try
                {
                    await _runtime.Gateway.StopAsync();
                }
                finally
                {
                    _gatewayGate.Release();
                }

                if (_takeover is not null)
                {
                    await _takeover.OnDaemonStoppingAsync(_windowsSessionEnding, _options.ShutdownReleaseTimeout);
                }

                await _gatewayGate.WaitAsync();
                try
                {
                    await _runtime.DisposeAsync();
                }
                finally
                {
                    _gatewayGate.Release();
                }
            }

            var info = DaemonInfo.Read(_options.Paths.DaemonInfoFile);
            if (info is null || info.Pid == Environment.ProcessId)
            {
                try { File.Delete(_options.Paths.DaemonInfoFile); } catch (IOException) { }
            }
        }
        finally
        {
            IsRunning = false;
            _mutex?.Dispose();
            _mutex = null;
            _stopped.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private void Log(string evt, string details)
    {
        if (_runtime is null) return;
        var snap = _runtime.Memory.GetSnapshot();
        _runtime.Logs.LogLifecycle(LifecycleLogEntry.Now(snap, "system", evt, details));
    }
}
