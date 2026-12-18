using Solovix.Core.Logging;
using Solovix.Core.Memory;
using Solovix.Core.Models;

namespace Solovix.Core.Gaming;

public interface IGamingModeDetector
{
    string Name { get; }
    bool IsGameRunning();
}

public sealed class GamingModeService
{
    private readonly SettingsStore _settingsStore;
    private readonly LogStore _logs;
    private readonly IMemoryMonitor _memory;
    private readonly List<IGamingModeDetector> _detectors = [];
    private readonly object _gate = new();

    public event Action<bool>? GamingModeChanged;

    public GamingModeService(SettingsStore settingsStore, LogStore logs, IMemoryMonitor memory)
    {
        _settingsStore = settingsStore;
        _logs = logs;
        _memory = memory;
    }

    public bool IsEnabled
    {
        get
        {
            if (_settingsStore.Current.GamingModeEnabled)
            {
                return true;
            }
            lock (_gate)
            {
                return _detectors.Any(d => d.IsGameRunning());
            }
        }
    }

    public void RegisterDetector(IGamingModeDetector detector)
    {
        lock (_gate)
        {
            _detectors.Add(detector);
        }
    }

    public void SetEnabled(bool enabled, string source = "ui")
    {
        var prev = _settingsStore.Current.GamingModeEnabled;
        if (prev == enabled) return;

        _settingsStore.Patch(s => s.GamingModeEnabled = enabled);

        var snap = _memory.GetSnapshot();
        _logs.LogLifecycle(LifecycleLogEntry.Now(snap, "system", enabled ? "gaming_mode_on" : "gaming_mode_off", $"Gaming mode {(enabled ? "enabled" : "disabled")} via {source}."));

        GamingModeChanged?.Invoke(enabled);
    }

    public bool Toggle(string source = "tray")
    {
        var next = !_settingsStore.Current.GamingModeEnabled;
        SetEnabled(next, source);
        return next;
    }
}
