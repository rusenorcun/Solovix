using Solovix.Core.Config;
using Solovix.Core.Engines;
using Solovix.Core.Gaming;
using Solovix.Core.Gateway;
using Solovix.Core.Logging;
using Solovix.Core.Memory;
using Solovix.Core.Models;
using Solovix.Core.Scheduling;

namespace Solovix.Core;

public sealed class SolovixRuntime : IAsyncDisposable
{
    public SettingsStore Settings { get; }
    public LogStore Logs { get; }
    public IMemoryMonitor Memory { get; }
    public IEngineAdapter Adapter { get; }
    public IPortDiscovery Discovery { get; }
    public EngineRegistry Registry { get; }
    public IEngineServiceManager ServiceManager { get; }
    public GamingModeService GamingMode { get; }
    public RequestCoordinator Coordinator { get; }
    public SolovixGatewayServer Gateway { get; }

    /// <summary>Strata install folder read for launch presets; null turns preset sync off.</summary>
    public string? StrataRoot { get; }

    public SolovixRuntime(
        string? settingsPath = null,
        string? logsDirectory = null,
        IMemoryMonitor? memoryMonitor = null,
        IEngineServiceManager? serviceManager = null,
        HttpClient? sharedHttp = null,
        IPortDiscovery? discovery = null,
        string? strataRoot = null,
        ConfigPaths? configPaths = null)
    {
        // The real Strata install is only read for the real settings folder, so isolated
        // runtimes (tests, custom settings paths) never pick up this PC's Strata servers.
        var usesRealConfig = settingsPath is null &&
                             (configPaths is null || string.Equals(configPaths.DataDirectory, ConfigPaths.DefaultDataDirectory, StringComparison.OrdinalIgnoreCase));
        StrataRoot = strataRoot ?? (usesRealConfig ? StrataPresetLocator.DefaultStrataRoot : null);
        Settings = configPaths is not null ? new SettingsStore(configPaths) : new SettingsStore(settingsPath);
        Logs = new LogStore(logsDirectory ?? configPaths?.LogsDirectory, Settings.Current.LogRetentionDays);
        Memory = memoryMonitor ?? new SystemMemoryMonitor();
        Adapter = new EngineAdapter(sharedHttp);
        Discovery = discovery ?? new PortDiscovery(sharedHttp, Adapter);
        Registry = new EngineRegistry(Settings, Discovery, Adapter);
        ServiceManager = serviceManager ?? new EngineServiceManager(Logs, Memory, Discovery);
        GamingMode = new GamingModeService(Settings, Logs, Memory);
        Coordinator = new RequestCoordinator(Settings, Adapter, Memory, Logs);
        Gateway = new SolovixGatewayServer(Settings, Registry, Coordinator, ServiceManager, GamingMode, Memory, Logs, sharedHttp);

        Settings.ConfigInvalid += LogConfigErrors;
        if (Settings.Errors.Count > 0) LogConfigErrors(Settings.Errors);
    }

    private void LogConfigErrors(IReadOnlyList<ConfigFileError> errors)
    {
        var snap = Memory.GetSnapshot();
        foreach (var e in errors)
        {
            Logs.LogLifecycle(LifecycleLogEntry.Now(snap, "system", "config_invalid", $"{e.File}: {e.Message} (last good settings stay in use)"));
        }
    }

    public async Task StartAsync(CancellationToken ct = default, int? portOverride = null)
    {
        SyncStrataPresets();
        await Registry.RescanAsync(ct);
        await Gateway.StartAsync(ct, portOverride);

        var snap = Memory.GetSnapshot();
        Logs.LogLifecycle(LifecycleLogEntry.Now(snap, "system", "gateway_started", $"Solovix v{SolovixGatewayServer.Version} listening on http://{Gateway.BoundHost}:{Gateway.BoundPort}/v1"));
    }

    /// <summary>
    /// Adds the Strata servers configured on this PC and fixes their ports when Strata moved them.
    /// </summary>
    public IReadOnlyList<string> SyncStrataPresets()
    {
        if (StrataRoot is null || !Settings.Current.AutoSyncStrataPresets) return [];

        List<string> changes = [];
        try
        {
            var probe = Settings.Current;
            if (StrataPresetSync.Apply(probe, StrataRoot).Count == 0) return [];
            Settings.Patch(s => changes = StrataPresetSync.Apply(s, StrataRoot));
        }
        catch (Exception ex)
        {
            changes = [$"Strata preset sync failed: {ex.Message}"];
        }

        if (changes.Count > 0)
        {
            var snap = Memory.GetSnapshot();
            Logs.LogLifecycle(LifecycleLogEntry.Now(snap, "system", "strata_presets_synced", string.Join("; ", changes), engine: "strata"));
        }
        return changes;
    }

    public async ValueTask DisposeAsync()
    {
        Settings.ConfigInvalid -= LogConfigErrors;
        await Gateway.DisposeAsync();
        await ServiceManager.StopAllStartedBySolovixAsync();
        Settings.Dispose();
    }
}
