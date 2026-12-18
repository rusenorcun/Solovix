using System.Text;
using System.Text.Json;
using Solovix.Core.Control;
using Solovix.Core.Models;

namespace Solovix.Core.Takeover;

public enum TakeoverStatusKind
{
    NotInstalled,
    Direct,
    ThroughSolovix,
    PortInUse,
    Incompatible
}

public sealed record PortConflictInfo(
    int Port,
    int Pid,
    string Process,
    string? Task = null,
    string? Service = null)
{
    public bool RestartsAtStartup => !string.IsNullOrWhiteSpace(Task) || !string.IsNullOrWhiteSpace(Service);

    public string FormatMessage(bool tr)
    {
        if (tr)
        {
            var msg = $"{Port} portu başka bir program tarafından kullanılıyor: {Process} (PID {Pid}). O programı kapatın ya da portunu değiştirin, sonra Tekrar dene'ye basın.";
            if (RestartsAtStartup) msg += " Bu program her açılışta yeniden başlıyor; kalıcı çözüm için görevi/hizmeti devre dışı bırakın.";
            return msg;
        }
        else
        {
            var msg = $"Port {Port} is in use by another program: {Process} (PID {Pid}). Close that program or change its port, then click Try again.";
            if (RestartsAtStartup) msg += " This program restarts at every sign-in; disable the scheduled task or service for a permanent fix.";
            return msg;
        }
    }
}

public sealed record TakeoverPortMap(int PublicPort, int HiddenPort, string? Label = null);

public sealed record TakeoverEngineStatus(
    string Id,
    string Group,
    string Name,
    TakeoverStatusKind State,
    bool Enabled,
    bool ManagedBySolovix,
    bool ManualSetup,
    List<TakeoverPortMap> Ports,
    string? ReasonTr = null,
    string? ReasonEn = null,
    PortConflictInfo? Conflict = null,
    List<string>? GuideTr = null,
    List<string>? GuideEn = null)
{
    public string? Reason(bool tr) => tr ? ReasonTr : ReasonEn;
    public IReadOnlyList<string> Guide(bool tr) => (tr ? GuideTr : GuideEn) ?? [];
}

public sealed record TakeoverPreview(
    string Id,
    string Group,
    string Name,
    string Action,
    bool AlreadySatisfied,
    bool WillRestart,
    bool ChangesEnvironment,
    List<string> ChangesTr,
    List<string> ChangesEn)
{
    public IReadOnlyList<string> Changes(bool tr) => tr ? ChangesTr : ChangesEn;
}

public sealed record TakeoverStepOutcome(
    string Id,
    string Group,
    string Name,
    bool Ok,
    bool Changed,
    bool Skipped,
    bool ChangesEnvironment,
    string MessageTr,
    string MessageEn,
    string? ErrorCode = null,
    PortConflictInfo? Conflict = null,
    List<string>? GuideTr = null,
    List<string>? GuideEn = null)
{
    public string Message(bool tr) => tr ? MessageTr : MessageEn;
    public IReadOnlyList<string> Guide(bool tr) => (tr ? GuideTr : GuideEn) ?? [];
}

public sealed record TakeoverOverviewDto(
    bool HasUnfinishedRecovery,
    List<TakeoverEngineStatus> Engines);

public sealed record TakeoverRequest(
    string? Engine = null,
    bool All = false,
    bool Release = false,
    bool DismissRecovery = false);

public sealed record TakeoverPreviewResponse(
    List<TakeoverPreview> Previews,
    List<TakeoverStepOutcome> Skipped);

public sealed record TakeoverApplyResponse(
    bool Ok,
    List<TakeoverStepOutcome> Results,
    TakeoverOverviewDto Overview);

// takeover.json -----------------------------------------------------------------

public sealed class StrataPresetBackup
{
    public string Preset { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public int OriginalPort { get; set; }
    public int HiddenPort { get; set; }
    public bool WasRunning { get; set; }
}

public sealed class ManualPortBackup
{
    public string EngineId { get; set; } = string.Empty;
    public int OriginalPort { get; set; }
    public int HiddenPort { get; set; }
    public string? PreviousStartArguments { get; set; }
}

public sealed class TakeoverEntry
{
    public string Id { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public bool Active { get; set; }
    public DateTimeOffset? TakenAt { get; set; }
    public bool HadPreviousEnv { get; set; }
    public string? PreviousEnv { get; set; }
    public string? WrittenEnv { get; set; }
    public bool WasRunning { get; set; }
    public bool UsedTrayApp { get; set; }
    public int OriginalPort { get; set; }
    public int HiddenPort { get; set; }
    public string? PreviousStartArguments { get; set; }
    public List<StrataPresetBackup> StrataPresets { get; set; } = [];
    public List<ManualPortBackup> ManualPorts { get; set; } = [];
    public List<int> AddedPinPorts { get; set; } = [];

    /// <summary>The user's own pins on those ports that the takeover replaced; release puts them back.</summary>
    public List<PinnedListenerConfig> RemovedPins { get; set; } = [];
}

public sealed class TakeoverState
{
    public int Version { get; set; } = 1;
    public int? ActiveDaemonPid { get; set; }
    public bool UncleanSessionDetected { get; set; }
    public SortedDictionary<string, TakeoverEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Atomic reader/writer for %APPDATA%\Solovix\takeover.json. Release trusts only this file.</summary>
public sealed class TakeoverStateStore(string filePath)
{
    private readonly object _gate = new();

    public string FilePath { get; } = filePath;

    public TakeoverState Load()
    {
        lock (_gate)
        {
            return LoadUnlocked();
        }
    }

    public void Save(TakeoverState state)
    {
        lock (_gate)
        {
            SaveUnlocked(state);
        }
    }

    public T Mutate<T>(Func<TakeoverState, T> mutator)
    {
        lock (_gate)
        {
            var state = LoadUnlocked();
            var result = mutator(state);
            SaveUnlocked(state);
            return result;
        }
    }

    public void Mutate(Action<TakeoverState> mutator)
    {
        lock (_gate)
        {
            var state = LoadUnlocked();
            mutator(state);
            SaveUnlocked(state);
        }
    }

    private TakeoverState LoadUnlocked()
    {
        if (!File.Exists(FilePath)) return new TakeoverState();
        try
        {
            var text = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(text)) return new TakeoverState();
            var loaded = CoreJson.Deserialize<TakeoverState>(text, ControlJson.Indented) ?? new TakeoverState();
            var normalized = new SortedDictionary<string, TakeoverEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in loaded.Entries)
            {
                v.Id = string.IsNullOrWhiteSpace(v.Id) ? k : v.Id;
                v.StrataPresets ??= [];
                v.ManualPorts ??= [];
                v.AddedPinPorts ??= [];
                v.RemovedPins ??= [];
                normalized[k] = v;
            }
            loaded.Entries = normalized;
            return loaded;
        }
        catch (JsonException)
        {
            // Never overwrite the only record of the original values: keep the unreadable file next to it.
            try { File.Copy(FilePath, FilePath + ".bad", overwrite: true); } catch (IOException) { }
            return new TakeoverState();
        }
        catch (IOException)
        {
            return new TakeoverState();
        }
    }

    private void SaveUnlocked(TakeoverState state)
    {
        if (state.Entries.Count == 0 && !state.UncleanSessionDetected)
        {
            if (File.Exists(FilePath))
            {
                try { File.Delete(FilePath); } catch (IOException) { }
            }
            return;
        }

        var dir = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(dir);
        var json = CoreJson.Serialize(state, ControlJson.Indented) + Environment.NewLine;
        var tmp = FilePath + ".solovix-tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
