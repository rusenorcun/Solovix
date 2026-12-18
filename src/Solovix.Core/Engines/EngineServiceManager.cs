using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using Solovix.Core.Logging;
using Solovix.Core.Memory;
using Solovix.Core.Models;

namespace Solovix.Core.Engines;

public sealed record ServiceLease(
    string EndpointKey,
    bool StartedBySolovix,
    ManualEngineConfig? Config);

public interface IEngineServiceManager
{
    Task<ServiceLease> EnsureEngineRunningAsync(BackendInfo backend, ManualEngineConfig? config, CancellationToken ct = default);
    Task ReleaseEngineUsageAsync(ServiceLease lease);
    Task<bool> StartManualEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default);
    Task<bool> StopManagedEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default);
    bool IsManagedRunning(string host, int port);
    Task StopAllStartedBySolovixAsync();
}

public sealed class EngineServiceManager : IEngineServiceManager
{
    private sealed class ManagedSession
    {
        public required string EndpointKey { get; init; }
        public required ManualEngineConfig Config { get; init; }
        public Process? Process { get; set; }
        public string? WindowsServiceName { get; set; }
        public int RefCount { get; set; }
        public bool StartedBySolovix { get; set; }
        public CancellationTokenSource? IdleStopCts { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private readonly ConcurrentDictionary<string, ManagedSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly LogStore _logs;
    private readonly IMemoryMonitor _memory;
    private readonly IPortDiscovery _discovery;

    public EngineServiceManager(LogStore logs, IMemoryMonitor memory, IPortDiscovery discovery)
    {
        _logs = logs;
        _memory = memory;
        _discovery = discovery;
    }

    public bool IsManagedRunning(string host, int port)
    {
        var key = $"{host}:{port}";
        return _sessions.TryGetValue(key, out var s) && s.StartedBySolovix;
    }

    public async Task<ServiceLease> EnsureEngineRunningAsync(BackendInfo backend, ManualEngineConfig? config, CancellationToken ct = default)
    {
        var key = $"{backend.Host}:{backend.Port}";
        if (await IsPortReachableAsync(backend.Host, backend.Port, ct))
        {
            if (_sessions.TryGetValue(key, out var existing))
            {
                await existing.Gate.WaitAsync(ct);
                try
                {
                    existing.IdleStopCts?.Cancel();
                    existing.IdleStopCts?.Dispose();
                    existing.IdleStopCts = null;
                    existing.RefCount++;
                }
                finally
                {
                    existing.Gate.Release();
                }
            }
            return new ServiceLease(key, StartedBySolovix: false, config);
        }

        if (config is null || !config.AutoStartEnabled)
        {
            return new ServiceLease(key, StartedBySolovix: false, config);
        }

        var session = _sessions.GetOrAdd(key, _ => new ManagedSession { EndpointKey = key, Config = config.Clone() });
        await session.Gate.WaitAsync(ct);
        try
        {
            session.IdleStopCts?.Cancel();
            session.IdleStopCts?.Dispose();
            session.IdleStopCts = null;

            if (await IsPortReachableAsync(backend.Host, backend.Port, ct))
            {
                session.RefCount++;
                return new ServiceLease(key, StartedBySolovix: session.StartedBySolovix, config);
            }

            var started = await StartEngineInternalAsync(session, ct);
            if (!started)
            {
                throw new InvalidOperationException($"Failed to auto-start engine '{config.Name}' on {key}.");
            }

            session.StartedBySolovix = true;
            session.RefCount++;

            var snap = _memory.GetSnapshot();
            _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "service", "service_started", $"Auto-started '{config.Name}' ({config.StartMode}) on {key}.", engine: backend.Engine));

            return new ServiceLease(key, StartedBySolovix: true, config);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task ReleaseEngineUsageAsync(ServiceLease lease)
    {
        if (!_sessions.TryGetValue(lease.EndpointKey, out var session))
        {
            return;
        }

        await session.Gate.WaitAsync();
        try
        {
            if (session.RefCount > 0) session.RefCount--;
            if (!session.StartedBySolovix || session.RefCount > 0 || lease.Config is null || !lease.Config.RestoreAfterRequest)
            {
                return;
            }

            var delaySec = Math.Max(0, lease.Config.IdleStopDelaySec);
            if (delaySec == 0)
            {
                await StopEngineInternalAsync(session, lease.Config.EngineType);
                return;
            }

            session.IdleStopCts?.Cancel();
            session.IdleStopCts?.Dispose();
            var cts = new CancellationTokenSource();
            session.IdleStopCts = cts;
            var engineType = lease.Config.EngineType;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySec), cts.Token);
                    await session.Gate.WaitAsync(cts.Token);
                    try
                    {
                        if (session.RefCount == 0 && session.StartedBySolovix && !cts.IsCancellationRequested)
                        {
                            await StopEngineInternalAsync(session, engineType);
                        }
                    }
                    finally
                    {
                        session.Gate.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    // Cancelled because another request arrived
                }
            }, CancellationToken.None);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<bool> StartManualEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default)
    {
        var key = $"{config.Host}:{config.Port}";
        if (await IsPortReachableAsync(config.Host, config.Port, ct))
        {
            return true;
        }

        var session = _sessions.GetOrAdd(key, _ => new ManagedSession { EndpointKey = key, Config = config.Clone() });
        await session.Gate.WaitAsync(ct);
        try
        {
            var ok = await StartEngineInternalAsync(session, ct);
            if (ok)
            {
                session.StartedBySolovix = true;
                var snap = _memory.GetSnapshot();
                _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "service", "service_started", $"Manually started '{config.Name}' ({config.StartMode}) on {key}.", engine: config.EngineType));
            }
            return ok;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<bool> StopManagedEngineNowAsync(ManualEngineConfig config, CancellationToken ct = default)
    {
        var key = $"{config.Host}:{config.Port}";
        if (!_sessions.TryGetValue(key, out var session))
        {
            return false;
        }

        await session.Gate.WaitAsync(ct);
        try
        {
            session.IdleStopCts?.Cancel();
            return await StopEngineInternalAsync(session, config.EngineType);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task StopAllStartedBySolovixAsync()
    {
        foreach (var kv in _sessions)
        {
            var session = kv.Value;
            await session.Gate.WaitAsync();
            try
            {
                session.IdleStopCts?.Cancel();
                if (session.StartedBySolovix)
                {
                    await StopEngineInternalAsync(session, session.Config.EngineType);
                }
            }
            catch
            {
                // Best effort on shutdown
            }
            finally
            {
                session.Gate.Release();
            }
        }
    }

    private async Task<bool> StartEngineInternalAsync(ManagedSession session, CancellationToken ct)
    {
        var cfg = session.Config;
        if (cfg.StartMode == EngineStartMode.WindowsService)
        {
            if (string.IsNullOrWhiteSpace(cfg.WindowsServiceName)) return false;
            var exit = await RunScCommandAsync($"start \"{cfg.WindowsServiceName}\"", ct);
            if (exit != 0) return false;
            session.WindowsServiceName = cfg.WindowsServiceName;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(cfg.StartCommand)) return false;
            var psi = new ProcessStartInfo
            {
                FileName = cfg.StartCommand.Trim(),
                Arguments = cfg.StartArguments ?? string.Empty,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };
            if (!string.IsNullOrWhiteSpace(cfg.WorkingDirectory) && Directory.Exists(cfg.WorkingDirectory))
            {
                psi.WorkingDirectory = cfg.WorkingDirectory;
            }
            session.Process = Process.Start(psi);
            if (session.Process is null) return false;
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(5, cfg.StartupTimeoutSec));
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (await IsPortReachableAsync(cfg.Host, cfg.Port, ct))
            {
                var fp = await _discovery.FingerprintPortAsync(cfg.Host, cfg.Port, TimeSpan.FromMilliseconds(500), ct);
                if (fp is not null)
                {
                    return true;
                }
            }
            await Task.Delay(500, ct);
        }

        return await IsPortReachableAsync(cfg.Host, cfg.Port, ct);
    }

    private async Task<bool> StopEngineInternalAsync(ManagedSession session, string engineType)
    {
        var stopped = false;
        var launcherAlreadyExited = false;
        if (!string.IsNullOrWhiteSpace(session.WindowsServiceName))
        {
            var exit = await RunScCommandAsync($"stop \"{session.WindowsServiceName}\"", CancellationToken.None);
            stopped = exit == 0;
            session.WindowsServiceName = null;
        }
        else if (session.Process is not null)
        {
            try
            {
                if (!session.Process.HasExited)
                {
                    session.Process.Kill(entireProcessTree: true);
                    await session.Process.WaitForExitAsync();
                    stopped = true;
                }
                else
                {
                    // A launcher such as `strata launch` hands the server to another host and exits;
                    // there is nothing of ours left to stop and the server keeps running.
                    launcherAlreadyExited = true;
                }
            }
            catch
            {
                stopped = false;
            }
            finally
            {
                session.Process.Dispose();
                session.Process = null;
            }
        }

        session.StartedBySolovix = false;
        session.RefCount = 0;

        if (launcherAlreadyExited)
        {
            var snap = _memory.GetSnapshot();
            _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "service", "service_left_running", $"'{session.Config.Name}' on {session.EndpointKey} was started by a launcher that already exited; the server was left running.", engine: engineType));
        }

        if (stopped)
        {
            var snap = _memory.GetSnapshot();
            _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "service", "service_stopped_restored", $"Stopped auto-started '{session.Config.Name}' on {session.EndpointKey} and restored previous state.", engine: engineType));
        }

        return stopped;
    }

    private static async Task<bool> IsPortReachableAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(350);
            await tcp.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<int> RunScCommandAsync(string args, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        if (!proc.Start()) return -1;
        await proc.WaitForExitAsync(ct);
        return proc.ExitCode;
    }
}
