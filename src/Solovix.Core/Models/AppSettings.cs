using Solovix.Core.Config;

namespace Solovix.Core.Models;

public sealed class AppSettings
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 11111;
    public double AutoRefreshSec { get; set; } = 15.0;
    public double UnloadTimeoutSec { get; set; } = 60.0;
    public double UnloadSettleSec { get; set; } = 1.0;
    public double UpstreamTimeoutSec { get; set; } = 1800.0;
    public bool TagModels { get; set; } = true;
    public List<int> IgnorePorts { get; set; } = [];
    /// <summary>Keep manual Strata engines in step with %LOCALAPPDATA%\Strata\launch\*.json (ports, models, start command).</summary>
    public bool AutoSyncStrataPresets { get; set; } = true;
    /// <summary>
    /// Browser origins (e.g. "https://chat.example") allowed to call the gateway, besides localhost pages.
    /// "*" allows every origin. Clients that are not browsers send no Origin and are always allowed.
    /// </summary>
    public List<string> AllowedOrigins { get; set; } = [];

    public QueuePolicy QueuePolicy { get; set; } = QueuePolicy.LoadedModelPriority;
    public int MaxSkipCount { get; set; } = 3;

    public MemoryEvictionPolicy EvictionPolicy { get; set; } = MemoryEvictionPolicy.FullUnload;
    public bool SafeParkingEnabled { get; set; } = true;
    public long MemorySafetyMarginMb { get; set; } = 2048;
    public UnknownModelSizePolicy UnknownSizePolicy { get; set; } = UnknownModelSizePolicy.UseEstimate;
    public long DefaultModelSizeEstimateMb { get; set; } = 8192;
    public string OllamaParkKeepAlive { get; set; } = "30m";

    public bool GamingModeEnabled { get; set; }

    public List<ManualEngineConfig> ManualEngines { get; set; } = [];
    public List<PinnedListenerConfig> PinnedListeners { get; set; } = [];

    public string Language { get; set; } = "tr";
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimized { get; set; }
    public bool LogPromptPreview { get; set; } = true;
    /// <summary>Days of daily log files to keep; 0 keeps them forever.</summary>
    public int LogRetentionDays { get; set; } = 30;

    public AppSettings Clone()
    {
        return new AppSettings
        {
            Host = Host,
            Port = Port,
            AutoRefreshSec = AutoRefreshSec,
            UnloadTimeoutSec = UnloadTimeoutSec,
            UnloadSettleSec = UnloadSettleSec,
            UpstreamTimeoutSec = UpstreamTimeoutSec,
            TagModels = TagModels,
            IgnorePorts = [.. IgnorePorts],
            AutoSyncStrataPresets = AutoSyncStrataPresets,
            AllowedOrigins = [.. AllowedOrigins],
            QueuePolicy = QueuePolicy,
            MaxSkipCount = MaxSkipCount,
            EvictionPolicy = EvictionPolicy,
            SafeParkingEnabled = SafeParkingEnabled,
            MemorySafetyMarginMb = MemorySafetyMarginMb,
            UnknownSizePolicy = UnknownSizePolicy,
            DefaultModelSizeEstimateMb = DefaultModelSizeEstimateMb,
            OllamaParkKeepAlive = OllamaParkKeepAlive,
            GamingModeEnabled = GamingModeEnabled,
            ManualEngines = ManualEngines.Select(e => e.Clone()).ToList(),
            PinnedListeners = PinnedListeners.Select(p => p.Clone()).ToList(),
            Language = Language,
            Theme = Theme,
            MinimizeToTrayOnClose = MinimizeToTrayOnClose,
            StartMinimized = StartMinimized,
            LogPromptPreview = LogPromptPreview,
            LogRetentionDays = LogRetentionDays
        };
    }
}

/// <summary>The rules every stored AppSettings goes through (same as the 1.0 single-file store).</summary>
public static class AppSettingsNormalizer
{
    public static void Normalize(AppSettings s)
    {
        s.Host = string.IsNullOrWhiteSpace(s.Host) ? "127.0.0.1" : s.Host.Trim();
        if (s.Port < 1 || s.Port > 65535) s.Port = 11111;
        if (s.AutoRefreshSec < 1) s.AutoRefreshSec = 15.0;
        if (s.UnloadTimeoutSec < 1) s.UnloadTimeoutSec = 60.0;
        if (s.UnloadSettleSec < 0) s.UnloadSettleSec = 0;
        if (s.UpstreamTimeoutSec < 1) s.UpstreamTimeoutSec = 1800.0;
        if (s.MaxSkipCount < 0) s.MaxSkipCount = 0;
        if (s.LogRetentionDays < 0) s.LogRetentionDays = 30;
        if (s.MemorySafetyMarginMb < 0) s.MemorySafetyMarginMb = 0;
        if (s.DefaultModelSizeEstimateMb < 128) s.DefaultModelSizeEstimateMb = 128;
        if (string.IsNullOrWhiteSpace(s.OllamaParkKeepAlive)) s.OllamaParkKeepAlive = "30m";
        if (s.Language is not ("tr" or "en")) s.Language = "tr";
        s.ManualEngines = (s.ManualEngines ?? []).Where(e => e is not null).ToList();
        foreach (var e in s.ManualEngines)
        {
            e.Id = ConfigMapper.SafeEngineId(e.Id);
            e.ManualModels ??= [];
            e.Name ??= string.Empty;
            e.EngineType = string.IsNullOrWhiteSpace(e.EngineType) ? "openai" : e.EngineType.Trim();
            e.Host = string.IsNullOrWhiteSpace(e.Host) ? "127.0.0.1" : e.Host.Trim();
            e.StartCommand ??= string.Empty;
            e.StartArguments ??= string.Empty;
            e.WorkingDirectory ??= string.Empty;
            e.WindowsServiceName ??= string.Empty;
        }
        s.PinnedListeners = (s.PinnedListeners ?? [])
            .Where(p => p is not null && p.Port is > 0 and <= 65535 && p.TargetPort is > 0 and <= 65535 && p.Port != s.Port)
            .GroupBy(p => p.Port)
            .Select(g => g.First())
            .ToList();
        foreach (var p in s.PinnedListeners)
        {
            p.TargetHost = string.IsNullOrWhiteSpace(p.TargetHost) ? "127.0.0.1" : p.TargetHost.Trim();
            p.Name ??= string.Empty;
        }
        s.IgnorePorts = (s.IgnorePorts ?? []).Where(p => p is > 0 and <= 65535).Distinct().ToList();
        s.AllowedOrigins = (s.AllowedOrigins ?? [])
            .Select(o => o?.Trim().TrimEnd('/') ?? string.Empty)
            .Where(o => o.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

/// <summary>
/// The settings every part of Solovix reads. Backed by the split files in the config folder
/// (config.json, engines\&lt;id&gt;.json, pins.json); optionally reloads them when they change on disk.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    private readonly object _gate = new();
    private readonly ConfigFileStore _files;
    private AppSettings _current;
    private IReadOnlyList<ConfigFileError> _errors;
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private TimeSpan _debounceDelay = TimeSpan.FromMilliseconds(500);

    public ConfigPaths Paths { get; }

    /// <summary>Kept for callers of the single-file store: a folder, or a *.json path meaning its folder.</summary>
    public string FilePath => Paths.ConfigFile;

    public event Action<AppSettings>? SettingsChanged;

    /// <summary>Raised when a config file on disk does not parse or validate; the last good values stay in use.</summary>
    public event Action<IReadOnlyList<ConfigFileError>>? ConfigInvalid;

    public SettingsStore(string? pathOrDirectory = null)
        : this(ConfigPaths.FromPathOrDirectory(pathOrDirectory))
    {
    }

    public SettingsStore(ConfigPaths paths)
    {
        Paths = paths;
        _files = new ConfigFileStore(paths);
        try
        {
            _files.MigrateLegacyIfNeeded();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read-only or locked folder: run on what can be read.
        }
        var loaded = _files.Load();
        _current = loaded.Settings;
        _errors = loaded.Errors;
    }

    public static string GetDefaultDataDirectory() => ConfigPaths.DefaultDataDirectory;

    public AppSettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current.Clone();
            }
        }
    }

    /// <summary>Config files that are currently invalid (empty when all are fine).</summary>
    public IReadOnlyList<ConfigFileError> Errors
    {
        get
        {
            lock (_gate)
            {
                return _errors;
            }
        }
    }

    public void Update(AppSettings next)
    {
        var snapshot = next.Clone();
        AppSettingsNormalizer.Normalize(snapshot);
        lock (_gate)
        {
            _files.Save(snapshot);
            _current = snapshot;
        }
        SettingsChanged?.Invoke(snapshot.Clone());
    }

    public void Patch(Action<AppSettings> mutator)
    {
        AppSettings snapshot;
        lock (_gate)
        {
            snapshot = _current.Clone();
            mutator(snapshot);
            AppSettingsNormalizer.Normalize(snapshot);
            _files.Save(snapshot);
            _current = snapshot;
        }
        SettingsChanged?.Invoke(snapshot.Clone());
    }

    /// <summary>Re-reads the files; raises SettingsChanged when the result differs, ConfigInvalid on errors.</summary>
    public void Reload()
    {
        AppSettings? changed = null;
        IReadOnlyList<ConfigFileError> errors;
        bool errorsChanged;
        lock (_gate)
        {
            var result = _files.Load(_current);
            if (!SameSettings(result.Settings, _current))
            {
                _current = result.Settings;
                changed = result.Settings.Clone();
            }
            errorsChanged = !_errors.SequenceEqual(result.Errors);
            _errors = result.Errors;
            errors = result.Errors;
        }

        if (changed is not null) SettingsChanged?.Invoke(changed);
        if (errors.Count > 0 && (errorsChanged || changed is not null)) ConfigInvalid?.Invoke(errors);
    }

    /// <summary>Watches the config folder and reloads after edits settle (default ~500 ms).</summary>
    public void EnableHotReload(TimeSpan? debounce = null)
    {
        lock (_gate)
        {
            if (_watcher is not null) return;
            _debounceDelay = debounce ?? TimeSpan.FromMilliseconds(500);
            Directory.CreateDirectory(Paths.DataDirectory);
            Directory.CreateDirectory(Paths.EnginesDirectory);
            _debounce = new Timer(_ => SafeReload(), null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(Paths.DataDirectory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName,
                InternalBufferSize = 64 * 1024
            };
            _watcher.Changed += OnFsEvent;
            _watcher.Created += OnFsEvent;
            _watcher.Deleted += OnFsEvent;
            _watcher.Renamed += OnFsEvent;
            _watcher.Error += (_, _) => Kick();
            _watcher.EnableRaisingEvents = true;
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        if (IsConfigPath(e.FullPath) || (e is RenamedEventArgs r && IsConfigPath(r.OldFullPath)))
        {
            Kick();
        }
    }

    private bool IsConfigPath(string fullPath)
    {
        if (string.Equals(fullPath, Paths.ConfigFile, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fullPath, Paths.PinsFile, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var dir = Path.GetDirectoryName(fullPath);
        return string.Equals(dir, Paths.EnginesDirectory, StringComparison.OrdinalIgnoreCase) &&
               fullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fullPath, Paths.EnginesDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private void Kick() => _debounce?.Change(_debounceDelay, Timeout.InfiniteTimeSpan);

    private void SafeReload()
    {
        try
        {
            Reload();
        }
        catch
        {
            // A reload never takes the host down; the next file event retries.
        }
    }

    private static bool SameSettings(AppSettings a, AppSettings b)
    {
        var x = ConfigMapper.ToDocuments(a);
        var y = ConfigMapper.ToDocuments(b);
        return ConfigFileStore.Serialize(x.Config) == ConfigFileStore.Serialize(y.Config) &&
               ConfigFileStore.Serialize(x.Pins) == ConfigFileStore.Serialize(y.Pins) &&
               x.Engines.Count == y.Engines.Count &&
               x.Engines.Zip(y.Engines).All(p => p.First.Id == p.Second.Id &&
                                                 ConfigFileStore.Serialize(p.First.Doc) == ConfigFileStore.Serialize(p.Second.Doc));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _watcher?.Dispose();
            _watcher = null;
            _debounce?.Dispose();
            _debounce = null;
        }
    }
}
